using SpiceNet.Core;
using SpiceNet.Data;

internal static class DbCalculationCommands
{
    private abstract record Input(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc)
    {
        internal abstract DbCalculation Evaluation();
    }
    private sealed record TimeInput(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        TimeScale Target, int MaxIterations) : Input(Id, Version, SetSha256, TargetUtc)
    {
        internal override DbCalculation Evaluation() => new(Time: new(Target, MaxIterations));
    }
    private sealed record FrameInput(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        PositionFrame From, PositionFrame To, Vector3d PositionKm) : Input(Id, Version, SetSha256, TargetUtc)
    {
        internal override DbCalculation Evaluation() => new(Frame: new(From, To, PositionKm));
    }
    private sealed record Sgp4Input(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        Sgp4GravityModel GravityModel) : Input(Id, Version, SetSha256, TargetUtc)
    {
        internal override DbCalculation Evaluation() => new(Sgp4: new(GravityModel));
    }
    private sealed record OrbitInput(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        DateTimeOffset EpochUtc, DbOrbitElements Elements, SolverSettings Settings) : Input(Id, Version, SetSha256, TargetUtc)
    {
        internal override DbCalculation Evaluation() => new(Orbit: new(EpochUtc, Elements, Settings));
    }
    private sealed record SpkInput(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        int TargetNaifId, int ObserverNaifId, int FrameNaifId, SpkCorrection? Correction = null) : Input(Id, Version, SetSha256, TargetUtc)
    {
        internal override DbCalculation Evaluation() => new(Spk: new(TargetNaifId, ObserverNaifId, FrameNaifId) { Correction = Correction });
    }
    private sealed record HistoryInput(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        int TargetNaifId, int CenterNaifId, double MaxGapSeconds) : Input(Id, Version, SetSha256, TargetUtc)
    {
        internal override DbCalculation Evaluation() => new(History: new(TargetNaifId, CenterNaifId, MaxGapSeconds));
    }
    private sealed record SpkBatchInput(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        DbSpkEpoch[] Samples, OrbitalEngineOptions EngineOptions, SpkCorrection? Correction = null) : Input(Id, Version, SetSha256, TargetUtc)
    {
        internal override DbCalculation Evaluation() => new(SpkBatch: new(Samples, EngineOptions) { Correction = Correction });
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        string command = args[0];
        var spkPolicy = command is "db-spk-batch" or "db-calculation-replay" ? SpkBatchPolicy.Capture() : default;
        DbCalculationResult result;
        if (command == "db-calculation-replay")
        {
            if (args.Length != 1) return CliOutput.Fail(command, "InvalidArguments");
            var policy = ReplayInput.Host();
            var replay = await DbCommands.ReadReplayAsync<DbCalculationReplay>(policy);
            if (replay.CheckRoute() is { Error: { } invalidCode } invalid)
                return CliOutput.Fail(command, invalidCode, invalid.Detail);
            if (replay.Request?.SpkBatch?.Samples is { } samples &&
                spkPolicy.CheckStateCount(samples.LongLength) is { } limit)
                return CliOutput.Fail(command, limit.Code, limit.Message);
            if (replay.Request?.SpkBatch?.EngineOptions is { } route &&
                BatchPolicy.Check(route.MaxDegreeOfParallelism, out int ceiling) is { } reason)
                return BatchPolicy.Reject(command, reason, route.MaxDegreeOfParallelism, ceiling);
            result = replay.ReproduceWithPolicy(spkPolicy, maxSetBytes: policy.AssetBytes,
                cspice: CspiceProvider(replay.Request?.SpkBatch?.EngineOptions));
        }
        else
        {
            if (!DbCommands.TryOpen(args, out var manager, out _)) return CliOutput.Fail(command, "InvalidArguments");
            Input input = command switch
            {
                "db-time" => await DbCommands.ReadAsync<TimeInput>(),
                "db-frame" => await DbCommands.ReadAsync<FrameInput>(),
                "db-sgp4" => await DbCommands.ReadAsync<Sgp4Input>(),
                "db-orbit" => await DbCommands.ReadAsync<OrbitInput>(),
                "db-spk" => await DbCommands.ReadAsync<SpkInput>(),
                "db-history" => await DbCommands.ReadAsync<HistoryInput>(),
                "db-spk-batch" => await DbCommands.ReadAsync<SpkBatchInput>(),
                _ => throw new ArgumentException("Unknown DB calculation.")
            };
            if (input is SpkBatchInput { EngineOptions: null }) return CliOutput.Fail(command, "InvalidSpkBatch");
            if (input is SpkBatchInput named && named.EngineOptions.Check() is { } invalid)
                return CliOutput.Fail(command, invalid.Code, invalid.Detail);
            if (input is SpkBatchInput { Samples: { } samples } &&
                spkPolicy.CheckStateCount(samples.LongLength) is { } limit)
                return CliOutput.Fail(command, limit.Code, limit.Message);
            if (input is SpkBatchInput batch && batch.EngineOptions is { } options &&
                BatchPolicy.Check(options.MaxDegreeOfParallelism, out int ceiling) is { } reason)
                return BatchPolicy.Reject(command, reason, options.MaxDegreeOfParallelism, ceiling);
            if (input is HistoryInput history && OrbitHistory.CheckMaxGapSeconds(history.MaxGapSeconds) is { } gapError)
                return CliOutput.Fail(command, gapError);
            var calculation = input.Evaluation();
            if (DbCalculator.CheckSpkRequest(calculation) is { Error: { } code } invalidQuery)
                return CliOutput.Fail(command, code, invalidQuery.Detail);
            var loaded = await manager.LoadAsync(input.Id, input.Version, input.SetSha256, input.TargetUtc);
            if (loaded.Error != null) return DbCommands.Failure(command, loaded);
            result = DbCalculator.CalculateWithPolicy(loaded.Replay!, calculation, spkPolicy,
                cspice: CspiceProvider(calculation.SpkBatch?.EngineOptions));
        }
        if (result.Error is { } error) return CliOutput.Fail(command, error, result.Detail);
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, result = result.Output,
            provenance = result.Replay!.Set.Registration, result.Replay,
            matchesRecordedOutput = command == "db-calculation-replay" ? true : (bool?)null });
    }

    private static ICspiceSpkProvider? CspiceProvider(OrbitalEngineOptions? options) =>
        options?.Engine == OrbitalEngine.Cspice
            ? new SpiceNet.Cspice.CspiceSpkProvider(Environment.GetEnvironmentVariable(SpiceNet.Cspice.CspiceSpkProvider.LibraryPathSetting))
            : null;
}
