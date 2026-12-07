using System.Globalization;
using System.Security.Cryptography;

namespace SpiceNet.Core;

public enum GravityAssetStatus
{
    Success,
    InvalidMetadata,
    InvalidDigest,
    HashMismatch,
    InvalidContent,
    VersionConflict,
    Missing,
    InvalidEpoch,
    OutOfCoverage,
    SourceUnavailable
}

/// <summary>A pinned gravitational parameter and its inclusive validity interval in TDB seconds since J2000.</summary>
public sealed class GravityAsset
{
    public const int MaxContentBytes = 128;

    public double Km3PerSecond2 { get; }
    public string Id { get; }
    public string Version { get; }
    public Uri Source { get; }
    public string Sha256 { get; }
    public double ValidFromTdbSeconds { get; }
    public double ValidThroughTdbSeconds { get; }

    private GravityAsset(string id, string version, Uri source, string sha256,
        double validFromTdbSeconds, double validThroughTdbSeconds, double gm)
    {
        Id = id;
        Version = version;
        Source = source;
        Sha256 = sha256;
        ValidFromTdbSeconds = validFromTdbSeconds;
        ValidThroughTdbSeconds = validThroughTdbSeconds;
        Km3PerSecond2 = gm;
    }

    public bool Covers(double epochTdbSeconds) =>
        epochTdbSeconds >= ValidFromTdbSeconds && epochTdbSeconds <= ValidThroughTdbSeconds;

    public static GravityAssetStatus ValidateManifest(string id, string version, Uri source, string expectedSha256,
        double validFromTdbSeconds, double validThroughTdbSeconds)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version) ||
            source is not { IsAbsoluteUri: true } ||
            !double.IsFinite(validFromTdbSeconds) || !double.IsFinite(validThroughTdbSeconds) ||
            validFromTdbSeconds > validThroughTdbSeconds)
            return GravityAssetStatus.InvalidMetadata;

        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(char.IsAsciiHexDigit))
            return GravityAssetStatus.InvalidDigest;

        return GravityAssetStatus.Success;
    }

    /// <summary>
    /// Reads one invariant ASCII scalar GM in km³/s², up to 128 bytes including an optional final
    /// LF or CRLF. The expected SHA-256 covers every input byte and comes from the caller's manifest.
    /// Both coverage endpoints use TDB seconds since J2000.
    /// </summary>
    public static GravityAssetStatus Load(string id, string version, Uri source, string expectedSha256,
        double validFromTdbSeconds, double validThroughTdbSeconds, ReadOnlySpan<byte> content,
        out GravityAsset? asset)
    {
        asset = null;
        var validation = ValidateManifest(id, version, source, expectedSha256, validFromTdbSeconds, validThroughTdbSeconds);
        if (validation != GravityAssetStatus.Success) return validation;

        if (content.Length is 0 or > MaxContentBytes)
            return GravityAssetStatus.InvalidContent;

        // Hash and parse the same private copy even if the caller changes its input buffer.
        Span<byte> snapshot = stackalloc byte[content.Length];
        content.CopyTo(snapshot);
        string digest = Convert.ToHexString(SHA256.HashData(snapshot));
        if (!string.Equals(digest, expectedSha256, StringComparison.OrdinalIgnoreCase))
            return GravityAssetStatus.HashMismatch;

        ReadOnlySpan<byte> scalar = snapshot;
        if (scalar.EndsWith("\r\n"u8)) scalar = scalar[..^2];
        else if (scalar.EndsWith("\n"u8)) scalar = scalar[..^1];

        foreach (byte b in scalar)
        {
            if (!(b >= '0' && b <= '9' || b is (byte)'.' or (byte)'+' or (byte)'-' or (byte)'e' or (byte)'E'))
                return GravityAssetStatus.InvalidContent;
        }

        const NumberStyles format = NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent | NumberStyles.AllowLeadingSign;
        if (!double.TryParse(scalar, format, CultureInfo.InvariantCulture, out double gm) ||
            !double.IsFinite(gm) || gm <= 0)
            return GravityAssetStatus.InvalidContent;

        asset = new GravityAsset(id, version, source, digest, validFromTdbSeconds, validThroughTdbSeconds, gm);
        return GravityAssetStatus.Success;
    }
}
