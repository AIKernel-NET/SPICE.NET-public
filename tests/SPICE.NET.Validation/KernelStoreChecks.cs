using System.Net;
using System.Security.Cryptography;
using SpiceNet.Core;
using SpiceNet.Data;

internal static class KernelStoreChecks
{
    private sealed class FrozenClock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    private sealed class FixtureTransport(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    private sealed class BrokenBody() : MemoryStream(new byte[8])
    {
        public readonly IOException Failure = new("Truncated response", new EndOfStreamException("peer closed"));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            Position == 0 ? base.ReadAsync(buffer[..1], token) : ValueTask.FromException<int>(Failure);
    }

    private sealed class StreamTransport(Stream stream) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
    }

    public static async Task RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("spice-kernel-check-").FullName;
        try
        {
            using var raw = typeof(LskChecks).Assembly.GetManifestResourceStream("fixtures.naif0012.tls")!;
            using var copy = new MemoryStream();
            await raw.CopyToAsync(copy);
            byte[] bytes = copy.ToArray();
            var pin = new KernelPin("NAIF-LSK", "naif0012",
                new Uri("https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls"), LskChecks.Digest);
            var before = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
            var store = new KernelAssetStore(root, 65536, new FrozenClock(before));
            using var client = new HttpClient(new FixtureTransport(bytes));
            var first = await store.FetchAsync(pin, client);
            Require(first.Registration?.AcquiredUtc == before && first.Registration.Length == 5257, "acquisition receipt");
            var second = await store.RegisterAsync(pin, new MemoryStream(bytes), before.AddHours(1));
            Require(second.Registration == first.Registration, "idempotent timestamp");

            var reopened = new KernelAssetStore(root, 65536);
            var loaded = await reopened.LoadAsync(pin);
            Require(loaded.Result.Status == KernelStoreStatus.Success && loaded.Bytes!.AsSpan().SequenceEqual(bytes), "durable snapshot");
            Require(LeapSecondsKernel.Load(pin.Id, pin.Version, pin.Source, pin.Sha256, new(1972,1,1),
                new(2025,12,31), loaded.Bytes!, out var parsed) == LskStatus.Success && parsed!.Entries.Length == 28,
                "registered LSK is usable");
            var restricted = await new KernelAssetStore(root, 4096).LoadAsync(pin);
            Require(restricted.Result.Status == KernelStoreStatus.SizeLimit && restricted.Bytes == null, "bounded load");
            byte[] changed = (byte[])bytes.Clone();
            changed[^1] ^= 1;
            var changedPin = pin with { Sha256 = Convert.ToHexString(SHA256.HashData(changed)) };
            var conflict = await store.RegisterAsync(changedPin, new MemoryStream(changed), before);
            Require(conflict.Status == KernelStoreStatus.VersionConflict, "version conflict");
            var next = changedPin with { Version = "synthetic-2" };
            var registrations = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
                store.RegisterAsync(next, new MemoryStream(changed), before.AddHours(2))));
            Require(registrations.All(r => r.Status == KernelStoreStatus.Success && r.Registration == registrations[0].Registration),
                "parallel registration");
            var bad = await store.RegisterAsync(pin with { Version = "rejected" }, new MemoryStream(changed), before);
            Require(bad.Status == KernelStoreStatus.HashMismatch && Directory.GetDirectories(root).Length == 2, "failed publication");
            Require(bad.Category == AcquisitionFailure.Integrity, "hash classified as integrity");
            using var broken = new BrokenBody();
            using var disconnect = new HttpClient(new StreamTransport(broken));
            var interrupted = await store.FetchAsync(pin with { Version = "partial" }, disconnect);
            Require(interrupted.Status == KernelStoreStatus.SourceUnavailable && interrupted.Category == AcquisitionFailure.Transport &&
                interrupted.Registration is null && ReferenceEquals(interrupted.Cause, broken.Failure) &&
                interrupted.Cause.InnerException is EndOfStreamException && Directory.GetDirectories(root).Length == 2,
                "body read interrupted, preserved inner cause, staging discarded");
            string occupied = Path.Combine(root, "occupied");
            File.WriteAllText(occupied, "fixture");
            var unwritable = await new KernelAssetStore(occupied, 65536).FetchAsync(pin, client);
            Require(unwritable.Status == KernelStoreStatus.StorageUnavailable && unwritable.Category == AcquisitionFailure.Storage &&
                unwritable.Registration is null && unwritable.Cause is IOException,
                "storage exception while publishing a downloaded asset");
            Console.WriteLine("PASS  acquisition failures: partial HTTP body=SourceUnavailable/transport (IOException -> EndOfStreamException), wrong SHA-256=HashMismatch/integrity, blocked destination=StorageUnavailable/storage");
            var payload = Directory.GetFiles(root, "payload", SearchOption.AllDirectories)
                .Single(path => File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes));
            await File.WriteAllBytesAsync(payload, changed);
            var corrupted = await store.LoadAsync(pin);
            Require(corrupted.Result.Status == KernelStoreStatus.HashMismatch && corrupted.Bytes == null, "on-read integrity");
            Console.WriteLine("PASS  kernel store: 5257 bytes verified on reopen, 2 versions, 4 concurrent receipts, tamper rejected");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("Kernel store check failed: " + name);
    }
}
