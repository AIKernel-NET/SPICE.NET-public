using System.Globalization;
using SpiceNet.Core;
using SpiceNet.Data;

internal static class Sgp4Commands
{
    private sealed record Request(TleAssetPin Tle, Sgp4GravityModel GravityModel, double MinutesSinceEpoch);
    private sealed record Batch(int MaxDegreeOfParallelism, int MaxObjects, Request[] Objects);
    // Uri equality normalizes source spelling; DateTimeOffset equality ignores its original offset.
    // Both matter to the store and to TleAsset's UTC contract.
    private sealed record CacheKey(TleAssetPin Descriptor, string? Source, TimeSpan FromOffset, TimeSpan ThroughOffset);

    internal static async Task<int> RunAsync(string[] args)
    {
        string command = args[0];
        if (command == "sgp4-replay")
        {
            if (args.Length != 1) return CliOutput.Fail(command, "InvalidArguments");
            var replay = await CliOutput.ReadReplayAsync<StoredSgp4Replay>();
            if (replay.Reproduce(out var reproduced) is { } error) return CliOutput.Fail(command, error);
            return CliOutput.Success(new { schemaVersion = 1, ok = true, command, reproduced!.State, reproduced.Provenance, replay,
                matchesRecordedOutput = true });
        }
        if (args.Length != 3 || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int bytes) ||
            bytes <= 0 || bytes > Array.MaxLength) return CliOutput.Fail(command, "InvalidArguments");
        var batch = await CliOutput.ReadAsync<Batch>();
        if (BatchPolicy.Check(batch.MaxDegreeOfParallelism, out int ceiling) is { } policy)
            return BatchPolicy.Reject(command, policy, batch.MaxDegreeOfParallelism, ceiling);
        if (batch.MaxObjects < 1 || batch.Objects is null) return CliOutput.Fail(command, "InvalidOptions");
        if (batch.Objects.Length > batch.MaxObjects) return CliOutput.Fail(command, "ObjectLimitExceeded");
        var store = new KernelAssetStore(args[1], bytes);
        var cache = new Dictionary<CacheKey, TleAsset>();
        var assets = new TleAsset?[batch.Objects.Length];
        var errors = new string?[batch.Objects.Length];
        var results = new Sgp4Result?[errors.Length];
        for (int i = 0; i < errors.Length; i++)
        {
            if (batch.Objects[i]?.Tle is not { Pin: not null } descriptor) { errors[i] = "InvalidPin"; continue; }
            var key = new CacheKey(descriptor, descriptor.Pin.Source?.OriginalString,
                descriptor.ValidFromUtc.Offset, descriptor.ValidThroughUtc.Offset);
            if (cache.TryGetValue(key, out assets[i])) continue;
            var (read, content) = await store.LoadAsync(descriptor.Pin);
            if (content is null) { errors[i] = read.Status.ToString(); continue; }
            errors[i] = TleAsset.Load(descriptor, content, out assets[i]);
            if (assets[i] is { } asset) cache.Add(key, asset);
        }
        Parallel.For(0, errors.Length, new ParallelOptions { MaxDegreeOfParallelism = batch.MaxDegreeOfParallelism }, i =>
        {
            if (errors[i] is not null) return;
            var r = batch.Objects[i];
            errors[i] = assets[i]!.Evaluate(r.GravityModel, r.MinutesSinceEpoch, out results[i]);
        });
        int failed = Array.FindIndex(errors, e => e is not null);
        if (failed >= 0) return CliOutput.Failure(new { schemaVersion = 1, ok = false, command, error = "ObjectFailed",
            failedIndex = failed, objectError = errors[failed] });
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, results = batch.Objects.Select((r, i) => new
        {
            results[i]!.State, results[i]!.Provenance,
            replay = StoredSgp4Replay.Capture(assets[i]!, r.GravityModel, r.MinutesSinceEpoch, results[i]!)
        }) });
    }
}
