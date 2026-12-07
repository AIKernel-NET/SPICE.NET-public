using System.Text.Json;
using SpiceNet.Core;

internal static class PointCoordinateCommands
{
    private sealed record Request(CoordinatePoint Point, CoordinateRepresentation Target);
    private static readonly JsonSerializerOptions PointJson = new(CliOutput.Json) { AllowOutOfOrderMetadataProperties = true };

    internal static async Task<int> RunAsync(string command)
    {
        bool replay = command == "coordinate-replay";
        PointCoordinateResult result;
        try
        {
            if (replay)
                result = (await CliOutput.ReadReplayAsync<PointCoordinateReplay>(PointJson)).Reproduce();
            else
            {
                var request = await CliOutput.ReadAsync<Request>(PointJson);
                result = PointCoordinates.Convert(request.Point, request.Target);
            }
        }
        // System.Text.Json reports a missing discriminator for an abstract coordinate type this way.
        catch (NotSupportedException error)
        {
            throw new JsonException("Expected a coordinate point with a system discriminator.", error);
        }
        if (result.Error is { } errorCode) return CliOutput.Fail(command, errorCode.ToString());
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, result.Point, result.Replay,
            verifiedOriginalOutput = replay ? true : (bool?)null, matchesRecordedOutput = replay ? true : (bool?)null });
    }
}
