using SpiceNet.Data;

internal static class TextKernelCommands
{
    private sealed record Request(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc,
        TextKernelSelection Selection, TextKernelQuery? Query = null, int OrderedBytes = TextKernelLimits.DefaultBytes);

    internal static async Task<int> RunAsync(string[] args)
    {
        string command = args[0];
        bool replaying = command == "text-kernel-replay";
        TextKernelCalculationResult result;
        if (replaying)
        {
            if (args.Length != 1) return CliOutput.Fail(command, "InvalidArguments");
            var policy = ReplayInput.Host();
            var record = await DbCommands.ReadReplayAsync<TextKernelCalculationReplay>(policy);
            result = record.Reproduce(policy.AssetBytes);
        }
        else
        {
            if (args.Length != 3) return CliOutput.Fail(command, "InvalidArguments");
            var request = await DbCommands.ReadAsync<Request>();
            if (request.Query?.HasValidShape() != true) return CliOutput.Fail(command, "InvalidQuery");
            // Verify the full DB under its physical cap. The calculation caps the selected assets.
            if (!DbCommands.TryOpen(args, out var manager, out int limit, TextKernelLimits.DefaultBytes))
                return CliOutput.Fail(command, "InvalidArguments");
            var limits = new TextKernelLimits(Math.Min(limit, TextKernelLimits.DefaultBytes), request.OrderedBytes);
            if (!limits.Valid) return CliOutput.Fail(command, "ResourceLimit", "text kernel limits");
            var loaded = await manager.LoadAsync(request.Id, request.Version, request.SetSha256, request.TargetUtc);
            if (loaded.Error != null) return DbCommands.Failure(command, loaded);
            result = TextKernelCalculation.Evaluate(loaded.Replay!, request.Selection, request.Query, limits: limits);
        }
        if (result.Error != null) return CliOutput.Fail(command, result.Error, result.Detail);
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, result.Value, result.Replay,
            verifiedOriginalOutput = replaying });
    }
}
