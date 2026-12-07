using System.Runtime.InteropServices;
using System.Collections.Immutable;
using SpiceNet.Core;

namespace SpiceNet.Data;

public sealed record DbTimeRequest(TimeScale Target, int MaxIterations);
public sealed record DbFrameRequest(PositionFrame From, PositionFrame To, Vector3d PositionKm);
public sealed record DbSgp4Request(Sgp4GravityModel GravityModel);
public sealed record DbOrbitElements(double SemiMajorAxisKm, double Eccentricity, double InclinationRad,
    double AscendingNodeRad, double ArgumentOfPeriapsisRad, double MeanAnomalyRad);
public sealed record DbOrbitRequest(DateTimeOffset EpochUtc, DbOrbitElements Elements, SolverSettings Settings);
public sealed record DbSpkRequest(int TargetNaifId, int ObserverNaifId, int FrameNaifId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SpkCorrection? Correction { get; init; }
}
public sealed record DbSpkEpoch(int TargetNaifId, int ObserverNaifId, int FrameNaifId, DateTimeOffset EpochUtc);
public sealed record DbSpkBatchRequest(DbSpkEpoch[] Samples, OrbitalEngineOptions EngineOptions)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SpkCorrection? Correction { get; init; }
}
public sealed record DbSpkSeries(ImmutableArray<SpkState> States, OrbitalBatchProvenance Provenance);
public sealed record DbHistoryRequest(int TargetNaifId, int CenterNaifId, double MaxGapSeconds);

public sealed record DbCalculation(DbTimeRequest? Time = null, DbFrameRequest? Frame = null,
    DbSgp4Request? Sgp4 = null, DbOrbitRequest? Orbit = null, DbSpkRequest? Spk = null, DbHistoryRequest? History = null,
    DbSpkBatchRequest? SpkBatch = null);
public sealed record DbCartesianState(string Frame, Vector3d PositionKm, Vector3d VelocityKmPerSecond);
public sealed record DbCalculationOutput(string AlgorithmVersion, TimeValue? Time = null, Vector3d? PositionKm = null,
    DbCartesianState? State = null, PropagationDiagnostics? Diagnostics = null, Sgp4Provenance? Sgp4 = null,
    FrameAssetSetPin? FrameAssetSet = null, string? TimeAlgorithmVersion = null, HistorySummary? History = null,
    DbSpkSeries? SpkSeries = null);
public sealed record DbCalculationResult(string? Error, string? Detail = null, DbCalculationOutput? Output = null,
    DbCalculationReplay? Replay = null);

/// <summary>Issuing Data and Core module IDs, route rules, and host limit applied when the archive was made.</summary>
public sealed record DbCalculationProvenance(Guid BuildId, Guid CoreBuildId, int RouteValidationVersion,
    int? AppliedSpkStateLimit)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CspiceIdentity? Cspice { get; init; }

    internal static DbCalculationProvenance Capture(DbCalculationOutput output) =>
        new(typeof(DbCalculator).Module.ModuleVersionId, OrbitalBatchProvenance.CurrentBuildId,
            output.SpkSeries?.Provenance.RouteValidationVersion ?? OrbitalBatchProvenance.CurrentRouteVersion,
            output.SpkSeries?.Provenance.AppliedSpkStateLimit) { Cspice = output.SpkSeries?.Provenance.Cspice };
}

/// <summary>Archive the validated set once and compare every public numerical output in its original representation.</summary>
public sealed record DbCalculationReplay(int SchemaVersion, DbSetReplay Set, DbCalculation Request, string NumericRuntime,
    DbCalculationWitness Expected)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DbCalculationProvenance? Provenance { get; init; }

    /// <summary>Check archive structure and route semantics before consulting the host or opening assets.</summary>
    internal DbCalculationResult? CheckRoute()
    {
        if (Set is null || Request is null || Expected is null) return new("InvalidCalculationReplay");
        var correction = Request.Spk?.Correction ?? Request.SpkBatch?.Correction;
        if ((SchemaVersion is 3 or 4) != correction.HasValue || correction.HasValue && !Enum.IsDefined(correction.Value))
            return new("InvalidCalculationReplay", "SPK correction does not match the recorded schema.");
        if (SchemaVersion is 2 or 3 or 4)
        {
            if (Provenance is not { RouteValidationVersion: > 0 } issued || issued.BuildId == Guid.Empty ||
                issued.CoreBuildId == Guid.Empty || (Request.SpkBatch is null
                    ? issued.AppliedSpkStateLimit.HasValue : issued.AppliedSpkStateLimit is not > 0))
                return new("InvalidCalculationReplay");
        }
        else if (SchemaVersion != 1 || Provenance is not null) return new("InvalidCalculationReplay");

        bool native = Request.SpkBatch?.EngineOptions?.Engine == OrbitalEngine.Cspice;
        if (native ? Provenance is not { Cspice.IsValid: true, RouteValidationVersion: OrbitalBatchProvenance.CspiceRouteVersion }
            : Provenance?.Cspice is not null)
            return new("InvalidCalculationReplay", "The selected engine must match its archived library identity.");
        if (Request.SpkBatch is { EngineOptions: null }) return new("InvalidSpkBatch");
        if (Request.SpkBatch?.EngineOptions?.Check() is not { } error) return null;
        string detail = SchemaVersion == 1 && error.AcceptedByPreviousRules
            ? error.Detail + " This record contains a configuration accepted by the previous route rules."
            : error.Detail;
        return new(error.Code, detail);
    }

    public DbCalculationResult Reproduce(int maxMembers = DbSetManager.DefaultMaxMembers,
        long maxSetBytes = DbSetManager.DefaultMaxSetBytes) =>
        ReproduceWithPolicy(Request?.SpkBatch is null ? default : SpkBatchPolicy.Capture(), maxMembers, maxSetBytes);

    public DbCalculationResult ReproduceWithCspice(ICspiceSpkProvider cspice, int maxMembers = DbSetManager.DefaultMaxMembers,
        long maxSetBytes = DbSetManager.DefaultMaxSetBytes) =>
        ReproduceWithPolicy(SpkBatchPolicy.Capture(), maxMembers, maxSetBytes, cspice);

    internal DbCalculationResult ReproduceWithPolicy(SpkBatchPolicy.Snapshot spkPolicy,
        int maxMembers = DbSetManager.DefaultMaxMembers, long maxSetBytes = DbSetManager.DefaultMaxSetBytes,
        ICspiceSpkProvider? cspice = null)
    {
        if (CheckRoute() is { } rejected) return rejected;
        if (NumericRuntime != DbCalculator.Runtime) return new("ReplayEnvironmentMismatch");
        if (Provenance?.AppliedSpkStateLimit is int issuedLimit &&
            Request.SpkBatch?.Samples is { } samples && samples.Length > issuedLimit)
        {
            if (spkPolicy.CheckStateCount(samples.LongLength) is { } limit) return new(limit.Code, limit.Message);
            return new("InvalidCalculationReplay", "The recorded batch exceeds its issuing host's state limit.");
        }
        var reproduced = DbCalculator.CalculateWithPolicy(Set, Request, spkPolicy, maxMembers, maxSetBytes, cspice,
            Provenance?.Cspice, SchemaVersion);
        if (reproduced.Error is not null) return reproduced;
        var checkedArchive = reproduced.Replay!;
        if (checkedArchive.Provenance?.Cspice != Provenance?.Cspice)
            return new("ReplayEnvironmentMismatch", "The CSPICE toolkit or library digest differs from the issuing library.");
        if (checkedArchive.Expected != Expected) return new("ReplayOutputMismatch");
        // Replay identifies the original issuer. Output carries the policy of this execution.
        return reproduced with { Replay = checkedArchive with { SchemaVersion = SchemaVersion, Provenance = Provenance } };
    }
}

public sealed record DbCalculationWitness(string AlgorithmVersion, TimeValue? Time, StoredVectorBits? PositionKm,
    string? StateFrame, StoredVectorBits? StatePositionKm, StoredVectorBits? StateVelocityKmPerSecond,
    StoredDiagnosticsBits? Diagnostics, Sgp4Provenance? Sgp4, FrameAssetSetPin? FrameAssetSet, string? TimeAlgorithmVersion,
    string? HistorySha256 = null, string? SpkSeriesSha256 = null)
{
    internal static DbCalculationWitness Capture(DbCalculationOutput o) =>
        new(o.AlgorithmVersion, o.Time, o.PositionKm is { } p ? StoredVectorBits.Capture(p) : null, o.State?.Frame,
            o.State is null ? null : StoredVectorBits.Capture(o.State.PositionKm),
            o.State is null ? null : StoredVectorBits.Capture(o.State.VelocityKmPerSecond),
            o.Diagnostics is null ? null : StoredDiagnosticsBits.Capture(o.Diagnostics), o.Sgp4,
            o.FrameAssetSet, o.TimeAlgorithmVersion, o.History is null ? null : DbHistoryEvidence.Digest(o.History),
            o.SpkSeries is null ? null : DbHistoryEvidence.Digest(o.SpkSeries));
}

public static class DbCalculator
{
    internal static string Runtime =>
        $"{RuntimeInformation.FrameworkDescription}/{RuntimeInformation.RuntimeIdentifier}/{RuntimeInformation.ProcessArchitecture}";

    public static DbCalculationResult Calculate(DbSetReplay set, DbCalculation request,
        int maxMembers = DbSetManager.DefaultMaxMembers, long maxSetBytes = DbSetManager.DefaultMaxSetBytes) =>
        CalculateWithPolicy(set, request, request?.SpkBatch is null ? default : SpkBatchPolicy.Capture(), maxMembers, maxSetBytes);

    public static DbCalculationResult CalculateWithCspice(DbSetReplay set, DbCalculation request, ICspiceSpkProvider cspice,
        int maxMembers = DbSetManager.DefaultMaxMembers, long maxSetBytes = DbSetManager.DefaultMaxSetBytes) =>
        CalculateWithPolicy(set, request, SpkBatchPolicy.Capture(), maxMembers, maxSetBytes, cspice);

    internal static DbCalculationResult CalculateWithPolicy(DbSetReplay set, DbCalculation request, SpkBatchPolicy.Snapshot spkPolicy,
        int maxMembers = DbSetManager.DefaultMaxMembers, long maxSetBytes = DbSetManager.DefaultMaxSetBytes,
        ICspiceSpkProvider? cspice = null, CspiceIdentity? replayIdentity = null, int? replaySchema = null)
    {
        if (request is null) return new("InvalidCalculation");
        if (request.SpkBatch is { EngineOptions: null }) return new("InvalidSpkBatch");
        if (request.SpkBatch?.EngineOptions?.Check() is { } invalid) return new(invalid.Code, invalid.Detail);
        if (set is null) return new("InvalidCalculation");
        if (request.History is { } history && OrbitHistory.CheckMaxGapSeconds(history.MaxGapSeconds) is { } gapError)
            return new(gapError);
        if (request.SpkBatch is { Samples: { } samples } spkBatch)
        {
            if (spkPolicy.CheckStateCount(samples.LongLength) is { } limit)
                return new(limit.Code, limit.Message);
            request = request with { SpkBatch = spkBatch with { Samples = (DbSpkEpoch[])samples.Clone() } };
        }
        if (CheckSpkRequest(request) is { } invalidQuery) return invalidQuery;
        // New native geometric requests use an explicit mode so their records keep today's type policy.
        if (replaySchema == null && request.SpkBatch is { Correction: null, EngineOptions.Engine: OrbitalEngine.Cspice } native)
            request = request with { SpkBatch = native with { Correction = SpkCorrection.NONE } };
        var verified = set.Reproduce(maxMembers, maxSetBytes);
        if (verified.Error != null) return new(verified.Error, verified.Detail);
        // Work only with the private, rehashed snapshot returned by the DB loader.
        var inputs = verified.Replay!;
        var evaluation = new Evaluation(inputs, replaySchema);
        DbCalculationResult result = (request.Time, request.Frame, request.Sgp4, request.Orbit, request.Spk, request.History, request.SpkBatch) switch
        {
            ({ } t, null, null, null, null, null, null) => evaluation.Time(t),
            (null, { } f, null, null, null, null, null) => evaluation.Frame(f),
            (null, null, { } s, null, null, null, null) => evaluation.Sgp4(s),
            (null, null, null, { } o, null, null, null) => evaluation.Orbit(o),
            (null, null, null, null, { } s, null, null) => evaluation.Spk(s),
            (null, null, null, null, null, { } h, null) => evaluation.History(h),
            (null, null, null, null, null, null, { } b) => evaluation.SpkBatch(b, spkPolicy, cspice, replayIdentity),
            _ => new("InvalidCalculation")
        };
        if (result.Output is not { } output) return result;
        bool explicitCorrection = request.Spk?.Correction != null || request.SpkBatch?.Correction != null;
        var archive = new DbCalculationReplay(replaySchema ?? (explicitCorrection ? 4 : 2), inputs, request, Runtime, DbCalculationWitness.Capture(output))
            { Provenance = DbCalculationProvenance.Capture(output) };
        return result with { Replay = archive };
    }

    internal static DbCalculationResult? CheckSpkRequest(DbCalculation request)
    {
        try
        {
            if (request.Spk is { } single)
                SpkKernel.CheckSpkQuery(single.FrameNaifId, single.Correction ?? SpkCorrection.NONE);
            if (request.SpkBatch is { Samples: { } samples } batch)
                foreach (var sample in samples)
                {
                    if (sample is null) return new("InvalidSpkBatch");
                    SpkKernel.CheckSpkQuery(sample.FrameNaifId, batch.Correction ?? SpkCorrection.NONE);
                    if (batch.EngineOptions?.Engine == OrbitalEngine.Cspice && sample.FrameNaifId != 1)
                        return new("InvalidQuery", "The CSPICE route requires J2000.");
                }
            return null;
        }
        catch (SpkException error) when (error.Code == "InvalidQuery") { return new(error.Code, error.Message); }
    }

    private sealed class Evaluation(DbSetReplay set, int? replaySchema)
    {
        private string ReceptionAlgorithm(string family, SpkCorrection mode) => replaySchema == 3
            ? $"{family}/1/{mode}" : $"{family}/2/{SpkKernel.CorrectionName(mode)}";

        private (DbSetMember Member, byte[] Bytes)? Find(string role)
        {
            var members = set.Registration.Manifest.Members;
            for (int i = 0; i < members.Length; i++)
                if (members[i].Role == role) return (members[i], set.Payloads[i]);
            return null;
        }

        private static DateOnly Day(DateTimeOffset instant) => DateOnly.FromDateTime(instant.UtcDateTime);
        private static TimeValue Utc(DateTimeOffset instant) => TimeValue.FromUtc(new(Day(instant), instant.Hour,
            instant.Minute, instant.Second, (int)(instant.Ticks % TimeSpan.TicksPerSecond) * 100));

        private static DbCalculationResult Missing(string role) => new("MissingRole", role);

        private static DbCalculationResult AssetError(DbSetMember member, string error) =>
            new(error, $"{member.Role} {member.Pin.Id}/{member.Pin.Version} [{member.ValidFromUtc:O}, {member.ValidThroughUtc:O}]");

        private DbCalculationResult? Lsk(out LeapSecondsKernel? kernel)
        {
            kernel = null;
            if (Find("lsk") is not { } a) return Missing("lsk");
            var p = a.Member.Pin;
            var status = LeapSecondsKernel.Load(p.Id, p.Version, p.Source, p.Sha256, Day(a.Member.ValidFromUtc),
                Day(a.Member.ValidThroughUtc), a.Bytes, out kernel, a.Bytes.Length);
            return status == LskStatus.Success ? null : AssetError(a.Member, "Lsk/" + status);
        }

        internal DbCalculationResult Time(DbTimeRequest request)
        {
            if (Lsk(out var kernel) is { } failure) return failure;
            var result = TimeConverter.Convert(Utc(set.TargetUtc), request.Target, kernel, request.MaxIterations);
            return result.IsSuccess ? new(null, Output: new(TimeConverter.AlgorithmVersion, Time: result.Value)) :
                new(result.Error!.ToString(), result.CoverageDetail);
        }

        internal DbCalculationResult Frame(DbFrameRequest input)
        {
            var request = new FramePositionRequest(input.From, input.To, Utc(set.TargetUtc), input.PositionKm);
            if (!Enum.IsDefined(input.From) || !Enum.IsDefined(input.To) || input.From == input.To) return new("InvalidRoute");
            if (Lsk(out var lsk) is { } failure) return failure;
            Nutation1980Table? nutation = null;
            EarthOrientationSeries? eop = null;
            if (request.RequiresNutation)
            {
                if (Find("nutation") is not { } n) return Missing("nutation");
                var p = n.Member.Pin;
                if (p.Id != Nutation1980Table.Id || p.Version != Nutation1980Table.Version ||
                    p.Source.OriginalString != Nutation1980Table.Source ||
                    !string.Equals(p.Sha256, Nutation1980Table.Sha256, StringComparison.OrdinalIgnoreCase))
                    return AssetError(n.Member, "Nutation/UnsupportedPin");
                var status = Nutation1980Table.Load(n.Bytes, out nutation);
                if (status != NutationTableStatus.Success) return AssetError(n.Member, "Nutation/" + status);
            }
            if (request.RequiresEop)
            {
                if (Find("eop") is not { } e) return Missing("eop");
                var p = e.Member.Pin;
                var last = Day(e.Member.ValidThroughUtc);
                if (e.Member.ValidThroughUtc.TimeOfDay != TimeSpan.Zero)
                {
                    if (last == DateOnly.MaxValue) return AssetError(e.Member, "Eop/InvalidMetadata");
                    last = last.AddDays(1); // Interpolation requires the following observed midnight.
                }
                var status = EarthOrientationSeries.Load(p.Id, p.Version, p.Source, p.Sha256, Day(e.Member.ValidFromUtc),
                    last, e.Bytes, out eop, e.Bytes.Length);
                if (status != EarthOrientationLoadError.Success) return AssetError(e.Member, "Eop/" + status);
            }
            var result = FramePositionConverter.Transform(request, lsk, nutation, eop);
            return result.Error != null ? new(result.Error, result.AssetDetail) :
                new(null, Output: new(FramePositionConverter.AlgorithmVersion, PositionKm: result.PositionKm,
                    FrameAssetSet: result.Replay!.AssetSet, TimeAlgorithmVersion: TimeConverter.AlgorithmVersion));
        }

        internal DbCalculationResult Sgp4(DbSgp4Request request)
        {
            if (Find("tle") is not { } a) return Missing("tle");
            var pin = new TleAssetPin(a.Member.Pin, a.Member.ValidFromUtc, a.Member.ValidThroughUtc);
            if (TleAsset.Load(pin, a.Bytes, out var asset) is { } error) return AssetError(a.Member, error);
            var epoch = asset!.Elements.EpochUtc;
            if (set.Registration.CheckCoverage(epoch, out var detail) is { } coverage) return new(coverage, detail);
            double minutes = (set.TargetUtc - epoch).TotalMinutes;
            if (asset.Evaluate(request.GravityModel, minutes, out var result) is { } modelError) return new(modelError);
            var state = result!.State!;
            return new(null, Output: new(Sgp4Propagator.AlgorithmVersion,
                State: new("TEME", state.PositionKm, state.VelocityKmPerSecond), Sgp4: result.Provenance));
        }

        internal DbCalculationResult Orbit(DbOrbitRequest request)
        {
            if (request.Elements is null || request.Settings is null) return new("InvalidOrbit");
            if (set.Registration.CheckCoverage(request.EpochUtc, out var detail) is { } coverage) return new(coverage, detail);
            if (Lsk(out var lsk) is { } failure) return failure;
            if (Find("gm") is not { } g) return Missing("gm");
            var start = TimeConverter.Convert(Utc(request.EpochUtc), TimeScale.Tdb, lsk);
            if (!start.IsSuccess) return new(start.Error!.ToString(), start.CoverageDetail);
            var end = TimeConverter.Convert(Utc(set.TargetUtc), TimeScale.Tdb, lsk);
            if (!end.IsSuccess) return new(end.Error!.ToString(), end.CoverageDetail);
            double epoch = Seconds(start.Value!), target = Seconds(end.Value!);
            var p = g.Member.Pin;
            // The DB already checked every member at both instants. Expose that verified segment in TDB.
            var status = GravityAsset.Load(p.Id, p.Version, p.Source, p.Sha256, Math.Min(epoch, target),
                Math.Max(epoch, target), g.Bytes, out var gravity);
            if (status != GravityAssetStatus.Success) return AssetError(g.Member, "Gravity/" + status);
            var e = request.Elements;
            var elements = new EllipticElements(e.SemiMajorAxisKm, e.Eccentricity, e.InclinationRad,
                e.AscendingNodeRad, e.ArgumentOfPeriapsisRad, e.MeanAnomalyRad, epoch);
            var result = TwoBodyPropagator.Propagate(elements, target, gravity!, request.Settings);
            if (!result.IsSuccess) return new(result.Error!.ToString(), result.IterationLimitCause?.ToString());
            var state = result.State!;
            return new(null, Output: new(TwoBodyPropagator.AlgorithmVersion,
                State: new("J2000", state.PositionKm, state.VelocityKmPerSecond), Diagnostics: result.Diagnostics,
                TimeAlgorithmVersion: TimeConverter.AlgorithmVersion));
        }

        internal DbCalculationResult Spk(DbSpkRequest request)
        {
            if (Find("spk") is not { } source) return Missing("spk");
            var time = Time(new(TimeScale.Tdb, 16));
            if (time.Error is not null) return time;
            try
            {
                var state = SpkKernel.Open(source.Bytes).EvaluateAt(request.TargetNaifId, request.ObserverNaifId,
                    request.FrameNaifId, Seconds(time.Output!.Time!), request.Correction ?? SpkCorrection.NONE, replaySchema == 3);
                string algorithm = request.Correction is { } mode ? ReceptionAlgorithm("meridian-spk-reception", mode) : "meridian-spk-geometric-1";
                return new(null, Output: new(algorithm, State: new(
                    FormattableString.Invariant($"NAIF/{request.FrameNaifId}"), state.PositionKm, state.VelocityKmPerSecond),
                    TimeAlgorithmVersion: TimeConverter.AlgorithmVersion));
            }
            catch (SpkException e) when (e.Code == "IterationLimit") { return new(e.Code, e.Message); }
            catch (SpkException e) { return AssetError(source.Member, "Spk/" + e.Code); }
        }

        internal DbCalculationResult History(DbHistoryRequest request)
        {
            if (Find("history") is not { } history) return Missing("history");
            if (Find("gm") is not { } g) return Missing("gm");
            if (Lsk(out var lsk) is { } failure) return failure;
            var source = DbHistoryEvidence.Read(history.Bytes);
            if (source is null || source.SchemaVersion != 1 || source.Frame != "J2000" ||
                source.TargetNaifId == source.CenterNaifId || source.TargetNaifId != request.TargetNaifId ||
                source.CenterNaifId != request.CenterNaifId || source.Samples is not { Length: > 0 })
                return AssetError(history.Member, "InvalidHistoryAsset");
            var samples = new HistorySample[source.Samples.Length];
            for (int i = 0; i < samples.Length; ++i)
            {
                var row = source.Samples[i];
                if (row is null || row.State is null) return AssetError(history.Member, "InvalidHistorySample");
                if (set.Registration.CheckCoverage(row.EpochUtc, out string? detail) is { } coverage)
                    return new(coverage, detail);
                var t = TimeConverter.Convert(Utc(row.EpochUtc), TimeScale.Tdb, lsk);
                if (!t.IsSuccess) return new(t.Error!.ToString(), t.CoverageDetail);
                samples[i] = new(Seconds(t.Value!), row.State);
                if (i > 0 && samples[i].EpochTdbSeconds <= samples[i-1].EpochTdbSeconds)
                    return AssetError(history.Member, "UnorderedHistory");
            }
            var p = g.Member.Pin;
            var status = GravityAsset.Load(p.Id, p.Version, p.Source, p.Sha256,
                samples[0].EpochTdbSeconds, samples[^1].EpochTdbSeconds, g.Bytes, out var gravity);
            if (status != GravityAssetStatus.Success) return AssetError(g.Member, "Gravity/" + status);
            try
            {
                return new(null, Output: new(OrbitHistory.AlgorithmVersion, History: OrbitHistory.Analyze(samples, gravity!,
                    request.MaxGapSeconds), TimeAlgorithmVersion: TimeConverter.AlgorithmVersion));
            }
            catch (ArgumentException error) { return AssetError(history.Member, error.Message); }
        }

        internal DbCalculationResult SpkBatch(DbSpkBatchRequest request, SpkBatchPolicy.Snapshot spkPolicy,
            ICspiceSpkProvider? cspice, CspiceIdentity? replayIdentity)
        {
            if (request.Samples is not { Length: > 0 } || request.EngineOptions is null) return new("InvalidSpkBatch");
            if (Find("spk") is not { } source) return Missing("spk");
            try
            {
                if (replayIdentity is not null)
                {
                    if (cspice is null) return AssetError(source.Member, "Spk/CspiceProviderUnavailable");
                    cspice = cspice.BindSpkReplay(replayIdentity);
                    if (cspice is null) return new("ReplayEnvironmentMismatch", "Cannot bind the archived CSPICE library.");
                }
                if (Lsk(out var lsk) is { } failure) return failure;
                var queries = ImmutableArray.CreateBuilder<SpkQuery>(request.Samples.Length);
                foreach (var sample in request.Samples)
                {
                    if (sample is null) return new("InvalidSpkBatch");
                    if (set.Registration.CheckCoverage(sample.EpochUtc, out string? detail) is { } coverage)
                        return new(coverage, detail);
                    var t = TimeConverter.Convert(Utc(sample.EpochUtc), TimeScale.Tdb, lsk);
                    if (!t.IsSuccess) return new(t.Error!.ToString(), t.CoverageDetail);
                    queries.Add(new(sample.TargetNaifId, sample.ObserverNaifId, sample.FrameNaifId, Seconds(t.Value!))
                        { Correction = request.Correction ?? SpkCorrection.NONE });
                }
                var batch = SpkKernel.Open(source.Bytes).EvaluateBatchWithPolicy(queries.MoveToImmutable(),
                    request.EngineOptions, spkPolicy, cspice: cspice, replaySchema: replaySchema);
                if (!batch.IsSuccess)
                    return new("ConditionViolation", batch.ConditionViolation?.ToString());
                string algorithm = request.Correction is { } mode ? ReceptionAlgorithm("spk-reception-batch", mode) : "spk-geometric-batch-1";
                return new(null, Output: new(algorithm, SpkSeries: new(batch.Outputs, batch.Provenance),
                    TimeAlgorithmVersion: TimeConverter.AlgorithmVersion));
            }
            catch (SpkBatchLimitException e) { return new(e.Code, e.Message); }
            catch (SpkException e) when (e.Code == "UnsupportedSpkCorrection") { return new(e.Code, e.Message); }
            catch (SpkException e) when (e.Code == "IterationLimit") { return new(e.Code, e.Message); }
            catch (SpkException e) when (replayIdentity is not null && e.Code == "ReplayEnvironmentMismatch")
            { return new(e.Code, e.Message); }
            catch (SpkException e) { return AssetError(source.Member, "Spk/" + e.Code); }
        }

        private static double Seconds(TimeValue t)
        {
            long ns = t.Nanoseconds!.Value;
            return ns / 1_000_000_000 + (ns % 1_000_000_000 + t.PicosecondRemainder / 1000.0) / 1e9;
        }
    }
}
