using SpiceNet.Core;

namespace SpiceNet.Data;

/// <summary>Trusted registration inputs supplied separately from the downloaded GM payload.</summary>
public sealed record GravityAssetManifest(string Id, string Version, Uri Source, string Sha256,
    double ValidFromTdbSeconds, double ValidThroughTdbSeconds);

public static class GravityAssetLoader
{
    /// <summary>Fetches one pinned GM scalar. On failure, the original catalog remains usable.</summary>
    public static async Task<(GravityAssetStatus Status, GravityAssetCatalog Catalog)> FetchAsync(
        GravityAssetCatalog catalog, GravityAssetManifest manifest, HttpClient client,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(client);
        if (manifest is null)
            return (GravityAssetStatus.InvalidMetadata, catalog);

        var validation = GravityAsset.ValidateManifest(manifest.Id, manifest.Version, manifest.Source,
            manifest.Sha256, manifest.ValidFromTdbSeconds, manifest.ValidThroughTdbSeconds);
        if (validation != GravityAssetStatus.Success)
            return (validation, catalog);
        if (manifest.Source.Scheme != Uri.UriSchemeHttps)
            return (GravityAssetStatus.InvalidMetadata, catalog);

        try
        {
            using var response = await client.GetAsync(manifest.Source,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (GravityAssetStatus.SourceUnavailable, catalog);
            if (response.Content.Headers.ContentLength is > GravityAsset.MaxContentBytes)
                return (GravityAssetStatus.InvalidContent, catalog);

            // Read one extra byte to detect oversized streamed bodies with no Content-Length.
            byte[] buffer = new byte[GravityAsset.MaxContentBytes + 1];
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            int length = 0;
            while (length < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                    break;
                length += read;
            }

            var status = catalog.Register(manifest.Id, manifest.Version, manifest.Source, manifest.Sha256,
                manifest.ValidFromTdbSeconds, manifest.ValidThroughTdbSeconds, buffer.AsSpan(0, length), out var updated);
            return (status, updated);
        }
        catch (HttpRequestException)
        {
            return (GravityAssetStatus.SourceUnavailable, catalog);
        }
        catch (IOException)
        {
            return (GravityAssetStatus.SourceUnavailable, catalog);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (GravityAssetStatus.SourceUnavailable, catalog);
        }
    }
}
