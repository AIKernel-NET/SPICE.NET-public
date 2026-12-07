using System.Text.Json;
using System.Text.Json.Serialization;
using SpiceNet.Core;

internal static class SpkOracle
{
    private sealed record Reference(string KernelSha256, Sample[] Cases);
    private sealed record Sample(string EpochLabel, int Target, int Observer, double Et, double[] State,
        int Frame = 1, SpkCorrection Correction = SpkCorrection.NONE, bool ExactPosition = false);

    internal static void Compare(string path, string referencePath)
    {
        var kernel = SpkKernel.Open(File.ReadAllBytes(path));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter<SpkCorrection>() } };
        var reference = JsonSerializer.Deserialize<Reference>(File.ReadAllBytes(referencePath), options)
            ?? throw new InvalidDataException("Missing CSPICE reference.");
        if (reference.KernelSha256 != kernel.Sha256 || reference.Cases.Length == 0)
            throw new InvalidDataException("The CSPICE reference must identify the same SPK bytes and contain states.");
        Console.WriteLine($"SPK {kernel.Sha256}, {kernel.Segments.Count} segments, {reference.Cases.Length} CSPICE states");
        foreach (var group in reference.Cases.GroupBy(sample => (sample.Target, sample.Observer, sample.Frame, sample.Correction)))
        {
            double position = 0, velocity = 0, relative = 0;
            foreach (var test in group)
            {
                var result = kernel.Evaluate(test.Target, test.Observer, test.Frame, test.Et, test.Correction);
                var p = result.PositionKm;
                var v = result.VelocityKmPerSecond;
                double[] actual = [p.X, p.Y, p.Z, v.X, v.Y, v.Z];
                if (test.State.Length != 6 || !test.State.All(double.IsFinite))
                    throw new InvalidDataException($"Invalid CSPICE reference state at {test.EpochLabel}.");
                for (int i = 0; i < actual.Length; i++)
                {
                    double delta = Math.Abs(actual[i] - test.State[i]);
                    if (test.ExactPosition && i < 3 && actual[i] != test.State[i])
                        throw new InvalidOperationException($"CSPICE position differs at {test.EpochLabel}, axis {i}.");
                    if (i < 3) position = Math.Max(position, delta);
                    else velocity = Math.Max(velocity, delta);
                    double scale = Math.Max(Math.Abs(test.State[i]), Math.Abs(actual[i]));
                    relative = Math.Max(relative, scale == 0 ? 0 : delta / scale);
                }
            }
            Console.WriteLine($"{group.Key.Target} relative to {group.Key.Observer} frame {group.Key.Frame} {group.Key.Correction}: {group.Count()} ET; max component |dp| {position:E9} km, |dv| {velocity:E9} km/s, relative {relative:E9}");
            // A diagnostic for this comparison corpus only; a model's physical accuracy is a separate quantity.
            if (!(relative <= 1e-9)) throw new InvalidOperationException("CSPICE relative component difference exceeds 1e-9.");
        }
    }
}
