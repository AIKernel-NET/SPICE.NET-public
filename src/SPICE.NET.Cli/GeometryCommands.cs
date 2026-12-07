using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using SpiceNet.Core;

internal static class GeometryCommands
{
    // These commands reject omitted struct components; existing commands keep their wire contracts.
    private static readonly JsonSerializerOptions GeometryJson = new(CliOutput.Json)
    {
        AllowOutOfOrderMetadataProperties = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            if (info.Type == typeof(Vector3d) || info.Type == typeof(Matrix3d) || info.Type == typeof(EulerAngles))
                foreach (var component in info.Properties) component.IsRequired = true;
        })
    };

    internal static async Task<int> RunAsync(string command, LeapSecondsKernel? kernel = null)
    {
        UtilityResult result;
        bool replay = command == "utility-replay";
        if (replay)
        {
            UtilityReplay record;
            try { record = await CliOutput.ReadReplayAsync<UtilityReplay>(GeometryJson); }
            catch (NotSupportedException exception)
            {
                // System.Text.Json cannot construct the abstract request when "operation" is absent.
                throw new JsonException("A utility replay request must specify its operation.", exception);
            }
            result = record.Reproduce(kernel);
        }
        else
        {
            UtilityRequest request = command switch
            {
                "euler-to-matrix" => await CliOutput.ReadAsync<EulerToMatrix>(GeometryJson),
                "matrix-to-euler" => await CliOutput.ReadAsync<MatrixToEuler>(GeometryJson),
                "rotation-axis" => await CliOutput.ReadAsync<RotationAxis>(GeometryJson),
                "two-vector-frame" => await CliOutput.ReadAsync<TwoVectorFrame>(GeometryJson),
                "state-to-conic" => await CliOutput.ReadAsync<StateToConic>(GeometryJson),
                "conic-to-state" => new ConicToState(await CliOutput.ReadAsync<ConicElements>()),
                "elliptic-to-conic" => await CliOutput.ReadAsync<EllipticToConic>(),
                "conic-to-elliptic" => new ConicToElliptic(await CliOutput.ReadAsync<ConicElements>()),
                "time-format" => await CliOutput.ReadAsync<FormatEt>(),
                _ => throw new ArgumentException("Unknown utility command.")
            };
            result = request.Evaluate(kernel);
        }
        return result.Error is { } error ? CliOutput.Fail(command, error) :
            CliOutput.Success(new
            {
                schemaVersion = 1,
                ok = true,
                command,
                algorithmVersion = result.Replay!.AlgorithmVersion,
                value = result.Value,
                result.Replay,
                verifiedOriginalOutput = replay ? true : (bool?)null,
                matchesRecordedOutput = replay ? true : (bool?)null
            });
    }
}
