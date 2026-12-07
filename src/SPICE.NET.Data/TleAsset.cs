using System.Security.Cryptography;
using System.Text;
using SpiceNet.Core;

namespace SpiceNet.Data;

public sealed record TleAssetPin(KernelPin Pin, DateTimeOffset ValidFromUtc, DateTimeOffset ValidThroughUtc);

/// <summary>A verified snapshot of one historical element set and its operator-specified applicability.</summary>
public sealed class TleAsset
{
    private readonly byte[] sourceBytes;
    public TleAssetPin AssetPin { get; }
    public TleElements Elements { get; }

    private TleAsset(TleAssetPin pin, TleElements elements, byte[] bytes) =>
        (AssetPin, Elements, sourceBytes) = (pin, elements, bytes);

    public static string? Load(TleAssetPin descriptor, ReadOnlySpan<byte> content, out TleAsset? asset)
    {
        asset = null;
        if (descriptor?.Pin is not { } pin || !KernelAssetStore.Valid(pin)) return "InvalidPin";
        if (descriptor.ValidFromUtc == default || descriptor.ValidThroughUtc == default ||
            descriptor.ValidFromUtc.Offset != TimeSpan.Zero || descriptor.ValidThroughUtc.Offset != TimeSpan.Zero ||
            descriptor.ValidFromUtc > descriptor.ValidThroughUtc) return "InvalidTleCoverage";
        if (content.Length is 0 or > 1024) return "InvalidTleLength";
        byte[] bytes = content.ToArray();
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), pin.Sha256, StringComparison.OrdinalIgnoreCase))
            return "HashMismatch";
        if (bytes.Any(b => b > 127)) return "InvalidTleEncoding";
        var parsed = TleParser.Parse(Encoding.ASCII.GetString(bytes));
        if (parsed.Elements is not { } elements) return parsed.Error;
        if (elements.EpochUtc < descriptor.ValidFromUtc || elements.EpochUtc > descriptor.ValidThroughUtc)
            return "TleEpochOutsideCoverage";
        asset = new(descriptor, elements, bytes);
        return null;
    }

    public string? Evaluate(Sgp4GravityModel gravityModel, double minutesSinceEpoch, out Sgp4Result? result)
    {
        result = null;
        if (!double.IsFinite(minutesSinceEpoch)) return "InvalidMinutesSinceEpoch";
        if (minutesSinceEpoch < (AssetPin.ValidFromUtc - Elements.EpochUtc).TotalMinutes ||
            minutesSinceEpoch > (AssetPin.ValidThroughUtc - Elements.EpochUtc).TotalMinutes)
            return "TleTargetOutsideCoverage";
        result = Sgp4Propagator.Propagate(Elements, gravityModel, minutesSinceEpoch);
        return result.Error;
    }

    internal byte[] Snapshot() => (byte[])sourceBytes.Clone();
}
