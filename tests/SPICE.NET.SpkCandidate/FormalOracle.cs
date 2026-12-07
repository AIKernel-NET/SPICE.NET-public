using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using SpiceNet.Core;

internal static class FormalOracle
{
    private const int BytesPerState = 6 * sizeof(double);
    private static readonly string[] ComponentNames = ["x", "y", "z", "vx", "vy", "vz"];

    internal static ImmutableArray<SpkState> ReadStates(string oraclePath, string expectedSha256, int epochs,
        out string oracleSha256)
    {
        int rows = checked(2 * epochs);
        using var file = File.OpenRead(oraclePath);
        if (file.Length != rows * BytesPerState)
            throw new InvalidDataException($"Expected {rows} little-endian state vectors; got {file.Length} bytes.");
        var bytes = new byte[rows * BytesPerState];
        file.ReadExactly(bytes);
        oracleSha256 = Convert.ToHexString(SHA256.HashData(bytes));
        if (!string.Equals(oracleSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"CSPICE oracle SHA-256 differs from the supplied pin: {oracleSha256}.");

        var reference = ImmutableArray.CreateBuilder<SpkState>(rows);
        for (int row = 0; row < rows; row++)
        {
            int start = row * BytesPerState;
            double Read(int component)
            {
                double value = BinaryPrimitives.ReadDoubleLittleEndian(bytes.AsSpan(start + component * sizeof(double)));
                if (!double.IsFinite(value))
                    throw new InvalidDataException($"Nonfinite CSPICE component at row {row}, {ComponentNames[component]}.");
                return value;
            }
            reference.Add(new(new(Read(0), Read(1), Read(2)), new(Read(3), Read(4), Read(5))));
        }
        return reference.MoveToImmutable();
    }

    internal static int Compare(string oraclePath, string expectedSha256, string outputPath, string kernelSha256,
        Dictionary<string, string> sources, ImmutableArray<SpkState> meridian, ImmutableArray<SpkState> candidate, int epochs)
    {
        var states = ReadStates(oraclePath, expectedSha256, epochs, out string oracleSha256);
        int rows = states.Length;
        var baseline = Measure(states, meridian);
        var alternative = Measure(states, candidate);
        bool passed = baseline.Precision.MeetsMinimumNine && alternative.Precision.MeetsMinimumNine;
        var result = new
        {
            schema = "spicenet.spk-candidate-b.formal-oracle.v1", passed, minimumRequiredDigits = 9,
            kernelSha256, oracleSha256, runnerSha256 = Convert.ToHexString(SHA256.HashData(
                File.ReadAllBytes(typeof(FormalOracle).Assembly.Location))), sources, epochs, rows,
            firstEt = 0, lastEt = (epochs - 1) * 3600, epochStepEtSeconds = 3600,
            orderedPairs = new[] { "301 relative to 399", "399 relative to 301" }, frame = "J2000", correction = "NONE",
            encoding = "Row-major little-endian binary64: x,y,z in km then vx,vy,vz in km/s",
            meridian = baseline, candidateB = alternative
        };
        using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(output, result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        Console.WriteLine($"CSPICE minimum digits: Meridian {baseline.Precision.MinimumDigits}, " +
            $"candidate B {alternative.Precision.MinimumDigits}; minimum-9 gate {(passed ? "passed" : "failed")}.");
        return passed ? 0 : 1;
    }

    internal sealed record Observation(int Row, int Target, int Observer, int Et, string Component,
        double Oracle, double Computed, double AbsoluteError);
    internal sealed record Comparison(string StateSha256, StatePrecision Precision, Observation WorstDigits,
        Observation MaximumPositionComponentErrorKm, Observation MaximumVelocityComponentErrorKmPerSecond);

    internal static Comparison Measure(ImmutableArray<SpkState> reference, ImmutableArray<SpkState> evaluated)
    {
        StatePrecision precision = OrbitalAgreement.ComparePrecision(reference, evaluated);
        var bytes = new byte[evaluated.Length * BytesPerState];
        Observation? worst = null, position = null, velocity = null;
        for (int row = 0; row < evaluated.Length; row++)
        {
            var expected = Components(reference[row]);
            var actual = Components(evaluated[row]);
            for (int k = 0; k < ComponentNames.Length; k++)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(row * BytesPerState + k * sizeof(double)), actual[k]);
                double error = Math.Abs(actual[k] - expected[k]);
                Observation Here() => new(row, row % 2 == 0 ? 301 : 399, row % 2 == 0 ? 399 : 301,
                    (row / 2) * 3600, ComponentNames[k], expected[k], actual[k], error);
                if (worst is null && OrbitalAgreement.Digits(expected[k], actual[k]) == precision.MinimumDigits)
                    worst = Here();
                if (k < 3)
                {
                    if (position is null || error > position.AbsoluteError) position = Here();
                }
                else if (velocity is null || error > velocity.AbsoluteError) velocity = Here();
            }
        }
        return new(Convert.ToHexString(SHA256.HashData(bytes)), precision, worst!, position!, velocity!);
    }

    internal static double[] Components(SpkState state) => [state.PositionKm.X, state.PositionKm.Y, state.PositionKm.Z,
        state.VelocityKmPerSecond.X, state.VelocityKmPerSecond.Y, state.VelocityKmPerSecond.Z];
}
