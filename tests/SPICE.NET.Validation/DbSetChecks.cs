using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Net;
using SpiceNet.Data;

internal static class DbSetChecks
{
    private static readonly DateTimeOffset Epoch = new(2020, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Acquired = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixtureSource : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var response = request.RequestUri!.AbsolutePath == "/spice/fetch-success"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("online fixture"u8.ToArray()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
            return Task.FromResult(response);
        }
    }

    public static async Task RunAsync()
    {
        if (OperatingSystem.IsWindows()) await CheckReadDuringPublicationAsync();

        string directory = Directory.CreateTempSubdirectory("spice-db-check-").FullName;
        string saved;
        try
        {
            var store = new KernelAssetStore(directory, 1024);
            var manager = new DbSetManager(directory, 1024, new Clock(Acquired.AddDays(1)));
            var gm = await Register(store, "earth-gm", "v1", "398600.4418");
            var labels = await Register(store, "axis-labels", "v1", "ICRF");
            var a = new DbSetMember("gravity", gm, Epoch.AddDays(-2), Epoch.AddDays(2));
            var b = new DbSetMember("labels", labels, Epoch.AddDays(-1), Epoch.AddDays(1));
            var manifest = new DbSetManifest("example-set", "v1", [b, a]);
            var registrations = await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
                manager.RegisterAsync(i % 2 == 0 ? manifest : manifest with { Members = [a, b] })));
            foreach (var result in registrations)
                if (result.Error != null || result.Registration == null)
                    throw new InvalidOperationException($"Concurrent DB registration failed: {result.Error}, {result.Detail}",
                        result.Acquisition?.Cause);
            var receipt = registrations[0].Registration!;
            string hash = receipt.SetSha256;
            // Independent Python hashlib/struct encoding of these role-sorted members, UTF-8 lengths and UTC ticks.
            Require(hash == "09BEC317B37A736DC22C655D9DDE5323B197F98EE289E02EF3887EF5028A56A9",
                "canonical DB set SHA-256 reference");
            Require(registrations.All(r => r.Error == null && r.Registration?.SetSha256 == hash &&
                r.Registration.RegisteredUtc == receipt.RegisteredUtc), "atomic concurrent idempotent registration");
            Require(receipt.RegisteredUtc == Acquired.AddDays(1) && receipt.Assets.Length == 2 &&
                receipt.Assets.All(p => p.AcquiredUtc == Acquired) &&
                receipt.Manifest.Members.Select(m => m.Role).SequenceEqual(["gravity", "labels"]) &&
                receipt.Assets[0].Pin == gm && receipt.Assets[1].Pin == labels,
                "canonical role order and asset provenance");
            var reopened = new DbSetManager(directory, 1024, new Clock(Acquired.AddDays(2)));
            var retry = await reopened.RegisterAsync(manifest);
            Require(retry.Error == null && retry.Registration?.RegisteredUtc == receipt.RegisteredUtc,
                "idempotent registration keeps the first UTC event");
            var positive = await reopened.LoadAsync(manifest.Id, manifest.Version, hash, Epoch);
            var replay = positive.Replay ?? throw new InvalidOperationException("Missing DB load replay");
            Require(positive.Error == null && replay.Registration.SetSha256 == hash &&
                Encoding.ASCII.GetString(replay.Payloads[0]) == "398600.4418" &&
                Encoding.ASCII.GetString(replay.Payloads[1]) == "ICRF", "freshly reopened set and payloads");
            saved = JsonSerializer.Serialize(replay);
            foreach (var utc in new[] { b.ValidFromUtc, b.ValidThroughUtc })
                Require((await reopened.LoadAsync(manifest.Id, manifest.Version, hash, utc)).Replay != null,
                    "closed UTC interval");
            foreach (var utc in new[] { b.ValidFromUtc.AddTicks(-1), b.ValidThroughUtc.AddTicks(1) })
            {
                var rejected = await reopened.LoadAsync(manifest.Id, manifest.Version, hash, utc);
                Rejected(rejected, "OutsideCoverage");
                Require(rejected.Detail != null && rejected.Detail.Contains(labels.Id, StringComparison.Ordinal) &&
                    rejected.Detail.Contains("2019-12-31", StringComparison.Ordinal) &&
                    rejected.Detail.Contains("2020-01-02", StringComparison.Ordinal), "offending asset and both UTC bounds");
            }
            Rejected(await reopened.LoadAsync(manifest.Id, manifest.Version, new string('0', 64), Epoch), "SetHashMismatch");
            Rejected(await new DbSetManager(directory, 1024, maxMembers: 1)
                .LoadAsync(manifest.Id, manifest.Version, hash, Epoch), "MemberLimitExceeded");
            Rejected(await new DbSetManager(directory, 1024, maxSetBytes: 12)
                .LoadAsync(manifest.Id, manifest.Version, hash, Epoch), "SetSizeLimitExceeded");
            var gm2 = await Register(store, gm.Id, "v2", "398600.435");
            var changed = manifest with { Members = [a with { Pin = gm2 }, b] };
            Rejected(await reopened.RegisterAsync(changed), "VersionConflict");
            var next = await reopened.RegisterAsync(changed with { Version = "v2" });
            Require(next.Error == null && next.Registration is not null && next.Registration.SetSha256 != hash, "append a new version");
            Require((await reopened.LoadAsync(manifest.Id, "v1", hash, Epoch)).Replay != null,
                "prior version remains accessible");
            var missing = manifest with { Version = "no-member", Members = [a, b with { Pin = labels with { Version = "missing" } }] };
            Rejected(await reopened.RegisterAsync(missing), "Missing");
            var repaired = await reopened.RegisterAsync(missing with { Members = [a, b] });
            Require(repaired.Registration?.SetSha256 == hash && repaired.Registration.EventSha256 != receipt.EventSha256,
                "failed registration did not publish a partial manifest; identical membership in a new event retains its set identity");
            Rejected(await reopened.RegisterAsync(manifest with { Version = "duplicate", Members = [a, a] }), "InvalidManifest");
            var alias = a with { Role = "gravity-alias", Pin = gm with { Sha256 = gm.Sha256.ToLowerInvariant() } };
            var aliases = manifest with { Version = "aliases", Members = [a, alias] };
            var aliasEvent = (await reopened.RegisterAsync(aliases)).Registration!;
            var aliasReplay = (await reopened.LoadAsync(aliases.Id, aliases.Version, aliasEvent.SetSha256, Epoch)).Replay!;
            Require(aliasReplay.Reproduce().Error == null && aliasReplay.Payloads[0].AsSpan().SequenceEqual(aliasReplay.Payloads[1]),
                "two roles may alias the same pinned asset");
            // Independent SHA-256 fixtures. The second event and load hashes cover the changed receipt itself.
            Require(aliasReplay.OutputSha256 == "8F19DEBC2826F3B4854D5FDDC9626ABB9EF2C3AE11C59F5BF7A359F72B6C3F36",
                "alias load fingerprint");
            var aliasReceipts = (KernelRegistration[])aliasEvent.Assets.Clone();
            aliasReceipts[1] = aliasReceipts[1] with { AcquiredUtc = Acquired.AddTicks(1) };
            var contradictory = aliasReplay with
            {
                Registration = aliasEvent with { Assets = aliasReceipts,
                    EventSha256 = "F78E8463EAF41618566E4CFC64AAE93C97B33AB2C59AAEA5BA58B71BB2F382CD" },
                OutputSha256 = "AA5740713F10068205ED16D436905AE7B0F65520B8A83A6FDA297271B5C3FBF0"
            };
            var badReceipt = contradictory.Reproduce();
            Rejected(badReceipt, "InvalidRegistration");
            Require(badReceipt.Detail?.Contains(alias.Role, StringComparison.Ordinal) == true,
                "differing first acquisition time reported for the alias");
            Console.WriteLine("PASS  DB replay: matching receipts on aliases accepted; consistently rehashed aliases with different acquisition times refused");
            foreach (var incompatiblePin in new[] { gm with { Source = new("https://example.org/different") },
                gm with { Sha256 = new string('A', 64) } })
            {
                var conflicting = aliases with { Members = [a, alias with { Pin = incompatiblePin }] };
                Rejected(await reopened.RegisterAsync(conflicting), "VersionConflict");
                var badAlias = aliasReplay with { Registration = aliasEvent with { Manifest = conflicting } };
                Rejected(badAlias.Reproduce(), "VersionConflict");
            }
            Rejected(await reopened.RegisterAsync(manifest with { Version = "reversed", Members = [a with
                { ValidThroughUtc = a.ValidFromUtc.AddTicks(-1) }] }), "InvalidManifest");

            using var endpoint = new FixtureSource();
            using var http = new HttpClient(endpoint);
            string fetchedDigest = Convert.ToHexString(SHA256.HashData("online fixture"u8));
            var fresh = new KernelPin("fetch-success", "v1", new("https://example.org/spice/fetch-success"), fetchedDigest);
            var absent = new KernelPin("fetch-missing", "v1", new("https://example.org/spice/fetch-missing"), fetchedDigest);
            var fetch = manifest with { Version = "fetch", Members = [a with { Pin = fresh }, b] };
            var fetched = await reopened.FetchAndRegisterAsync(fetch, http);
            Require(fetched.Error == null && fetched.Registration != null && endpoint.Requests == 1 &&
                fetched.Registration.Assets[0].Pin == fresh, "fetch missing member and reuse existing bytes");
            Require((await reopened.FetchAndRegisterAsync(fetch, http)).Error == null && endpoint.Requests == 1,
                "repeated registration does not contact the source");
            var unavailable = fetch with { Version = "unavailable", Members = [a with { Pin = fresh }, b with { Pin = absent }] };
            var notFound = await reopened.FetchAndRegisterAsync(unavailable, http);
            Rejected(notFound, "SourceUnavailable");
            Require(notFound.Acquisition?.Category == AcquisitionFailure.Transport &&
                notFound.Acquisition.Cause is HttpRequestException { StatusCode: HttpStatusCode.NotFound },
                "DB fetch retains acquisition classification and HTTP cause");
            Require((await reopened.RegisterAsync(unavailable with { Members = [a, b] })).Registration != null &&
                endpoint.Requests == 2, "HTTP failure leaves set version available for a valid registration");
            Console.WriteLine("PASS  DB fetch: one HTTPS mock for one missing member, zero on retry, HTTP 404 published no set");

            string suffix = Encoding.ASCII.GetString(replay.Payloads[1]);
            string storedLabels = Directory.GetFiles(directory, "payload", SearchOption.AllDirectories)
                .Single(path => File.ReadAllText(path) == suffix);
            await File.WriteAllBytesAsync(storedLabels, "BAD!"u8.ToArray());
            Rejected(await reopened.LoadAsync(manifest.Id, manifest.Version, hash, Epoch), "HashMismatch");
            await File.WriteAllBytesAsync(storedLabels, "ICRF"u8.ToArray());
            string eventFile = reopened.EventPath(manifest.Id, manifest.Version);
            string eventJson = await File.ReadAllTextAsync(eventFile);
            await File.WriteAllTextAsync(eventFile, eventJson.Replace(receipt.EventSha256, new string('0', 64), StringComparison.Ordinal));
            Rejected(await reopened.LoadAsync(manifest.Id, manifest.Version, hash, Epoch), "SetHashMismatch");
            Console.WriteLine("PASS  DB set: four concurrent registrations, input-order independence, acquisition/registration timestamps, version conflict/update, missing-member rollback");
            Console.WriteLine($"PASS  DB load: canonical SHA-256 {hash}; both endpoints accepted, one tick outside each rejected with asset and interval; wrong set, corrupted member and modified on-disk event refused");
        }
        finally { CleanUp(directory); }

        var archived = JsonSerializer.Deserialize<DbSetReplay>(saved)
            ?? throw new InvalidOperationException("Could not deserialize DB replay");
        var restored = archived.Reproduce();
        Require(restored.Error == null && restored.Replay?.OutputSha256 == archived.OutputSha256 &&
            restored.Registration?.SetSha256 == archived.Registration.SetSha256, "replay without a store");
        var changedBytes = archived.Payloads.Select(bytes => bytes.ToArray()).ToArray();
        changedBytes[0][0] ^= 1;
        Rejected((archived with { Payloads = changedBytes }).Reproduce(), "HashMismatch");
        Rejected((archived with { OutputSha256 = new string('0', 64) }).Reproduce(), "ReplayOutputMismatch");
        Rejected((archived with { TargetUtc = archived.TargetUtc.AddTicks(1) }).Reproduce(), "ReplayOutputMismatch");
        var modifiedEvent = archived.Registration with { RegisteredUtc = archived.Registration.RegisteredUtc.AddTicks(1) };
        Rejected((archived with { Registration = modifiedEvent }).Reproduce(), "SetHashMismatch");
        Console.WriteLine($"PASS  DB standalone replay: store removed, output SHA-256 {archived.OutputSha256}, payload and expected digest tampering refused");
    }

    private static async Task CheckReadDuringPublicationAsync()
    {
        var directory = Directory.CreateTempSubdirectory("spice-db-publication-");
        try
        {
            var store = new KernelAssetStore(directory.FullName, 1024);
            var pin = await Register(store, "labels", "v1", "ICRF");
            var member = new DbSetMember("labels", pin, Epoch.AddDays(-1), Epoch.AddDays(1));
            var manifest = new DbSetManifest("publication-check", "v1", [member]);
            var writer = new DbSetManager(directory.FullName, 1024, new Clock(Acquired));
            var original = (await writer.RegisterAsync(manifest)).Registration
                ?? throw new InvalidOperationException("Missing publication test receipt");
            var reader = new DbSetManager(directory.FullName, 1024, new Clock(Acquired.AddDays(1)));
            // An index can refer to the same event without being its registration file.
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "sets", "index.json"),
                JsonSerializer.Serialize(new { original.EventSha256 }));
            string eventFile = reader.EventPath(manifest.Id, manifest.Version);
            // Hold DELETE access like the publisher's rename; only this fixture's receipt is deleted on close.
            using var publication = File.OpenHandle(eventFile, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, FileOptions.DeleteOnClose);
            var concurrent = await reader.RegisterAsync(manifest);
            Require(concurrent.Registration?.EventSha256 == original.EventSha256,
                $"read the original receipt during publication: {concurrent.Error}");
        }
        finally { CleanUp(directory.FullName); }
        Console.WriteLine("PASS  DB publication: original receipt readable while the publisher holds DELETE access");
    }

    private static void CleanUp(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"DB test cleanup: {directory}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    internal static Task<KernelPin> Register(KernelAssetStore store, string id, string version, string text) =>
        Register(store, id, version, Encoding.ASCII.GetBytes(text));

    internal static async Task<KernelPin> Register(KernelAssetStore store, string id, string version, byte[] content)
    {
        var pin = new KernelPin(id, version, new Uri($"https://example.org/spice/{id}"),
            Convert.ToHexString(SHA256.HashData(content)));
        using var stream = new MemoryStream(content);
        Require((await store.RegisterAsync(pin, stream, Acquired)).Status == KernelStoreStatus.Success, "member setup " + id);
        return pin;
    }

    private static void Rejected(DbSetResult result, string error)
    {
        Require(result.Error == error && result.Replay == null && result.Registration == null,
            $"expected {error} without partial result, got {result.Error ?? "success"} ({result.Detail})");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("DB set check failed: " + message);
    }
}
