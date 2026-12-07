using System.Globalization;
using SpiceNet.Core;

internal static class Sgp4ReferenceChecks
{
    public static void Run()
    {
        var pairs = Lines("SGP4-VER.TLE").Where(line => line.StartsWith("1 ") || line.StartsWith("2 ")).Chunk(2).ToArray();
        // The last group repeats catalog 20413 at a much longer propagation interval.
        var groups = new List<List<string>>();
        foreach (string line in Lines("tcppver.out"))
        {
            if (line.TrimEnd().EndsWith(" xx", StringComparison.Ordinal)) groups.Add([]);
            groups[^1].Add(line);
        }
        Require(pairs.Length == 33 && groups.Count == pairs.Length, "SGP4 fixture group count");
        int compared = 0, rejected = 0, vectors = 0, near = 0;
        double maxPosition = 0, maxVelocity = 0;
        for (int i = 0; i < pairs.Length; i++)
        {
            // Only the first 69 columns belong to each TLE; the numeric schedule is test-file metadata.
            var (first, second) = (pairs[i][0][..69], pairs[i][1][..69]);
            int catalog = int.Parse(first.AsSpan(2, 5), CultureInfo.InvariantCulture);
            Require(groups[i][0].Trim() == $"{catalog} xx", "SGP4 fixture input/output alignment");
            var parsed = TleParser.Parse(first + "\n" + second);
            if (catalog is 33333 or 33334 or 33335)
            {
                Require(parsed.Elements is null && parsed.Error == "TleLine1ChecksumMismatch", $"Invalid original checksum {catalog}");
                Console.WriteLine($"SGP4 reference {catalog}: rejected original checksum, excluded {groups[i].Count-1} reference states");
                rejected++;
                continue;
            }
            var elements = parsed.Elements ?? throw new InvalidOperationException($"SGP4 fixture {catalog}: {parsed.Error}");
            double groupPosition = 0, groupVelocity = 0, minTime = double.PositiveInfinity, maxTime = double.NegativeInfinity;
            string branch = "";
            foreach (string row in groups[i].Skip(1))
            {
                double[] fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(7)
                    .Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
                var result = Sgp4Propagator.Propagate(elements, Sgp4GravityModel.Wgs72, fields[0]);
                var state = result.State ?? throw new InvalidOperationException($"SGP4 {catalog}, {fields[0]} min: {result.Error}");
                branch = result.Provenance!.Branch;
                groupPosition = Math.Max(groupPosition, Distance(state.PositionKm, new(fields[1], fields[2], fields[3])));
                groupVelocity = Math.Max(groupVelocity, Distance(state.VelocityKmPerSecond, new(fields[4], fields[5], fields[6])));
                minTime = Math.Min(minTime, fields[0]);
                maxTime = Math.Max(maxTime, fields[0]);
                vectors++;
            }
            compared++;
            if (branch == "NearEarth") near++;
            maxPosition = Math.Max(maxPosition, groupPosition);
            maxVelocity = Math.Max(maxVelocity, groupVelocity);
            Console.WriteLine($"SGP4 reference {catalog} {branch}: n={groups[i].Count-1} time=[{minTime:R},{maxTime:R}] min max |dr|={groupPosition:G9} km |dv|={groupVelocity:G9} km/s");
        }
        Console.WriteLine($"SGP4 WGS72: {compared} compared groups ({near} near, {compared-near} deep), {vectors} TEME states, {rejected} groups rejected; max |dr|={maxPosition:G12} km |dv|={maxVelocity:G12} km/s");
        Require(compared == 30 && vectors == 588 && rejected == 3, "Coverage of original Vallado fixtures");
        Require(maxPosition < 1e-6 && maxVelocity < 1e-8, "Vallado reference residuals exceed regression thresholds");

        var vanguard = TleParser.Parse(pairs[0][0][..69] + "\n" + pairs[0][1][..69]).Elements!;
        var wgs84 = Sgp4Propagator.Propagate(vanguard, Sgp4GravityModel.Wgs84, 309.67110720001529);
        // python-sgp4 tests.py assert_wgs84 reports this independent Vallado C++ position.
        double wgs84Difference = Distance(wgs84.State!.PositionKm, new(-3754.2437675772426, 7876.3549956188945, 4719.227897029576));
        Require(wgs84Difference < 1e-8 && wgs84.Provenance!.GravityModel == Sgp4GravityModel.Wgs84, "WGS84 reference");
        Require(wgs84.Provenance!.Mode == "AFSPC-dpper/Vallado-gstime" &&
            wgs84.Provenance.AlgorithmVersion == Sgp4Propagator.AlgorithmVersion, "SGP4 operation mode provenance");
        Console.WriteLine($"SGP4 WGS84 Vanguard position reference: |dr|={wgs84Difference:G12} km");
        Require(Sgp4Propagator.Propagate(vanguard, Sgp4GravityModel.Wgs72, double.MaxValue).Error == "Sgp4ComputationBudgetExceeded",
            "SGP4 unbounded step count");
        Require(Sgp4Propagator.Propagate(vanguard, default, 0).State is null, "SGP4 missing constants");
        var nearBoundary = vanguard with { Eccentricity = 0.01, MeanMotionRevolutionsPerDay = 6.42 };
        Require(Sgp4Propagator.Propagate(nearBoundary, Sgp4GravityModel.Wgs72, 0).Provenance?.Branch == "NearEarth" &&
            Sgp4Propagator.Propagate(nearBoundary with { MeanMotionRevolutionsPerDay = 6.38 }, Sgp4GravityModel.Wgs72, 0).Provenance?.Branch == "DeepSpace",
            "SGP4 recovered-period boundary");
        var numericalStress = new TleElements(null, "00005", 2000, 1,
            new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), 0, 0, 0,
            0, 0, 0.9999999, 0, 0.0001, 10);
        var limited = Sgp4Propagator.Propagate(numericalStress, Sgp4GravityModel.Wgs72, 0);
        Require(limited.Error == "Sgp4KeplerIterationLimit" && limited.State is null && limited.Provenance is null,
            "SGP4 unresolved finite correction after ten Kepler updates");
        Console.WriteLine("PASS  Vallado GST provenance; synthetic unresolved finite Kepler correction rejected with no state");
    }

    private static string[] Lines(string file)
    {
        using var reader = new StreamReader(typeof(Sgp4ReferenceChecks).Assembly.GetManifestResourceStream("fixtures." + file)!);
        return reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    private static double Distance(Vector3d a, Vector3d b)
    {
        double x = a.X - b.X, y = a.Y - b.Y, z = a.Z - b.Z;
        return Math.Sqrt(x * x + y * y + z * z);
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
