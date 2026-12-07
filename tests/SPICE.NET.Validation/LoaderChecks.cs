using System.Net;
using SpiceNet.Core;
using SpiceNet.Data;

internal static class LoaderChecks
{
    private sealed class Reply(Func<HttpResponseMessage> createResponse) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests++;
            return Task.FromResult(createResponse());
        }
    }

    private sealed class StreamingBody(byte[] bytes) : StreamContent(new MemoryStream(bytes))
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    public static async Task RunAsync()
    {
        var empty = GravityAssetCatalog.Empty;
        var manifest = new GravityAssetManifest("example.gm", "1", new Uri("https://example.invalid/gm"),
            "be3f8cf65805331b95c727ec31dbffd952dac7c3996f6e540438146b7fee6a74", -100, 100);
        var handler = new Reply(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamingBody("3.9860043543609598E+05"u8.ToArray())
        });
        using var client = new HttpClient(handler);
        var good = await GravityAssetLoader.FetchAsync(empty, manifest, client);
        if (good.Status != GravityAssetStatus.Success ||
            good.Catalog.Resolve(manifest.Id, manifest.Version, 0, out var asset) != GravityAssetStatus.Success ||
            asset?.Km3PerSecond2 != 398600.43543609598)
            throw new InvalidOperationException("Verified streamed GM could not be resolved.");

        var malformed = await GravityAssetLoader.FetchAsync(empty, manifest with { Sha256 = "invalid" }, client);
        if (malformed.Status != GravityAssetStatus.InvalidDigest || handler.Requests != 1)
            throw new InvalidOperationException("Invalid manifest reached the transport.");
        var tampered = await GravityAssetLoader.FetchAsync(empty, manifest with { Sha256 = new string('0', 64) }, client);
        if (tampered.Status != GravityAssetStatus.HashMismatch || !ReferenceEquals(tampered.Catalog, empty))
            throw new InvalidOperationException("Unverified download changed the catalog.");

        using var oversized = new HttpClient(new Reply(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamingBody(new byte[GravityAsset.MaxContentBytes + 1])
        }));
        var tooLong = await GravityAssetLoader.FetchAsync(empty, manifest, oversized);
        if (tooLong.Status != GravityAssetStatus.InvalidContent || !ReferenceEquals(tooLong.Catalog, empty))
            throw new InvalidOperationException("Oversized stream accepted.");

        using var unavailable = new HttpClient(new Reply(() => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var missing = await GravityAssetLoader.FetchAsync(empty, manifest, unavailable);
        if (missing.Status != GravityAssetStatus.SourceUnavailable || !ReferenceEquals(missing.Catalog, empty))
            throw new InvalidOperationException("Missing source changed the catalog.");

        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            await GravityAssetLoader.FetchAsync(empty, manifest, client, canceled.Token);
            throw new InvalidOperationException("Caller cancellation was lost.");
        }
        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
        Console.WriteLine("PASS  pinned HTTP retrieval, size limit, integrity, missing source and cancellation (offline)");
    }
}
