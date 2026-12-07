using System.Text.Json.Serialization;
using SpiceNet.Core;

namespace SpiceNet.Data;

public sealed record StoredTimeReplay([property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] int MaxAssetBytes, [property: JsonRequired] StoredReplayAsset<TimeKernelPin> Lsk,
    [property: JsonRequired] TimeConversionReplay Evaluation, [property: JsonRequired] TimeValue ExpectedValue)
{
    public static StoredTimeReplay Capture(TimeConversionResult result, byte[] lskContent, int maxAssetBytes)
    {
        if (result?.Replay is null || result.Value is null)
            throw new ArgumentException("A successful time conversion is required.", nameof(result));
        ArgumentNullException.ThrowIfNull(lskContent);
        return new(3, maxAssetBytes, new(result.Replay.Kernel, (byte[])lskContent.Clone()), result.Replay, result.Value);
    }

    internal static string? RestoreLsk(StoredReplayAsset<TimeKernelPin> input, int limit, out LeapSecondsKernel? lsk)
    {
        lsk = null;
        if (input?.Pin is not { } pin || input.Content is null ||
            !Uri.TryCreate(pin.Source, UriKind.Absolute, out var uri)) return "InvalidPin";
        var status = LeapSecondsKernel.Load(pin.Id, pin.Version, uri, pin.Sha256, pin.ValidFromUtc, pin.ValidThroughUtc,
            input.Content, out lsk, limit);
        return status == LskStatus.Success ? null : status.ToString();
    }

    public string? Reproduce(out TimeValue? value, out string? detail) =>
        Reproduce(out value, out detail, (int)DbSetManager.DefaultMaxSetBytes);

    public string? Reproduce(out TimeValue? value, out string? detail, int hostMaxAssetBytes)
    {
        value = null;
        detail = null;
        if (SchemaVersion is not (2 or 3) || MaxAssetBytes <= 0 || MaxAssetBytes > Array.MaxLength || Evaluation is null ||
            ExpectedValue is null) return "InvalidRecord";
        if (Evaluation.SchemaVersion != SchemaVersion - 1) return "ReplayMismatch";
        if (hostMaxAssetBytes <= 0 || MaxAssetBytes > hostMaxAssetBytes) return "ReplayAssetLimitExceeded";
        if (RestoreLsk(Lsk, MaxAssetBytes, out var lsk) is { } error) return "Lsk/" + error;
        var result = Evaluation.Reproduce(lsk);
        detail = result.CoverageDetail;
        if (result.Error is { } cause) return cause.ToString();
        if (ExpectedValue != result.Value) return "OutputMismatch";
        value = result.Value;
        return null;
    }
}

public sealed record StoredFrameAssets([property: JsonRequired] StoredReplayAsset<TimeKernelPin>? Lsk,
    [property: JsonRequired] StoredReplayAsset<KernelPin>? Nutation,
    [property: JsonRequired] StoredReplayAsset<EarthOrientationPin>? Eop)
{
    public string? Restore(FramePositionRequest request, int limit, out LeapSecondsKernel? lsk,
        out Nutation1980Table? nutation, out EarthOrientationSeries? eop)
    {
        (lsk, nutation, eop) = (null, null, null);
        if (limit <= 0 || limit > Array.MaxLength || request?.Epoch is null) return "InvalidRecord";
        if (request.From == request.To) return "InvalidRoute";
        if (!request.RequiresLsk && Lsk != null || !request.RequiresNutation && Nutation != null ||
            !request.RequiresEop && Eop != null) return "UnusedAsset";
        if (request.RequiresLsk)
        {
            if (Lsk is null) return "MissingLsk";
            if (StoredTimeReplay.RestoreLsk(Lsk, limit, out lsk) is { } error) return "Lsk/" + error;
        }
        if (request.RequiresNutation)
        {
            if (Nutation is null) return "MissingNutation";
            if (Nutation.Pin is not { } pin || pin.Id != Nutation1980Table.Id || pin.Version != Nutation1980Table.Version ||
                pin.Source?.OriginalString != Nutation1980Table.Source ||
                !string.Equals(pin.Sha256, Nutation1980Table.Sha256, StringComparison.OrdinalIgnoreCase))
                return "Nutation/UnsupportedPin";
            if (Nutation.Content is null || Nutation.Content.Length > limit) return "Nutation/SizeLimit";
            var status = Nutation1980Table.Load(Nutation.Content, out nutation);
            if (status != NutationTableStatus.Success) return "Nutation/" + status;
        }
        if (request.RequiresEop)
        {
            if (Eop is null) return "MissingEop";
            if (Eop.Pin is not { } pin || Eop.Content is null || !Uri.TryCreate(pin.Source, UriKind.Absolute, out var uri))
                return "Eop/InvalidPin";
            var status = EarthOrientationSeries.Load(pin.Id, pin.Version, uri, pin.Sha256, pin.FirstMidnightUtc,
                pin.LastMidnightUtc, Eop.Content, out eop, limit);
            if (status != EarthOrientationLoadError.Success) return "Eop/" + status;
        }
        return null;
    }
}

public sealed record StoredFrameReplay([property: JsonRequired] int SchemaVersion, [property: JsonRequired] int MaxAssetBytes,
    [property: JsonRequired] StoredFrameAssets Assets, [property: JsonRequired] FramePositionReplay Evaluation,
    [property: JsonRequired] StoredVectorBits ExpectedPositionKm)
{
    public static StoredFrameReplay Capture(FramePositionResult result, StoredFrameAssets assets, int maxAssetBytes)
    {
        if (result?.Replay is null || result.PositionKm is not { } position)
            throw new ArgumentException("A successful frame conversion is required.", nameof(result));
        ArgumentNullException.ThrowIfNull(assets);
        var snapshot = new StoredFrameAssets(Copy(assets.Lsk), Copy(assets.Nutation), Copy(assets.Eop));
        return new(3, maxAssetBytes, snapshot, result.Replay, StoredVectorBits.Capture(position));
    }

    private static StoredReplayAsset<T>? Copy<T>(StoredReplayAsset<T>? asset) =>
        asset is null ? null : asset with { Content = (byte[])asset.Content.Clone() };

    public string? Reproduce(out Vector3d? position, out string? detail) =>
        Reproduce(out position, out detail, (int)DbSetManager.DefaultMaxSetBytes);

    public string? Reproduce(out Vector3d? position, out string? detail, int hostMaxAssetBytes)
    {
        position = null;
        detail = null;
        if (SchemaVersion is not (2 or 3) || Assets is null || Evaluation?.Request is null || ExpectedPositionKm is null)
            return "InvalidRecord";
        if (Evaluation.SchemaVersion != SchemaVersion - 1) return "ReplayMismatch";
        if (hostMaxAssetBytes <= 0 || MaxAssetBytes > hostMaxAssetBytes ||
            (long)(Assets.Lsk?.Content?.Length ?? 0) + (Assets.Nutation?.Content?.Length ?? 0) +
            (Assets.Eop?.Content?.Length ?? 0) > hostMaxAssetBytes) return "ReplayAssetLimitExceeded";
        var error = Assets.Restore(Evaluation.Request, MaxAssetBytes, out var lsk, out var nutation, out var eop);
        if (error is not null) return error;
        var result = Evaluation.Reproduce(lsk, nutation, eop);
        detail = result.AssetDetail;
        if (result.Error is not null) return result.Error;
        if (StoredVectorBits.Capture(result.PositionKm!.Value) != ExpectedPositionKm) return "OutputMismatch";
        position = result.PositionKm;
        return null;
    }
}
