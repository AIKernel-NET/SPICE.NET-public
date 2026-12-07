using System.Globalization;
using System.Text;
using System.Text.Json;
using SpiceNet.Core;
using SpiceNet.Data;

internal static class Program
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        string command = args.Length > 0 ? args[0] : "";
        try
        {
            switch (command)
            {
                case "help" when args.Length == 1:
                    return CliOutput.Success(new { schemaVersion = 1, ok = true, command, syntax = new[]
                    {
                        "asset-fetch|asset-load STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES",
                        "asset-register STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES FILE ACQUIRED_UTC",
                        "db-register|db-fetch STORE MAX_ASSET_BYTES < manifest.json",
                        "db-load STORE MAX_ASSET_BYTES < selection.json",
                        "db-replay < replay.json",
                        "db-text-kernel STORE MAX_ASSET_BYTES < request.json",
                        "text-kernel-replay < replay.json",
                        "db-time|db-frame|db-sgp4|db-orbit|db-spk|db-spk-batch|db-history STORE MAX_ASSET_BYTES < calculation.json",
                        "db-calculation-replay < replay.json",
                        "sgp4-batch STORE MAX_ASSET_BYTES < input.json",
                        "sgp4-replay < replay.json",
                        "window-evaluate < request.json",
                        "window-replay < replay.json",
                        "euler-to-matrix|matrix-to-euler|rotation-axis|two-vector-frame < rotation.json",
                        "conic-to-state|state-to-conic|elliptic-to-conic|conic-to-elliptic < orbit.json",
                        "time-format STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES VALID_FROM_UTC VALID_THROUGH_UTC < format.json",
                        "utility-replay [STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES VALID_FROM_UTC VALID_THROUGH_UTC] < replay.json",
                        "orbit-batch STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES < input.json",
                        "orbit-replay < replay.json",
                        "time-convert STORE ID VERSION HTTPS_URL SHA256 MAX_BYTES VALID_FROM_UTC VALID_THROUGH_UTC < input.json",
                        "time-replay < replay.json",
                        "wgs84-to-ecef LAT_RAD LON_RAD HEIGHT_KM",
                        "wgs84-to-geodetic X_KM Y_KM Z_KM [MAX_ITERATIONS]",
                        "wgs84-replay < replay.json",
                        "coordinate-convert < point-and-target.json",
                        "coordinate-replay < replay.json",
                        "precession J2000ToMod|ModToJ2000 TT_NS X_KM Y_KM Z_KM",
                        "precession-replay < replay.json",
                        "frame-convert STORE MAX_ASSET_BYTES < frame.json",
                        "frame-replay < replay.json",
                        "help"
                    } });
                case "asset-fetch" or "asset-load" or "asset-register":
                    return await KernelCommands.RunAsync(args);
                case "db-register" or "db-fetch" or "db-load" or "db-replay":
                    return await DbCommands.RunAsync(args);
                case "db-text-kernel" or "text-kernel-replay":
                    return await TextKernelCommands.RunAsync(args);
                case "db-time" or "db-frame" or "db-sgp4" or "db-orbit" or "db-spk" or "db-spk-batch" or "db-history" or "db-calculation-replay":
                    return await DbCalculationCommands.RunAsync(args);
                case "sgp4-batch" or "sgp4-replay":
                    return await Sgp4Commands.RunAsync(args);
                case "window-evaluate" or "window-replay" when args.Length == 1:
                    bool replayWindow = command == "window-replay";
                    var window = replayWindow ? (await CliOutput.ReadReplayAsync<WindowReplay>()).Reproduce()
                        : TimeWindows.Evaluate(await CliOutput.ReadAsync<WindowRequest>());
                    return window.Error is { } windowError ? CliOutput.Fail(command, windowError.ToString()) :
                        CliOutput.Success(new { schemaVersion = 1, ok = true, command, window.Intervals, window.Included,
                            window.Replay, matchesRecordedOutput = replayWindow ? true : (bool?)null });
                case "frame-convert" or "frame-replay":
                    return await FrameCommands.RunAsync(args);
                case "coordinate-convert" or "coordinate-replay" when args.Length == 1:
                    return await PointCoordinateCommands.RunAsync(command);
                case "orbit-batch" or "orbit-replay":
                    return await OrbitCommands.RunAsync(args);
                case "euler-to-matrix" or "matrix-to-euler" or "rotation-axis" or "two-vector-frame" or
                    "conic-to-state" or "state-to-conic" or "elliptic-to-conic" or "conic-to-elliptic" or "utility-replay" when args.Length == 1:
                    return await GeometryCommands.RunAsync(command);
                case "time-convert" or "time-replay" or "time-format" or "utility-replay":
                    return await TimeCommandAsync(args);
                case "wgs84-to-ecef" when args.Length == 4:
                    return Frame(command, Wgs84Coordinates.ToCartesian(new(Number(args[1]), Number(args[2]), Number(args[3]))));
                case "wgs84-to-geodetic" when args.Length is 4 or 5:
                    var point = new Wgs84Cartesian(Number(args[1]), Number(args[2]), Number(args[3]));
                    return Frame(command, Wgs84Coordinates.ToGeodetic(point,
                        args.Length == 5 ? int.Parse(args[4], NumberStyles.None, Invariant) : 16));
                case "wgs84-replay" when args.Length == 1:
                    var wgs84Replay = await CliOutput.ReadReplayAsync<Wgs84Replay>();
                    return Frame(command, wgs84Replay.Reproduce(), wgs84Replay.SchemaVersion >= 2);
                case "precession" when args.Length == 6 && args[1] is "J2000ToMod" or "ModToJ2000":
                    var epoch = TimeValue.Uniform(TimeScale.Tt, long.Parse(args[2], NumberStyles.AllowLeadingSign, Invariant));
                    var direction = Enum.Parse<PrecessionDirection>(args[1]);
                    return Precession(command, Precession1976.Transform(new(Number(args[3]), Number(args[4]), Number(args[5])),
                        epoch, direction));
                case "precession-replay" when args.Length == 1:
                    var precessionReplay = await CliOutput.ReadReplayAsync<PrecessionReplay>();
                    return Precession(command, precessionReplay.Reproduce(), precessionReplay.SchemaVersion >= 2);
                default:
                    return CliOutput.Fail(command, "InvalidArguments");
            }
        }
        catch (ReplayLimitException ex) { return CliOutput.Fail(command, ex.Message); }
        catch (JsonException ex) when (command is "db-spk" or "db-spk-batch" &&
            string.Equals(ex.Path, "$.correction", StringComparison.OrdinalIgnoreCase) && ex.InnerException == null)
        { return CliOutput.Fail(command, "InvalidQuery", "Unknown SPK correction."); }
        catch (JsonException) { return CliOutput.Fail(command, "InvalidJson"); }
        catch (SpkException ex) { return CliOutput.Fail(command, ex.Code, ex.Message); }
        catch (FormatException) { return CliOutput.Fail(command, "InvalidArguments"); }
        catch (OverflowException) { return CliOutput.Fail(command, "InvalidArguments"); }
        catch (ArgumentException) { return CliOutput.Fail(command, "InvalidArguments"); }
        catch (IOException) { return CliOutput.Fail(command, "IoError"); }
        catch (UnauthorizedAccessException) { return CliOutput.Fail(command, "IoError"); }
    }

    private static double Number(string text) => double.Parse(text, NumberStyles.Float, Invariant);

    private static int Frame(string command, Wgs84Result result, bool? verifiedOriginalOutput = null) =>
        result.Error is { } error ? CliOutput.Fail(command, error.ToString()) :
            CliOutput.Success(new { schemaVersion = 1, ok = true, command,
                result = new { result.Geodetic, result.Cartesian, result.Iterations, result.ReconstructionResidualKm },
                result.Replay, verifiedOriginalOutput, matchesRecordedOutput = verifiedOriginalOutput });

    private static int Precession(string command, PrecessionResult result, bool? verifiedOriginalOutput = null) =>
        result.Error is { } error ? CliOutput.Fail(command, error.ToString()) :
            CliOutput.Success(new { schemaVersion = 1, ok = true, command, positionKm = result.Position,
                result.Replay, verifiedOriginalOutput, matchesRecordedOutput = verifiedOriginalOutput });

    private sealed record TimeRequest(TimeValue Input, TimeScale Target, int MaxIterations);

    private static async Task<int> TimeCommandAsync(string[] args)
    {
        string command = args[0];
        if (command == "time-replay" && args.Length == 1)
        {
            var stored = await CliOutput.ReadReplayAsync<StoredTimeReplay>();
            var failure = stored.Reproduce(out var value, out var detail, ReplayInput.Host().AssetBytes);
            return failure is not null ? CliOutput.Fail(command, failure, detail) :
                CliOutput.Success(new { schemaVersion = 1, ok = true, command, value, replay = stored,
                    matchesRecordedOutput = true, verifiedOriginalOutput = true });
        }
        if (args.Length != 9 || !KernelCommands.TryOpenStore(args, out var store, out var pin) ||
            !DateOnly.TryParseExact(args[7], "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var start) ||
            !DateOnly.TryParseExact(args[8], "yyyy-MM-dd", Invariant, DateTimeStyles.None, out var end))
            return CliOutput.Fail(command, "InvalidArguments");
        var (read, bytes) = await store.LoadAsync(pin);
        if (bytes is null) return CliOutput.Fail(command, read.Status.ToString());
        var status = LeapSecondsKernel.Load(pin.Id, pin.Version, pin.Source, pin.Sha256, start, end,
            bytes, out var lsk, int.Parse(args[6], Invariant));
        if (status != LskStatus.Success) return CliOutput.Fail(command, status.ToString());
        if (command is "time-format" or "utility-replay") return await GeometryCommands.RunAsync(command,lsk);

        TimeConversionResult result;
        bool? verifiedOriginalOutput = null;
        if (command == "time-convert")
        {
            var request = await CliOutput.ReadAsync<TimeRequest>();
            result = TimeConverter.Convert(request.Input, request.Target, lsk, request.MaxIterations);
        }
        else
        {
            var replay = await CliOutput.ReadReplayAsync<TimeConversionReplay>();
            result = replay.Reproduce(lsk);
            verifiedOriginalOutput = replay.SchemaVersion == 2;
        }
        if (result.Error is { } error) return CliOutput.Fail(command, error.ToString(), result.CoverageDetail);
        var record = StoredTimeReplay.Capture(result, bytes, int.Parse(args[6], Invariant));
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, value = result.Value,
            replay = record, registration = read.Registration, verifiedOriginalOutput,
            matchesRecordedOutput = verifiedOriginalOutput });
    }
}
