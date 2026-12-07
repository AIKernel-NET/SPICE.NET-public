using System.Collections.Immutable;
using System.Security.Cryptography;
using SpiceNet.Core;
using SpiceNet.Data;

internal static class CspiceRouteChecks
{
    // This adapter tests routing and archive contracts independently of the optional native installation.
    private sealed class Adapter : ICspiceSpkProvider
    {
        internal CspiceIdentity Identity = new(CspiceIdentity.SupportedToolkitVersion, new string('A', 64));
        internal ImmutableArray<SpkState> States = [new(new(7, 8, 9), new(1, 2, 3))];
        internal int Calls;

        public ICspiceSpkProvider? BindSpkReplay(CspiceIdentity expected) => Identity == expected ? this : null;

        public CspiceSpkEvaluation Evaluate(ReadOnlySpan<byte> kernel, string kernelSha256,
            ImmutableArray<SpkQuery> queries, CancellationToken cancellationToken)
        {
            Require(Convert.ToHexString(SHA256.HashData(kernel)) == kernelSha256 && queries.Length == 1,
                "original SPK snapshot and query count");
            Calls++;
            return new(States, Identity);
        }
    }

    private sealed class OrbitAdapter(CartesianState state) : ICspiceOrbitProvider
    {
        internal CspiceIdentity Identity = new(CspiceIdentity.SupportedToolkitVersion, new string('A', 64));
        internal int Calls;

        public ICspiceOrbitProvider? BindOrbitReplay(CspiceIdentity expected) => Identity == expected ? this : null;

        public CspiceOrbitEvaluation EvaluateOrbits(ImmutableArray<CspiceOrbitQuery> queries, CancellationToken cancellationToken)
        {
            Calls++;
            return new([state], Identity);
        }
    }

    // A provider written against the original API cannot bind a replay to a known library.
    private sealed class LegacyProvider : ICspiceSpkProvider, ICspiceOrbitProvider
    {
        public CspiceSpkEvaluation Evaluate(ReadOnlySpan<byte> kernel, string hash, ImmutableArray<SpkQuery> queries,
            CancellationToken token) => throw new InvalidOperationException("Unverified SPK evaluation");
        public CspiceOrbitEvaluation EvaluateOrbits(ImmutableArray<CspiceOrbitQuery> queries, CancellationToken token)
            => throw new InvalidOperationException("Unverified two-body evaluation");
    }

    // The library may be missing when binding, or disappear before the bound provider reads it.
    private sealed class MissingOrbitLibrary(bool missingAtBind) : ICspiceOrbitProvider
    {
        public ICspiceOrbitProvider BindOrbitReplay(CspiceIdentity expected) => missingAtBind
            ? throw new SpkException("CspiceLibraryNotFound", "Library missing at binding.") : this;

        public CspiceOrbitEvaluation EvaluateOrbits(ImmutableArray<CspiceOrbitQuery> queries, CancellationToken token)
            => throw new SpkException("CspiceLibraryNotFound", "Library missing after binding.");
    }

    internal static void Run(DbSetReplay set, DateTimeOffset utc)
    {
        var adapter = new Adapter();
        var options = new OrbitalEngineOptions(OrbitalEngine.Cspice, OrbitalDispatch.Direct, 1, 1);
        var query = new SpkQuery(301, 399, 1, 0);
        var kernel = SpkKernel.Open(SpkChecks.Fixture());
        foreach (var engine in new[] { OrbitalEngine.Meridian, OrbitalEngine.Geodesic })
        {
            var managed = kernel.EvaluateBatch([query], options with { Engine = engine }, adapter, default);
            Require(managed.Provenance.Cspice is null && adapter.Calls == 0, "managed route ignores adapter");
        }
        Require((options with { FailurePolicy = OrbitalFailurePolicy.FallbackToMeridian }).Check() is not null &&
            (options with { Dispatch = OrbitalDispatch.Chunked }).Check() is not null, "native routes fail closed");

        var request = new DbCalculation(SpkBatch: new([new(301, 399, 1, utc)], options));
        foreach (var correction in new[] { SpkCorrection.LT, SpkCorrection.LTPlusS, SpkCorrection.CN, SpkCorrection.CNPlusS })
        {
            var corrected = request with { SpkBatch = request.SpkBatch! with { Correction = correction } };
            Require(DbCalculator.CalculateWithCspice(set, corrected, adapter) is
                { Error: "UnsupportedSpkCorrection", Output: null, Replay: null } && adapter.Calls == 0,
                "provider without explicit reception support must not receive a corrected query");
        }
        var invalidMode = request with { SpkBatch = request.SpkBatch! with { Correction = (SpkCorrection)99 } };
        Require(DbCalculator.CalculateWithCspice(set, invalidMode, adapter).Error == "InvalidQuery" && adapter.Calls == 0,
            "unknown SDK correction is a query error");
        Require(DbCalculator.Calculate(set, request) is { Error: "Spk/CspiceProviderUnavailable", Output: null, Replay: null },
            "CSPICE request requires its adapter");
        var issued = DbCalculator.CalculateWithCspice(set, request, adapter);
        var archive = issued.Replay ?? throw new InvalidOperationException(issued.Error);
        Require(issued.Output!.SpkSeries!.States.SequenceEqual(adapter.States) && archive.Provenance?.Cspice == adapter.Identity &&
            archive.ReproduceWithCspice(adapter).Error is null, "archive records and reproduces the native output");
        var other = new Adapter { Identity = adapter.Identity with { LibrarySha256 = new string('B', 64) } };
        Require(archive.ReproduceWithCspice(other) is { Error: "ReplayEnvironmentMismatch", Output: null, Replay: null }
            && other.Calls == 0, "a different library is rejected before any SPK calculation");
        Require(archive.ReproduceWithCspice(new LegacyProvider()) is { Error: "ReplayEnvironmentMismatch", Output: null },
            "an SPK provider without a verifiable pin cannot evaluate a replay");
        Require((archive with { Provenance = archive.Provenance! with { Cspice = null } }).ReproduceWithCspice(adapter)
            is { Error: "InvalidCalculationReplay", Output: null, Replay: null }, "missing native identity");
        int before = adapter.Calls;
        var invalid = archive.Provenance! with { Cspice = adapter.Identity with { LibrarySha256 = "invalid" } };
        Require((archive with { Provenance = invalid }).ReproduceWithCspice(adapter).Error == "InvalidCalculationReplay"
            && adapter.Calls == before, "malformed archive identity refused before evaluation");
        adapter.States = [];
        Require(DbCalculator.CalculateWithCspice(set, request, adapter) is { Error: "Spk/InvalidCspiceResult", Output: null },
            "partial native output refused");
        adapter.States = [new(new(double.NaN, 0, 0), default)];
        Require(DbCalculator.CalculateWithCspice(set, request, adapter) is { Error: "Spk/SpkNumericalRange", Output: null },
            "nonfinite native output refused");
        Console.WriteLine("PASS  CSPICE SPK dispatch, immutable input, complete finite outputs, library-bound DB replay and no fallback");
        CheckOrbitMagnitudes(options);
        CheckIterationBudgets(options);
        CheckIterationFailureCauses(set, utc, options);
        CheckOrbitReplay(options);
    }

    private static void CheckOrbitMagnitudes(OrbitalEngineOptions route)
    {
        var gm = AssetChecks.RegisterFixture("4", -1, 1);
        var request = new TwoBodyBatchRequest(new(4, 0, 0, 0, 0, 0, 0), 0, gm, new(1e-12, 64));
        var expected = new CartesianState(new(4, 0, 0), new(0, 1, 0));
        var limits = new TwoBodyBatchOptions(1, 1);
        Require(TwoBodyBatch.Propagate([request], limits, route, new OrbitAdapter(expected)).IsSuccess, "circular orbit at epoch");
        foreach (var invalid in new[] { default(Vector3d), new Vector3d(double.Epsilon, 0, 0) })
        {
            foreach (var state in new[] { expected with { VelocityKmPerSecond = invalid }, expected with { PositionKm = invalid } })
            {
                var rejected = TwoBodyBatch.Propagate([request], limits, route, new OrbitAdapter(state));
                Require(rejected is { Error: TwoBodyBatchError.ObjectFailed, FailedIndex: 0,
                    ObjectError: PropagationError.NumericalRange, Results.IsEmpty: true, Provenance: null },
                    "native orbit vectors need representable magnitude even without optional Cartesian budgets");
            }
        }
        Console.WriteLine("PASS  CSPICE two-body rejects zero and subnormal position or velocity before releasing states");
    }

    private static void CheckOrbitReplay(OrbitalEngineOptions route)
    {
        var gm = AssetChecks.RegisterFixture("398600.4418", -86400, 86400);
        var raw = "398600.4418"u8;
        Require(GravityAssetCatalog.Empty.Register(gm.Id, gm.Version, gm.Source, gm.Sha256,
            gm.ValidFromTdbSeconds, gm.ValidThroughTdbSeconds, raw, out var catalog) == GravityAssetStatus.Success,
            "register the issuing GM in the replay catalog");
        var request = new TwoBodyBatchRequest(new(7000, 0, 0, 0, 0, 0, 0), 0, gm, new(1e-12, 64));
        var circle = new CartesianState(new(7000, 0, 0), new(0, Math.Sqrt(gm.Km3PerSecond2 / 7000), 0));
        var adapter = new OrbitAdapter(circle);
        var issued = TwoBodyBatch.Propagate([request], new(1, 1), route, adapter);
        Require(issued.IsSuccess, "issue the native replay fixture");
        var result = issued.Results[0];
        var archive = StoredPropagationReplay.Capture(result, raw);

        static bool Refused(PropagationResult? replay) => replay is
            { Error: PropagationError.ReplayEnvironmentMismatch, State: null, Diagnostics: null, Replay: null };
        Require(archive.SchemaVersion == 3 && Refused(result.Replay!.Reproduce()), "typed SDK failure without provider");
        Require(archive.Reproduce(out var standalone) == StoredReplayStatus.PropagationFailed && Refused(standalone),
            "typed standalone archive failure without provider");
        Require(archive.Reproduce(catalog, out var registered) == StoredReplayStatus.PropagationFailed && Refused(registered),
            "typed catalog archive failure without provider");
        Require(archive.ReproduceWithCspice(adapter, out var repeated) == StoredReplayStatus.Success &&
            repeated?.IsSuccess == true && adapter.Calls == 2, "the issuing library evaluates issuance and replay once each");
        var other = new OrbitAdapter(circle) { Identity = adapter.Identity with { LibrarySha256 = new string('B', 64) } };
        Require(archive.ReproduceWithCspice(other, out var mismatch) == StoredReplayStatus.PropagationFailed &&
            Refused(mismatch) && other.Calls == 0, "a different library is rejected before any two-body calculation");
        Require(Refused(result.Replay!.Reproduce(new LegacyProvider())), "legacy two-body provider refused before evaluation");
        static bool MissingLibrary(PropagationResult? replay) => replay is
            { Error: PropagationError.CspiceLibraryNotFound, State: null, Diagnostics: null, Replay: null };
        foreach (bool missingAtBind in new[] { true, false })
        {
            var missing = new MissingOrbitLibrary(missingAtBind);
            Require(MissingLibrary(result.Replay.Reproduce(missing)), "typed SDK failure for a missing library");
            Require(archive.ReproduceWithCspice(missing, out standalone) == StoredReplayStatus.PropagationFailed
                && MissingLibrary(standalone), "typed standalone archive failure for a missing library");
            Require(archive.Reproduce(catalog, missing, out registered) == StoredReplayStatus.PropagationFailed
                && MissingLibrary(registered), "typed catalog archive failure for a missing library");
        }
        Console.WriteLine("PASS  typed refusal in three replay APIs; mismatched SPK and two-body providers evaluated zero times");
    }

    private static void CheckIterationBudgets(OrbitalEngineOptions route)
    {
        var gm = AssetChecks.RegisterFixture("4", -1, 1);
        var elements = new EllipticElements(4, 0.1, 0, 0, 0, 1.7, 0);
        const double tolerance = 1.0884224537546272e-14;
        // conics_c, N0067, at the epoch of these elements (km, km/s).
        var nativeState = new CartesianState(new(-1.298843152417689, 3.878164537184868, 0),
            new(-0.9530103331144278, -0.2186706458302461, -0.0));
        var provider = new OrbitAdapter(nativeState);
        var limits = new TwoBodyBatchOptions(1, 1);
        foreach (double? positionBudget in new double?[] { null, 5.84e-14 })
        {
            bool succeeded = false;
            PropagationDiagnostics? at55 = null;
            for (int budget = 1; budget <= 100; budget++)
            {
                var request = new TwoBodyBatchRequest(elements, 0, gm, new(tolerance, budget, positionBudget));
                var result = TwoBodyBatch.Propagate([request], limits, route, provider);
                if (budget == 1)
                    Require(result.ObjectError == PropagationError.IterationLimit && result.Results.IsEmpty,
                        "one bisection is insufficient");
                Require(!succeeded || result.IsSuccess, $"larger iteration budget {budget} lost an accepted state");
                if (budget == 55)
                {
                    Require(result.IsSuccess, "55 bisections accept the reported elliptic case");
                    at55 = result.Results[0].Diagnostics;
                }
                if (result.IsSuccess)
                {
                    succeeded = true;
                    var member = result.Results[0];
                    Require(member.State == nativeState && member.Diagnostics!.Iterations <= budget
                        && member.Diagnostics.EstimatedAnomalyErrorRad <= tolerance, "native state with bounded diagnostics");
                    if (budget > 55) Require(member.Diagnostics == at55, "stalled bracket has stable diagnostics");
                }
            }
        }
        Console.WriteLine("PASS  CSPICE elliptic propagation keeps successful states across iteration budgets 1 through 100");
    }

    private static void CheckIterationFailureCauses(DbSetReplay set, DateTimeOffset utc, OrbitalEngineOptions route)
    {
        var gm = AssetChecks.RegisterFixture("4", -1, 1);
        var elements = new EllipticElements(4, 0.1, 0, 0, 0, 1.7, 0);
        var limits = new TwoBodyBatchOptions(1, 1);
        var solved = TwoBodyPropagator.Propagate(elements, 0, gm, new(1e-12, 100));
        Require(solved.IsSuccess && solved.IterationLimitCause is null, "a successful orbit has no failure cause");
        var provider = new OrbitAdapter(solved.State!);
        var nativeReplay = solved.Replay! with { AlgorithmVersion = TwoBodyBatch.CspiceAlgorithmVersion, Cspice = provider.Identity };

        (double Tolerance, int Budget, PropagationError Error, IterationLimitCause? Cause)[] cases =
        [
            (1.02e-14, 50, PropagationError.IterationLimit, IterationLimitCause.IterationBudgetExhausted),
            (1.02e-14, 55, PropagationError.IterationLimit, IterationLimitCause.NumericalResolutionStall),
            (1.02e-14, 1000, PropagationError.IterationLimit, IterationLimitCause.NumericalResolutionStall),
            (1e-20, 1000, PropagationError.UnattainableTolerance, null)
        ];
        foreach (var (tolerance, budget, error, cause) in cases)
        {
            var settings = new SolverSettings(tolerance, budget);
            var request = new TwoBodyBatchRequest(elements, 0, gm, settings);
            var scalar = TwoBodyPropagator.Propagate(elements, 0, gm, settings);
            Require(scalar.Error == error && scalar.IterationLimitCause == cause && scalar.State is null &&
                scalar.Diagnostics is null && scalar.Replay is null, "scalar solver cause without state");
            var replay = (nativeReplay with { Settings = settings }).Reproduce(provider);
            Require(replay.Error == error && replay.IterationLimitCause == cause && replay.State is null,
                "native replay preserves the failing solver cause");
            CheckBatch(TwoBodyBatch.Propagate([request], limits));
            foreach (var engine in new[] { OrbitalEngine.Meridian, OrbitalEngine.Geodesic, OrbitalEngine.Cspice })
                CheckBatch(TwoBodyBatch.Propagate([request], limits, route with { Engine = engine }, provider));
            var db = DbCalculator.Calculate(set, new(Orbit: new(utc, new(4, 0.1, 0, 0, 0, 1.7), settings)));
            Require(db.Error == error.ToString() && db.Detail == cause?.ToString() && db.Output is null && db.Replay is null,
                "DB orbit preserves the solver cause");

            void CheckBatch(TwoBodyBatchResult batch) => Require(batch is
                { Error: TwoBodyBatchError.ObjectFailed, FailedIndex: 0, Results.IsEmpty: true, Provenance: null } &&
                batch.ObjectError == error && batch.IterationLimitCause == cause, "batch preserves the failing object's cause");
        }
        Require(provider.Calls == 0, "reference solver failures precede native evaluation");
        Console.WriteLine("PASS  all two-body routes distinguish a binary64 resolution stall from exhausting the iteration budget");
    }

    private static void Require(bool success, string check)
    {
        if (!success) throw new InvalidOperationException("CSPICE route: " + check);
    }
}
