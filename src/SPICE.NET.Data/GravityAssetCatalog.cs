using System.Collections.Immutable;
using SpiceNet.Core;

namespace SpiceNet.Data;

/// <summary>Immutable snapshot with ordinal, case-sensitive asset identifiers and versions.</summary>
public sealed class GravityAssetCatalog
{
    private readonly ImmutableDictionary<(string Id, string Version), GravityAsset> assets;

    public static GravityAssetCatalog Empty { get; } =
        new(ImmutableDictionary<(string Id, string Version), GravityAsset>.Empty);

    private GravityAssetCatalog(ImmutableDictionary<(string Id, string Version), GravityAsset> assets)
    {
        this.assets = assets;
    }

    /// <summary>Re-registering identical content and metadata is idempotent. A version conflict preserves the snapshot.</summary>
    public GravityAssetStatus Register(string id, string version, Uri source, string expectedSha256,
        double validFromTdbSeconds, double validThroughTdbSeconds, ReadOnlySpan<byte> content,
        out GravityAssetCatalog updated)
    {
        updated = this;
        var status = GravityAsset.Load(id, version, source, expectedSha256, validFromTdbSeconds,
            validThroughTdbSeconds, content, out var loaded);
        if (status != GravityAssetStatus.Success) return status;

        var key = (id, version);
        if (assets.TryGetValue(key, out var existing))
        {
            if (existing.Sha256 != loaded!.Sha256 || existing.Source.OriginalString != source.OriginalString ||
                existing.ValidFromTdbSeconds != validFromTdbSeconds || existing.ValidThroughTdbSeconds != validThroughTdbSeconds)
                return GravityAssetStatus.VersionConflict;

            return GravityAssetStatus.Success;
        }

        updated = new GravityAssetCatalog(assets.Add(key, loaded!));
        return GravityAssetStatus.Success;
    }

    public GravityAssetStatus Resolve(string id, string version, double epochTdbSeconds, out GravityAsset? asset)
    {
        asset = null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(version))
            return GravityAssetStatus.InvalidMetadata;
        if (!double.IsFinite(epochTdbSeconds)) return GravityAssetStatus.InvalidEpoch;
        if (!assets.TryGetValue((id, version), out var candidate)) return GravityAssetStatus.Missing;
        if (!candidate.Covers(epochTdbSeconds)) return GravityAssetStatus.OutOfCoverage;

        asset = candidate;
        return GravityAssetStatus.Success;
    }
}
