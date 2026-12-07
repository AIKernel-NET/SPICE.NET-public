using System.Globalization;
using SpiceNet.Core;
using SpiceNet.Data;

internal static class FrameCommands
{
    private sealed record Assets(TimeKernelPin? Lsk = null, KernelPin? Nutation = null, EarthOrientationPin? Eop = null);
    private sealed record ConvertInput(Assets Assets, FramePositionRequest Request);
    private sealed record LegacyReplayInput(Assets Assets, FramePositionReplay Replay);

    internal static async Task<int> RunAsync(string[] args)
    {
        string command = args[0];
        if (command == "frame-replay" && args.Length == 1)
        {
            var stored = await CliOutput.ReadReplayAsync<StoredFrameReplay>();
            var error = stored.Reproduce(out var position, out var detail, ReplayInput.Host().AssetBytes);
            return error is not null ? CliOutput.Fail(command, error, detail) :
                CliOutput.Success(new { schemaVersion = 1, ok = true, command, positionKm = position, replay = stored,
                    verifiedOriginalOutput = true, matchesRecordedOutput = true });
        }
        if (args.Length != 3 || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int limit) ||
            limit <= 0 || limit > Array.MaxLength)
            return CliOutput.Fail(command, "InvalidArguments");
        var store = new KernelAssetStore(args[1], limit);
        Assets assets;
        FramePositionRequest request;
        FramePositionReplay? replay = null;
        if (command == "frame-replay")
        {
            (assets, replay) = await CliOutput.ReadReplayAsync<LegacyReplayInput>();
            request = replay.Request;
        }
        else (assets, request) = await CliOutput.ReadAsync<ConvertInput>();

        if (request.Epoch is null || request.From == request.To) return CliOutput.Fail(command, "InvalidRoute");
        if (!request.RequiresLsk && assets.Lsk != null || !request.RequiresNutation && assets.Nutation != null ||
            !request.RequiresEop && assets.Eop != null) return CliOutput.Fail(command, "UnusedAsset");
        StoredReplayAsset<TimeKernelPin>? lskAsset = null;
        StoredReplayAsset<KernelPin>? nutationAsset = null;
        StoredReplayAsset<EarthOrientationPin>? eopAsset = null;
        if (request.RequiresLsk)
        {
            if (assets.Lsk is not { } pin) return CliOutput.Fail(command, "MissingLsk");
            if (!Uri.TryCreate(pin.Source, UriKind.Absolute, out var uri)) return CliOutput.Fail(command, "Lsk/InvalidPin");
            var (read, bytes) = await store.LoadAsync(new(pin.Id, pin.Version, uri, pin.Sha256));
            if (bytes is null) return CliOutput.Fail(command, "Lsk/" + read.Status);
            lskAsset = new(pin, bytes);
        }
        if (request.RequiresNutation)
        {
            if (assets.Nutation is not { } pin) return CliOutput.Fail(command, "MissingNutation");
            if (pin.Id != Nutation1980Table.Id || pin.Version != Nutation1980Table.Version ||
                pin.Source.OriginalString != Nutation1980Table.Source ||
                !string.Equals(pin.Sha256, Nutation1980Table.Sha256, StringComparison.OrdinalIgnoreCase))
                return CliOutput.Fail(command, "Nutation/UnsupportedPin");
            var (read, bytes) = await store.LoadAsync(pin);
            if (bytes is null) return CliOutput.Fail(command, "Nutation/" + read.Status);
            nutationAsset = new(pin, bytes);
        }
        if (request.RequiresEop)
        {
            if (assets.Eop is not { } pin) return CliOutput.Fail(command, "MissingEop");
            if (!Uri.TryCreate(pin.Source, UriKind.Absolute, out var uri)) return CliOutput.Fail(command, "Eop/InvalidPin");
            var (read, bytes) = await store.LoadAsync(new(pin.Id, pin.Version, uri, pin.Sha256));
            if (bytes is null) return CliOutput.Fail(command, "Eop/" + read.Status);
            eopAsset = new(pin, bytes);
        }
        var snapshot = new StoredFrameAssets(lskAsset, nutationAsset, eopAsset);
        var validation = snapshot.Restore(request, limit, out var lsk, out var nutation, out var eop);
        if (validation is not null) return CliOutput.Fail(command, validation);
        var result = replay is null ? FramePositionConverter.Transform(request, lsk, nutation, eop)
            : replay.Reproduce(lsk, nutation, eop);
        if (result.Error is { } failure) return CliOutput.Fail(command, failure, result.AssetDetail);
        var recorded = StoredFrameReplay.Capture(result, snapshot, limit);
        bool? verifiedOriginalOutput = replay is null ? null : replay.SchemaVersion == 2;
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, result.PositionKm, replay = recorded,
            verifiedOriginalOutput, matchesRecordedOutput = verifiedOriginalOutput });
    }
}
