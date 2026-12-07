using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpiceNet.Data;

/// <summary>The expected digest is supplied independently from the downloaded payload.</summary>
public sealed record KernelPin(string Id, string Version, Uri Source, string Sha256);

public sealed record KernelRegistration([property: JsonRequired] KernelPin Pin,
    [property: JsonRequired] DateTimeOffset AcquiredUtc, [property: JsonRequired] int Length);

public enum KernelStoreStatus
{
    Success, InvalidPin, Missing, VersionConflict, HashMismatch, InvalidRegistration,
    SizeLimit, SourceUnavailable, StorageUnavailable
}

public enum AcquisitionFailure { Transport, Integrity, Storage }

public sealed record KernelStoreResult(KernelStoreStatus Status, KernelRegistration? Registration = null,
    [property: JsonIgnore] Exception? Cause = null)
{
    public AcquisitionFailure? Category => Status switch
    {
        KernelStoreStatus.SourceUnavailable => AcquisitionFailure.Transport,
        KernelStoreStatus.StorageUnavailable or KernelStoreStatus.Missing => AcquisitionFailure.Storage,
        KernelStoreStatus.HashMismatch or KernelStoreStatus.VersionConflict or KernelStoreStatus.InvalidRegistration
            or KernelStoreStatus.SizeLimit or KernelStoreStatus.InvalidPin => AcquisitionFailure.Integrity,
        _ => null
    };
}

/// <summary>A private local store of immutable registration events, keyed by (id, version).</summary>
public sealed class KernelAssetStore
{
    private readonly string root;
    private readonly int maxBytes;
    private readonly TimeProvider clock;
    private const int MaxMetadataBytes = 16 * 1024;

    public KernelAssetStore(string directory, int maxAssetBytes, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAssetBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxAssetBytes, Array.MaxLength);
        root = Path.GetFullPath(directory);
        maxBytes = maxAssetBytes;
        this.clock = clock ?? TimeProvider.System;
    }

    public async Task<KernelStoreResult> FetchAsync(KernelPin pin, HttpClient client, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!Valid(pin)) return new(KernelStoreStatus.InvalidPin);
        try
        {
            using var response = await client.GetAsync(pin.Source, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                return new(KernelStoreStatus.SourceUnavailable, Cause: new HttpRequestException(
                    $"Expected HTTP 200, received {(int)response.StatusCode}.", null, response.StatusCode));
            if (response.Content.Headers.ContentLength > maxBytes) return new(KernelStoreStatus.SizeLimit);
            using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            return await RegisterAsync(pin, body, clock.GetUtcNow(), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsReadFailure(ex, token)) { return new(KernelStoreStatus.SourceUnavailable, Cause: ex); }
    }

    /// <summary>Atomically commits bytes and metadata together after hashing. Repeated versions retain their first receipt.</summary>
    public async Task<KernelStoreResult> RegisterAsync(KernelPin pin, Stream content, DateTimeOffset acquiredUtc,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!Valid(pin)) return new(KernelStoreStatus.InvalidPin);
        if (acquiredUtc == default || acquiredUtc.Offset != TimeSpan.Zero) return new(KernelStoreStatus.InvalidRegistration);
        string final = EntryPath(pin);
        string staging = Path.Combine(root, ".incoming-" + Guid.NewGuid().ToString("N"));
        bool ownsStaging = false;
        try
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(staging);
            ownsStaging = true;
            int length = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var output = new FileStream(Path.Combine(staging, "payload"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] scratch = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (true)
                    {
                        int count;
                        try { count = await content.ReadAsync(scratch.AsMemory(), token).ConfigureAwait(false); }
                        catch (Exception ex) when (IsReadFailure(ex, token))
                        {
                            return new(KernelStoreStatus.SourceUnavailable, Cause: ex);
                        }
                        if (count == 0) break;
                        if (count > maxBytes - length) return new(KernelStoreStatus.SizeLimit);
                        hash.AppendData(scratch, 0, count);
                        await output.WriteAsync(scratch.AsMemory(0, count), token).ConfigureAwait(false);
                        length += count;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(scratch); }
            }
            if (!string.Equals(Convert.ToHexString(hash.GetHashAndReset()), pin.Sha256, StringComparison.OrdinalIgnoreCase))
                return new(KernelStoreStatus.HashMismatch);
            if (length == 0) return new(KernelStoreStatus.InvalidRegistration);
            var receipt = new KernelRegistration(pin with { Sha256 = pin.Sha256.ToUpperInvariant() }, acquiredUtc, length);
            byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(receipt);
            if (metadata.Length > MaxMetadataBytes) return new(KernelStoreStatus.InvalidRegistration);
            await File.WriteAllBytesAsync(Path.Combine(staging, "registration.json"), metadata, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try
            {
                Directory.Move(staging, final);
                ownsStaging = false;
                return new(KernelStoreStatus.Success, receipt);
            }
            catch (IOException) when (Directory.Exists(final))
            {
                var existing = await LoadAsync(pin, token).ConfigureAwait(false);
                return existing.Result;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(KernelStoreStatus.StorageUnavailable, Cause: ex); }
        finally
        {
            if (ownsStaging)
            {
                try
                {
                    File.Delete(Path.Combine(staging, "payload"));
                    File.Delete(Path.Combine(staging, "registration.json"));
                    Directory.Delete(staging);
                }
                catch (IOException) { /* An abandoned staging directory is never a registered version. */ }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Verifies the complete payload against the caller's pin before exposing a private byte snapshot.</summary>
    public async Task<(KernelStoreResult Result, byte[]? Bytes)> LoadAsync(KernelPin pin, CancellationToken token = default)
    {
        if (!Valid(pin)) return (new(KernelStoreStatus.InvalidPin), null);
        string entry = EntryPath(pin);
        try
        {
            using var metadata = File.OpenRead(Path.Combine(entry, "registration.json"));
            if (metadata.Length is <= 0 or > MaxMetadataBytes) return (new(KernelStoreStatus.InvalidRegistration), null);
            var metadataBytes = new byte[(int)metadata.Length];
            await metadata.ReadExactlyAsync(metadataBytes, token).ConfigureAwait(false);
            var record = JsonSerializer.Deserialize<KernelRegistration>(metadataBytes);
            if (record == null || !Valid(record.Pin) || record.AcquiredUtc == default ||
                record.AcquiredUtc.Offset != TimeSpan.Zero || record.Length <= 0)
                return (new(KernelStoreStatus.InvalidRegistration), null);
            if (record.Pin.Id != pin.Id || record.Pin.Version != pin.Version || record.Pin.Source.OriginalString != pin.Source.OriginalString ||
                !string.Equals(record.Pin.Sha256, pin.Sha256, StringComparison.OrdinalIgnoreCase))
                return (new(KernelStoreStatus.VersionConflict), null);
            using var data = File.OpenRead(Path.Combine(entry, "payload"));
            if (data.Length > maxBytes) return (new(KernelStoreStatus.SizeLimit), null);
            if (data.Length != record.Length) return (new(KernelStoreStatus.HashMismatch), null);
            byte[] snapshot = new byte[record.Length];
            await data.ReadExactlyAsync(snapshot, token).ConfigureAwait(false);
            if (data.ReadByte() != -1 || !string.Equals(Convert.ToHexString(SHA256.HashData(snapshot)), pin.Sha256, StringComparison.OrdinalIgnoreCase))
                return (new(KernelStoreStatus.HashMismatch), null);
            return (new(KernelStoreStatus.Success, record), snapshot);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return (new(KernelStoreStatus.Missing, Cause: ex), null); }
        catch (JsonException ex) { return (new(KernelStoreStatus.InvalidRegistration, Cause: ex), null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return (new(KernelStoreStatus.StorageUnavailable, Cause: ex), null); }
    }

    private static bool IsReadFailure(Exception ex, CancellationToken token) =>
        ex is IOException or HttpRequestException or UnauthorizedAccessException ||
        ex is OperationCanceledException && !token.IsCancellationRequested;

    internal static bool Valid(KernelPin? pin) =>
        pin is not null && !string.IsNullOrWhiteSpace(pin.Id) && pin.Id.Length <= 256 &&
        !string.IsNullOrWhiteSpace(pin.Version) && pin.Version.Length <= 256 &&
        !pin.Id.Contains('\0') && !pin.Version.Contains('\0') &&
        pin.Source is { IsAbsoluteUri: true } && pin.Source.Scheme == Uri.UriSchemeHttps &&
        pin.Source.OriginalString.Length <= 2048 && pin.Source.UserInfo.Length == 0 &&
        pin.Sha256 is { Length: 64 } && pin.Sha256.All(char.IsAsciiHexDigit);

    private string EntryPath(KernelPin pin)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pin.Id + "\0" + pin.Version)));
        return Path.Combine(root, key);
    }
}
