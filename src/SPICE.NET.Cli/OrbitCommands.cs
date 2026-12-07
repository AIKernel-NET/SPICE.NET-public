using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;
using SpiceNet.Core;
using SpiceNet.Cspice;
using SpiceNet.Data;

internal static class OrbitCommands
{
    private sealed record OrbitInput(EllipticElements Elements, double TargetTdbSeconds, SolverSettings Settings);
    private sealed record BatchInput(double ValidFromTdbSeconds, double ValidThroughTdbSeconds,
        int MaxDegreeOfParallelism, int MaxObjects, OrbitInput[] Objects, OrbitalEngineOptions? EngineOptions = null);
    private sealed record BatchEvidence(OrbitalEngineOptions Route, Guid? BuildId, int? RouteValidationVersion,
        int LogicalChunkCount, int FallbackCount, ImmutableArray<OrbitalChunkViolation> Fallbacks, string Sha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CspiceIdentity? Cspice);
    private sealed record BatchFailure(int SchemaVersion, bool Ok, string Command, TwoBodyBatchError? Error,
        int? FailedIndex, PropagationError? ObjectError,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IterationLimitCause? IterationLimitCause);

    internal static async Task<int> RunAsync(string[] args)
    {
        string command = args[0];
        if (command == "orbit-replay" && args.Length == 1)
        {
            var record = await CliOutput.ReadReplayAsync<StoredPropagationReplay>();
            var verified = record.ReproduceWithCspice(NativeProvider(record.Cspice is not null), out var repeated);
            return verified != StoredReplayStatus.Success ? CliOutput.Fail(command, repeated?.Error?.ToString() ?? verified.ToString(),
                repeated?.IterationLimitCause?.ToString()) :
                CliOutput.Success(new { schemaVersion = 1, ok = true, command, repeated!.State, repeated.Diagnostics,
                    replay = record, verifiedOriginalOutput = true, matchesRecordedOutput = true });
        }
        if (args.Length != (command == "orbit-replay" ? 9 : 7) || !KernelCommands.TryOpenStore(args, out var store, out var pin))
            return CliOutput.Fail(command, "InvalidArguments");
        if (command == "orbit-replay")
        {
            var stored = await store.LoadAsync(pin);
            if (stored.Bytes is null) return CliOutput.Fail(command, stored.Result.Status.ToString());
            var replay = await CliOutput.ReadReplayAsync<StoredPropagationReplay>();
            if (replay.Gravity is null) return CliOutput.Fail(command, "InvalidRecord");
            if (!double.TryParse(args[7], NumberStyles.Float, CultureInfo.InvariantCulture, out double from) ||
                !double.TryParse(args[8], NumberStyles.Float, CultureInfo.InvariantCulture, out double through))
                return CliOutput.Fail(command, "InvalidArguments");
            var registered = GravityAssetCatalog.Empty.Register(pin.Id, pin.Version, pin.Source, pin.Sha256,
                from, through, stored.Bytes, out var catalog);
            if (registered != GravityAssetStatus.Success) return CliOutput.Fail(command, registered.ToString());
            var status = replay.Reproduce(catalog, NativeProvider(replay.Cspice is not null), out var result);
            if (status != StoredReplayStatus.Success)
                return CliOutput.Fail(command, result?.Error?.ToString() ?? status.ToString(), result?.IterationLimitCause?.ToString());
            return CliOutput.Success(new { schemaVersion = 1, ok = true, command, result!.State, result.Diagnostics,
                replay, registration = stored.Result.Registration, verifiedOriginalOutput = replay.SchemaVersion >= 2,
                matchesRecordedOutput = replay.SchemaVersion >= 2 });
        }

        var input = await CliOutput.ReadAsync<BatchInput>();
        if (input.Objects is null || input.Objects.Any(o => o is null))
            return CliOutput.Fail(command, "InvalidArguments");
        if (input.MaxObjects < 1) return CliOutput.Fail(command, "InvalidOptions");
        if (input.Objects.Length > input.MaxObjects) return CliOutput.Fail(command, "ObjectLimitExceeded");
        if (input.EngineOptions?.Check() is { } invalid)
            return CliOutput.Fail(command, invalid.Code, invalid.Detail);
        if (input.EngineOptions is { } named && named.MaxDegreeOfParallelism != input.MaxDegreeOfParallelism)
            return CliOutput.Fail(command, "InvalidOptions", FormattableString.Invariant(
                $"maxDegreeOfParallelism={input.MaxDegreeOfParallelism}, engineOptions.maxDegreeOfParallelism={named.MaxDegreeOfParallelism}. Worker limits must match."));
        if (BatchPolicy.Check(input.MaxDegreeOfParallelism, out int ceiling) is { } error)
            return BatchPolicy.Reject(command, error, input.MaxDegreeOfParallelism, ceiling);
        var (read, bytes) = await store.LoadAsync(pin);
        if (bytes is null) return CliOutput.Fail(command, read.Status.ToString());
        var assetStatus = GravityAsset.Load(pin.Id, pin.Version, pin.Source, pin.Sha256, input.ValidFromTdbSeconds,
            input.ValidThroughTdbSeconds, bytes, out var gravity);
        if (assetStatus != GravityAssetStatus.Success) return CliOutput.Fail(command, assetStatus.ToString());
        var requests = input.Objects.Select(o => new TwoBodyBatchRequest(o.Elements, o.TargetTdbSeconds, gravity!, o.Settings)).ToImmutableArray();
        var limits = new TwoBodyBatchOptions(input.MaxDegreeOfParallelism, input.MaxObjects);
        var batch = input.EngineOptions is { } route
            ? TwoBodyBatch.Propagate(requests, limits, route, NativeProvider(route.Engine == OrbitalEngine.Cspice))
            : TwoBodyBatch.Propagate(requests, limits);
        if (!batch.IsSuccess)
            return CliOutput.Failure(new BatchFailure(1, false, command, batch.Error, batch.FailedIndex,
                batch.ObjectError, batch.IterationLimitCause));
        if (batch.Provenance is { } provenance)
            return CliOutput.Success(new { schemaVersion = 1, ok = true, command, registration = read.Registration,
                provenance = new BatchEvidence(provenance.Options, provenance.BuildId, provenance.RouteValidationVersion,
                    provenance.LogicalChunkCount, provenance.FallbackCount, provenance.Fallbacks, pin.Sha256, provenance.Cspice),
                results = batch.Results.Select(r => new { r.State, r.Diagnostics, replay = StoredPropagationReplay.Capture(r, bytes) }) });
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, registration = read.Registration, batch.Options,
            results = batch.Results.Select(r => new { r.State, r.Diagnostics, replay = StoredPropagationReplay.Capture(r, bytes) }) });
    }

    private static ICspiceOrbitProvider? NativeProvider(bool selected) => selected
        ? new CspiceSpkProvider(Environment.GetEnvironmentVariable(CspiceSpkProvider.LibraryPathSetting)) : null;
}
