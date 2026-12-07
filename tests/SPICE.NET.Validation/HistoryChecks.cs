using System.Security.Cryptography;
using System.Text;
using SpiceNet.Core;
using SpiceNet.Data;

internal static class HistoryChecks
{
    internal static async Task RunAsync()
    {
        var gravity = AssetChecks.RegisterFixture("4", -10, 10);
        var first = new HistorySample(0, new(new(4, 0, 0), new(0, 1, 0)));
        var last = new HistorySample(2, new(new(0, 4, 0), new(-1, 0, 0)));
        var summary = OrbitHistory.Analyze([first, last], gravity, 2);
        Check(summary.MinRadiusKm == 4 && summary.MeanRadiusKm == 4 && summary.MaxRadiusKm == 4 &&
            summary.ClosestSampleTdbSeconds == 0 && summary.Elements.All(e => e.EccentricityVector == default &&
            e.AngularMomentumKm2PerSecond == new Vector3d(0, 0, 4) && e.InclinationRad == 0 &&
            e.ReciprocalSemiMajorAxisPerKm == 0.25), "circular equatorial invariants and earliest tied minimum");
        var tilted = OrbitHistory.Analyze([new(5, new(new(4, 0, 0), new(0, 0, 1.5)))], gravity, 2);
        Check(tilted.Elements[0].EccentricityVector.X == 1.25 && tilted.Elements[0].InclinationRad == Math.PI / 2 &&
            tilted.Elements[0].ReciprocalSemiMajorAxisPerKm < 0, "hyperbolic polar state");
        Reject([last, first], 2, "UnorderedHistory");
        Reject([first, first], 2, "UnorderedHistory");
        Reject([first, last], double.BitDecrement(2), "HistoryGap");
        Reject([first with { EpochTdbSeconds = 11 }], 2, "OutsideCoverage");
        Reject([new(0, new(default, default))], 2, "ZeroRadius");
        Reject([new(0, new(new(1, 0, 0), new(2, 0, 0)))], 2, "UndefinedOrbitalPlane");
        void Reject(HistorySample[] rows, double gap, string code)
        {
            try { OrbitHistory.Analyze(rows, gravity, gap); }
            catch (ArgumentException e) when (e.Message == code) { return; }
            throw new InvalidOperationException($"History should have refused {code}");
        }

        var utc = new DateTimeOffset(2000, 1, 1, 11, 58, 55, TimeSpan.Zero).AddMilliseconds(816);
        var directory = Directory.CreateTempSubdirectory("spice-ephemeris-validation-");
        try
        {
            var store = new KernelAssetStore(directory.FullName, 64 * 1024);
            async Task<DbSetMember> Member(string role, byte[] data)
            {
                var pin = new KernelPin(role, "example-v1", new Uri("https://example.org/" + role), Convert.ToHexString(SHA256.HashData(data)));
                using var content = new MemoryStream(data);
                var registered = await store.RegisterAsync(pin, content, utc);
                Check(registered.Registration is not null, "register " + role);
                return new(role, pin, utc.AddDays(-1), utc.AddDays(1));
            }
            using var lskResource = typeof(HistoryChecks).Assembly.GetManifestResourceStream("fixtures.naif0012.tls")!;
            using var rawLsk = new MemoryStream();
            await lskResource.CopyToAsync(rawLsk);
            var lsk = await Member("lsk", rawLsk.ToArray());
            var spk = await Member("spk", SpkChecks.Fixture());
            var gm = await Member("gm", "4"u8.ToArray());
            const string history = """
                {"schemaVersion":1,"targetNaifId":301,"centerNaifId":399,"frame":"J2000","samples":[
                {"epochUtc":"2000-01-01T11:58:55Z","state":{"positionKm":{"x":4,"y":0,"z":0},"velocityKmPerSecond":{"x":0,"y":1,"z":0}}},
                {"epochUtc":"2000-01-01T11:58:56Z","state":{"positionKm":{"x":0,"y":4,"z":0},"velocityKmPerSecond":{"x":-1,"y":0,"z":0}}}]}
                """;
            var rows = await Member("history", Encoding.UTF8.GetBytes(history));
            var manager = new DbSetManager(directory.FullName, 64 * 1024);
            var manifest = new DbSetManifest("ephemeris", "v1", [gm, lsk, rows, spk]);
            var receipt = (await manager.RegisterAsync(manifest)).Registration!;
            var set = (await manager.LoadAsync(manifest.Id, manifest.Version, receipt.SetSha256, utc)).Replay!;
            var request = new DbHistoryRequest(301, 399, 2);
            var sampled = DbCalculator.Calculate(set, new(History: request));
            Check(sampled.Output?.History?.Count == 2 && sampled.Replay?.Reproduce().Error == null && sampled.Replay is not null,
                "DB history and replay: " + sampled.Error);
            var archive = sampled.Replay!;
            foreach (double invalidGap in new[] { -1d, 0, double.NaN, double.PositiveInfinity })
            {
                var invalidRequest = new DbCalculation(History: request with { MaxGapSeconds = invalidGap });
                var rejected = DbCalculator.Calculate(set, invalidRequest);
                var replayed = (archive with { Request = invalidRequest }).Reproduce();
                Check(rejected is { Error: "InvalidMaxGapSeconds", Detail: null, Output: null, Replay: null }
                    && replayed == rejected, "invalid history gap belongs to the request in calculation and replay");
            }
            Check((archive with { Expected = archive.Expected with { HistorySha256 = new string('0', 64) } }).Reproduce().Error == "ReplayOutputMismatch",
                "history output digest");
            Check(DbCalculator.Calculate(set, new(History: request with { MaxGapSeconds = 0.5 })).Error == "HistoryGap", "history gap");
            Check(DbCalculator.Calculate(set, new(History: request with { CenterNaifId = 10 })).Error == "InvalidHistoryAsset",
                "history center binding");
            var state = DbCalculator.Calculate(set, new(Spk: new(301, 399, 1)));
            Check(state.Output?.State?.Frame == "NAIF/1" && state.Replay is not null && state.Replay.Reproduce().Error == null,
                "DB SPK and replay: " + state.Error);
            Check(DbCalculator.Calculate(set, new(Spk: new(301, 399, 2))).Error == "Spk/UnsupportedSpkFrame", "SPK frame");
            CheckSpkStateLimit(set, utc);
            CspiceRouteChecks.Run(set, utc);
            var forbidden = new OrbitalEngineOptions(OrbitalEngine.Meridian, OrbitalDispatch.Chunked, 5, 2);
            var brokenSet = set with { OutputSha256 = new string('0', 64) };
            var invalidBatch = new DbCalculation(SpkBatch: new([new DbSpkEpoch(301, 399, 1, utc)], forbidden));
            var invalidRouteResult = DbCalculator.Calculate(brokenSet, invalidBatch);
            Check(invalidRouteResult is { Error: "InvalidOptions", Output: null, Replay: null } &&
                invalidRouteResult.Detail == forbidden.Check()!.Detail, "DB route diagnostic precedes set verification");
        }
        finally { directory.Delete(true); }
        Console.WriteLine("PASS  Meridian archived geometric SPK and sampled history, vectorial orbital elements, gap, coverage and replay witnesses");
    }

    private static void CheckSpkStateLimit(DbSetReplay set, DateTimeOffset utc)
    {
        WithSpkStateLimit(null, () =>
        {
            Check(SpkBatchPolicy.CheckStateCount(1_048_576) is null &&
                SpkBatchPolicy.CheckStateCount(1_048_577) is { Code: "SpkStateLimitExceeded", Limit: 1_048_576 },
                "default SPK state-count boundary");
        });
        WithSpkStateLimit("2", () =>
        {
            var kernel = SpkKernel.Open(SpkChecks.Fixture());
            var query = new SpkQuery(301, 399, 1, 0);
            var sample = new DbSpkEpoch(301, 399, 1, utc);
            foreach (var options in new OrbitalEngineOptions[] {
                new(OrbitalEngine.Meridian, OrbitalDispatch.Direct, 1, 1),
                new(OrbitalEngine.Geodesic, OrbitalDispatch.Direct, 1, 1),
                new(OrbitalEngine.Geodesic, OrbitalDispatch.Chunked, 2, 1) })
            {
                var direct = kernel.EvaluateBatch([query, query], options);
                Check(direct.Outputs.Length == 2 && direct.Provenance.AppliedSpkStateLimit == 2,
                    "SPK records the applied host limit");
                try
                {
                    kernel.EvaluateBatch([query, query, query], options);
                    throw new InvalidOperationException("SPK accepted a third state");
                }
                catch (SpkBatchLimitException e) when (e.Code == "SpkStateLimitExceeded" && e.Limit == 2 && e.Requested == 3) { }

                var allowed = DbCalculator.Calculate(set, new(SpkBatch: new([sample, sample], options)));
                Check(allowed.Output?.SpkSeries is { States.Length: 2, Provenance.AppliedSpkStateLimit: 2 } &&
                    allowed.Replay?.Provenance?.AppliedSpkStateLimit == 2,
                    "DB evaluates the full batch at the limit");
                var excessive = new DbCalculation(SpkBatch: new([sample, sample, sample], options));
                var refusal = DbCalculator.Calculate(set, excessive);
                Check(refusal is { Error: "SpkStateLimitExceeded", Detail: "requested=3, limit=2", Output: null, Replay: null }
                    && (allowed.Replay! with { Request = excessive }).Reproduce() == refusal,
                    "DB and replay report the request count and ceiling before returning any output");
            }
            // Capture where the CLI accepts the request, then change the process setting before DB and Core run.
            var captured = SpkBatchPolicy.Capture();
            var batch = new DbCalculation(SpkBatch: new([sample, sample], new(OrbitalEngine.Geodesic, OrbitalDispatch.Chunked, 2, 1)));
            WithSpkStateLimit("1", () =>
            {
                var inFlight = DbCalculator.CalculateWithPolicy(set, batch, captured);
                Check(inFlight.Output?.SpkSeries?.Provenance.AppliedSpkStateLimit == 2 &&
                    inFlight.Replay?.Provenance?.AppliedSpkStateLimit == 2, "in-flight DB and Core keep the captured ceiling");
                var archive = inFlight.Replay!;
                Check(archive.ReproduceWithPolicy(captured).Output?.SpkSeries?.Provenance.AppliedSpkStateLimit == 2,
                    "in-flight replay uses its own request snapshot");
                Check(archive.Reproduce() is { Error: "SpkStateLimitExceeded", Detail: "requested=2, limit=1" },
                    "a new replay takes the host limit rather than trusting the archive");
                WithSpkStateLimit("3", () =>
                {
                    var replayed = archive.Reproduce();
                    Check(replayed.Output?.SpkSeries?.Provenance.AppliedSpkStateLimit == 3 &&
                        replayed.Replay?.Provenance?.AppliedSpkStateLimit == 2,
                        "replay distinguishes its execution ceiling from the issuing ceiling");
                });
            });
        });
        foreach (string invalid in new[] { "0", "-1", "alphabetic", " ", " 5", "+5", "2147483648" })
            WithSpkStateLimit(invalid, () => Check(
                SpkBatchPolicy.CheckStateCount(1) is { Code: "InvalidHostSpkStateLimit", Limit: null },
                $"invalid SPK host setting '{invalid}'"));

        string? before = Environment.GetEnvironmentVariable(SpkBatchPolicy.Setting);
        var sentinel = new InvalidOperationException("simulated test failure");
        try { WithSpkStateLimit("7", () => throw sentinel); }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, sentinel)) { }
        Check(Environment.GetEnvironmentVariable(SpkBatchPolicy.Setting) == before,
            "a failed test restores the original SPK setting");
        Console.WriteLine("PASS  SPK limits: per-request snapshot, issuance and replay provenance, malformed settings and restoration");
    }

    private static void WithSpkStateLimit(string? value, Action verify)
    {
        string? previous = Environment.GetEnvironmentVariable(SpkBatchPolicy.Setting);
        try
        {
            Environment.SetEnvironmentVariable(SpkBatchPolicy.Setting, value);
            verify();
        }
        finally { Environment.SetEnvironmentVariable(SpkBatchPolicy.Setting, previous); }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
