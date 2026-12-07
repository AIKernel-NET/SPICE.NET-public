using System.Security.Cryptography;
using System.Text.Json;
using SpiceNet.Core;

internal static class IauOracle
{
    private sealed record Case(int Body, double Et, double[] Forward, double[] Inverse);
    private sealed record Reference(string Sha256, Case[] Cases, double MaxRowDistance = 1e-9);

    internal static void Compare(string path, string referencePath)
    {
        byte[] bytes = File.ReadAllBytes(path);
        var reference = JsonSerializer.Deserialize<Reference>(File.ReadAllBytes(referencePath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        if (Convert.ToHexString(SHA256.HashData(bytes)) != reference.Sha256 || reference.Cases.Length == 0 ||
            !(reference.MaxRowDistance is > 0 and <= 1e-9))
            throw new InvalidDataException("Reference must pin the PCK and contain matrices.");
        var pool = TextKernelPool.Parse(bytes);
        double worst = 0;
        string location = "";
        foreach (var test in reference.Cases)
        {
            Check(TextPck.J2000ToIau(pool, test.Body, test.Et), test.Forward);
            Check(TextPck.IauToJ2000(pool, test.Body, test.Et), test.Inverse);
            void Check(Matrix3d matrix, double[] expected)
            {
                if (expected.Length != 9) throw new InvalidDataException("Expected a 3x3 matrix.");
                for (int row = 0; row < 3; row++)
                {
                    int start = row * 3;
                    double error = double.Hypot(double.Hypot(matrix.At(row, 0) - expected[start],
                        matrix.At(row, 1) - expected[start + 1]), matrix.At(row, 2) - expected[start + 2]);
                    if (!(error <= reference.MaxRowDistance)) throw new InvalidOperationException($"Body {test.Body}, ET {test.Et:R}, row {row}: {error:R}");
                    if (error > worst)
                    {
                        worst = error;
                        location = $"body {test.Body}, ET {test.Et:R}";
                    }
                }
            }
        }
        Console.WriteLine($"{reference.Cases.Select(c => c.Body).Distinct().Count()} bodies, {2 * reference.Cases.Length} matrices, maximum row distance {worst:E9} at {location}");
    }
}
