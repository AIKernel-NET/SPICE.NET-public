using System.Globalization;
using System.Text.Json;
using SpiceNet.Data;

internal static class DbCommands
{
    private sealed record Selection(string Id, string Version, string SetSha256, DateTimeOffset TargetUtc);

    private static readonly JsonSerializerOptions Json = new(CliOutput.Json) { Converters = { new DbUtcConverter() } };

    internal static Task<T> ReadAsync<T>() where T : class => CliOutput.ReadAsync<T>(Json);
    internal static async Task<T> ReadReplayAsync<T>(ReplayInput policy) where T : class
    {
        using var input = Console.OpenStandardInput();
        return await policy.ReadAsync<T>(input, Json);
    }

    internal static int Failure(string command, DbSetResult result) =>
        result.Acquisition is { } acquisition
            ? CliOutput.Failure(new { schemaVersion = 1, ok = false, command, result.Error, result.Detail,
                category = acquisition.Category?.ToString().ToLowerInvariant(), causes = KernelCommands.Causes(acquisition.Cause) })
            : CliOutput.Fail(command, result.Error!, result.Detail);

    internal static bool TryOpen(string[] args, out DbSetManager manager, out int limit, int? storeAssetBytes = null)
    {
        manager = null!;
        limit = 0;
        if (args.Length != 3 || string.IsNullOrWhiteSpace(args[1]) ||
            !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
            limit < 1 || limit > Array.MaxLength) return false;
        try { manager = new DbSetManager(args[1], storeAssetBytes ?? limit); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return false; }
        return true;
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        string command = args[0];
        if (command == "db-replay")
        {
            if (args.Length != 1) return CliOutput.Fail(command, "InvalidArguments");
            var policy = ReplayInput.Host();
            var replay = await ReadReplayAsync<DbSetReplay>(policy);
            var repeated = replay.Reproduce(maxSetBytes: policy.AssetBytes);
            if (repeated.Error is not null) return Failure(command, repeated);
            return CliOutput.Success(new { schemaVersion = 1, ok = true, command,
                provenance = repeated.Registration, replay.TargetUtc, replay.OutputSha256,
                verifiedOriginalOutput = true, matchesRecordedOutput = true });
        }

        if (!TryOpen(args, out var manager, out _)) return CliOutput.Fail(command, "InvalidArguments");
        if (command is "db-register" or "db-fetch")
        {
            var manifest = await ReadAsync<DbSetManifest>();
            DbSetResult registered;
            if (command == "db-fetch")
            {
                using var client = new HttpClient();
                registered = await manager.FetchAndRegisterAsync(manifest, client);
            }
            else registered = await manager.RegisterAsync(manifest);
            if (registered.Error is not null) return Failure(command, registered);
            return CliOutput.Success(new { schemaVersion = 1, ok = true, command, registered.Registration });
        }

        var selection = await ReadAsync<Selection>();
        var loaded = await manager.LoadAsync(selection.Id, selection.Version, selection.SetSha256, selection.TargetUtc);
        if (loaded.Error is not null) return Failure(command, loaded);
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, provenance = loaded.Registration,
            selection.TargetUtc, loaded.Replay!.OutputSha256, loaded.Replay });
    }
}
