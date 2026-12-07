using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpiceNet.Data;

/// <summary>Registers and loads named sets of assets from the same immutable kernel store.</summary>
public sealed class DbSetManager
{
    public const int DefaultMaxMembers = 256;
    public const long DefaultMaxSetBytes = 64L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new DbUtcConverter() }
    };
    private readonly KernelAssetStore store;
    private readonly string setsDirectory;
    private readonly TimeProvider clock;
    private readonly int maxMembers;
    private readonly long maxSetBytes;

    public DbSetManager(string directory, int maxAssetBytes, TimeProvider? clock = null,
        int maxMembers = DefaultMaxMembers, long maxSetBytes = DefaultMaxSetBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMembers);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSetBytes);
        store = new(directory, (int)Math.Min(maxAssetBytes, maxSetBytes), clock);
        setsDirectory = Path.Combine(Path.GetFullPath(directory), "sets");
        this.clock = clock ?? TimeProvider.System;
        this.maxMembers = maxMembers;
        this.maxSetBytes = maxSetBytes;
    }

    public Task<DbSetResult> RegisterAsync(DbSetManifest manifest, CancellationToken token = default) =>
        RegisterCoreAsync(manifest, null, token);

    /// <summary>Uses verified local assets first and downloads missing pins from their declared HTTPS source.</summary>
    public Task<DbSetResult> FetchAndRegisterAsync(DbSetManifest manifest, HttpClient client, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return RegisterCoreAsync(manifest, client, token);
    }

    private async Task<DbSetResult> RegisterCoreAsync(DbSetManifest manifest, HttpClient? client, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (DbSetFormat.Normalize(manifest, maxMembers, out var normalized) is { } failure) return failure;
        var declaration = normalized!;
        var path = EventPath(declaration.Id, declaration.Version);
        var setHash = DbSetFormat.Membership(declaration);
        var previous = await ReadEventAsync(path, declaration.Id, declaration.Version, token).ConfigureAwait(false);
        if (previous.Error is not (null or "Missing")) return previous;
        if (previous.Registration is { } existing && existing.SetSha256 != setHash) return new("VersionConflict");

        var receipts = new KernelRegistration[declaration.Members.Length];
        long total = 0;
        for (int i = 0; i < receipts.Length; i++)
        {
            var member = declaration.Members[i];
            var loaded = await store.LoadAsync(member.Pin, token).ConfigureAwait(false);
            var read = loaded.Result;
            if (previous.Registration is null && read.Status == KernelStoreStatus.Missing && client != null)
                read = await store.FetchAsync(member.Pin, client, token).ConfigureAwait(false);
            if (read.Status != KernelStoreStatus.Success) return AssetFailure(read, member);
            receipts[i] = read.Registration!;
            total += receipts[i].Length;
            if (total > maxSetBytes) return new("SetSizeLimitExceeded", member.Describe());
            if (previous.Registration is { } prior && !SameReceipt(prior.Assets[i], receipts[i]))
                return new("InvalidRegistration", member.Describe());
        }
        if (previous.Registration != null) return previous;

        var provisional = new DbSetRegistration(1, declaration, clock.GetUtcNow(), receipts, setHash, "");
        if (!DbSetFormat.Utc(provisional.RegisteredUtc)) return new("InvalidRegistration");
        var registration = provisional with { EventSha256 = DbSetFormat.Event(provisional) };
        string stage = Path.Combine(setsDirectory, ".incoming-" + Guid.NewGuid().ToString("N"));
        bool created = false;
        try
        {
            Directory.CreateDirectory(setsDirectory);
            await using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await JsonSerializer.SerializeAsync(output, registration, Json, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            try
            {
                File.Move(stage, path, overwrite: false);
                created = false;
                return new(Registration: registration);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another writer won publication. Re-read its complete event including its original timestamp.
                var winner = await ReadEventAsync(path, declaration.Id, declaration.Version, token).ConfigureAwait(false);
                if (winner.Error != null) return winner;
                if (winner.Registration!.SetSha256 != setHash) return new("VersionConflict");
                for (int i = 0; i < receipts.Length; i++)
                    if (!SameReceipt(winner.Registration.Assets[i], receipts[i]))
                        return new("InvalidRegistration", declaration.Members[i].Describe());
                return winner;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new("StorageUnavailable", Acquisition: new(KernelStoreStatus.StorageUnavailable, Cause: ex)); }
        finally
        {
            if (created)
            {
                try { File.Delete(stage); }
                catch (IOException) { /* Staging files are never used for lookup. */ }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public async Task<DbSetResult> LoadAsync(string id, string version, string setSha256, DateTimeOffset targetUtc,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!DbSetFormat.ValidId(id) || !DbSetFormat.ValidId(version) || !DbSetFormat.IsDigest(setSha256))
            return new("InvalidPin");
        if (!DbSetFormat.Utc(targetUtc)) return new("InvalidTargetUtc");
        var read = await ReadEventAsync(EventPath(id, version), id, version, token).ConfigureAwait(false);
        if (read.Error != null) return read;
        var registration = read.Registration!;
        if (!DbSetFormat.SameDigest(registration.SetSha256, setSha256)) return new("SetHashMismatch");
        if (registration.CheckCoverage(targetUtc, out var detail) is { } error) return new(error, detail);
        var members = registration.Manifest.Members;
        var payloads = new byte[members.Length][];
        for (int i = 0; i < members.Length; i++)
        {
            var loaded = await store.LoadAsync(members[i].Pin, token).ConfigureAwait(false);
            if (loaded.Result.Status != KernelStoreStatus.Success) return AssetFailure(loaded.Result, members[i]);
            if (!SameReceipt(registration.Assets[i], loaded.Result.Registration!))
                return new("InvalidRegistration", members[i].Describe());
            payloads[i] = loaded.Bytes!;
        }
        return new(Registration: registration, Replay: DbSetReplay.Create(registration, targetUtc, payloads));
    }

    private async Task<DbSetResult> ReadEventAsync(string path, string id, string version, CancellationToken token)
    {
        try
        {
            // Windows can expose the name while the publishing rename still holds DELETE access.
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            // Each member embeds both its declaration and its acquisition receipt; bound the JSON read before allocation.
            if (input.Length <= 0 || input.Length > Math.Min(Array.MaxLength, 8192L + maxMembers * 65536L))
                return new("InvalidRegistration");
            var registration = await JsonSerializer.DeserializeAsync<DbSetRegistration>(input, Json, token).ConfigureAwait(false);
            if (DbSetFormat.Verify(registration, maxMembers, maxSetBytes, out var verified) is { } failure) return failure;
            if (verified!.Manifest.Id != id || verified.Manifest.Version != version) return new("InvalidRegistration");
            return new(Registration: verified);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new("Missing"); }
        catch (JsonException ex)
        { return new("InvalidRegistration", Acquisition: new(KernelStoreStatus.InvalidRegistration, Cause: ex)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new("StorageUnavailable", Acquisition: new(KernelStoreStatus.StorageUnavailable, Cause: ex)); }
    }

    private static bool SameReceipt(KernelRegistration a, KernelRegistration b) =>
        a.Length == b.Length && a.AcquiredUtc.EqualsExact(b.AcquiredUtc) && DbSetFormat.Matches(a.Pin, b.Pin);

    private static DbSetResult AssetFailure(KernelStoreResult read, DbSetMember member) =>
        new(read.Status.ToString(), member.Describe(), Acquisition: read);

    internal string EventPath(string id, string version)
    {
        string key = DbSetFormat.Hash("SPICE.NET/db-path/1", w => { w.Write(id); w.Write(version); });
        return Path.Combine(setsDirectory, key + ".json");
    }
}
