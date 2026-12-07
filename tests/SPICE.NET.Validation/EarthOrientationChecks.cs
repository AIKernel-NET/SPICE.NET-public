using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SpiceNet.Core;

internal static class EarthOrientationChecks
{
    private const string Digest = "A9DE4D1ABCF20E7A125A5681FB473415046639681C01DEEBFE2703257978B8EC";
    private static readonly Uri Source = new("https://maia.usno.navy.mil/ser7/finals2000A.all");
    private static readonly DateOnly April6 = new(2004, 4, 6);
    private static readonly DateOnly Dec31 = new(2016, 12, 31);

    internal static EarthOrientationSeries Fixture() => Load(FixtureBytes(), Digest, April6, April6.AddDays(1));

    private static byte[] FixtureBytes()
    {
        using var resource = typeof(EarthOrientationChecks).Assembly.GetManifestResourceStream("fixtures.finals2000A-selected.all")!;
        using var memory = new MemoryStream();
        resource.CopyTo(memory);
        return memory.ToArray();
    }

    internal static void Run()
    {
        byte[] bytes = FixtureBytes();
        var actual = Load(bytes, Digest, April6, April6.AddDays(1));
        var lsk = LskChecks.Fixture();
        var epoch = new UtcLabel(April6, 7, 51, 28, 386_000_000);
        var teme = new Vector3d(5094.18016210, 6127.64465950, 6380.34453270);
        var reference = new Vector3d(-1033.47938300, 7901.29527540, 6380.35659580);
        var terrestrial = TemeTerrestrial.Transform(teme, TimeValue.FromUtc(epoch),
            TemeTerrestrialDirection.TemeToEarthFixed, actual, lsk);
        Check(terrestrial.EarthOrientation is { } point &&
            Math.Abs(point.XpArcseconds - -0.14053799452625) < 1e-14 &&
            Math.Abs(point.YpArcseconds - 0.3344723979625) < 1e-14 &&
            Math.Abs(point.Ut1MinusUtcSeconds - -0.44042693732543753) < 1e-14, "observed EOP sample");
        PrintDifferences("Vallado Rev2 (using observed IERS values)", terrestrial.Position!.Value, reference, 0.0004);
        var restored = TemeTerrestrial.Transform(terrestrial.Position.Value, TimeValue.FromUtc(epoch),
            TemeTerrestrialDirection.EarthFixedToTeme, actual, lsk);
        PrintDifferences("TEME roundtrip", restored.Position!.Value, teme, 5e-12);

        // Independent published example inputs are constant at this instant. Hold them fixed at
        // both bracketing midnights only for this comparison, distinct from the observed series.
        string[] rows = Encoding.ASCII.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string fixedData = string.Join('\n', rows.Take(2).Select(r => WithEop(r, "-0.140682", " 0.333309", "-0.4399610"))) + "\n";
        var fixedEop = Synthetic(fixedData, April6, April6.AddDays(1));
        var published = TemeTerrestrial.Transform(teme, TimeValue.FromUtc(epoch), TemeTerrestrialDirection.TemeToEarthFixed, fixedEop, lsk);
        PrintDifferences("Vallado Rev2 (using published EOP)", published.Position!.Value, reference, 0.00002);

        string zeroRow = " 6 1 1 53736.00" + WithEop(rows[0], " 0.000000", " 0.000000", " 0.0000000")[15..] + "\n";
        DateOnly epochDay = new(2006, 1, 1);
        var zeros = Synthetic(zeroRow, epochDay, epochDay);
        var zeroResult = TemeTerrestrial.Transform(new(1, 0, 0), TimeValue.FromUtc(new(epochDay, 0, 0, 0)),
            TemeTerrestrialDirection.TemeToEarthFixed, zeros, lsk);
        double gmstDifference = Math.Abs(zeroResult.GmstRadians!.Value - 1.754174981860675096);
        Check(gmstDifference <= 1e-12, "ERFA GMST82 MJD 53736.0 UT1");
        Console.WriteLine($"Earth rotation ERFA GMST82 |delta|={gmstDifference:E6} rad");

        var leapSeries = Load(bytes, Digest, Dec31, Dec31.AddDays(2));
        CheckSet(lsk, leapSeries);
        var a = At(leapSeries, lsk, new(Dec31, 23, 59, 59));
        var b = At(leapSeries, lsk, new(Dec31, 23, 59, 60));
        var c = At(leapSeries, lsk, new(Dec31.AddDays(1), 0, 0, 0));
        Check(Math.Abs(b.EarthOrientation!.Value.Ut1MinusUtcSeconds - (-0.4087179 + 0.0009578 / 86401)) < 1e-12,
            "UT1-TAI interpolation through leap");
        double step1 = b.GmstRadians!.Value - a.GmstRadians!.Value, step2 = c.GmstRadians!.Value - b.GmstRadians.Value;
        Check(Math.Abs(step1 - 7.292115e-5) < 2e-11 && Math.Abs(step2 - step1) < 1e-12,
            "continuous sidereal angle across leap");
        Check(At(leapSeries, lsk, new(Dec31.AddDays(2), 0, 0, 0)).IsSuccess &&
            At(leapSeries, lsk, new(Dec31.AddDays(2), 0, 0, 0, 1)).Error == TemeTerrestrialError.OutsideEopCoverage, "exact last midnight");
        Check(At(leapSeries, lsk, new(Dec31.AddDays(-1), 23, 59, 59)).Error == TemeTerrestrialError.OutsideEopCoverage, "before coverage");
        var replay = JsonSerializer.Deserialize<TemeTerrestrialReplay>(JsonSerializer.Serialize(b.Replay))!;
        Check(replay.Reproduce(leapSeries, lsk).Position == b.Position &&
            replay.Reproduce(actual, lsk).Error == TemeTerrestrialError.ReplayMismatch &&
            replay.Reproduce(null, lsk).Position is null &&
            (replay with { NumericRuntime = "other" }).Reproduce(leapSeries, lsk).Position is null, "replay pins");
        Check(replay.SchemaVersion == 2 && replay.ExpectedOutputSha256 is { Length: 64 }, "final position SHA-256");
        foreach (string? changed in new[] { null, new string('0', 64) })
        {
            var rejected = (replay with { ExpectedOutputSha256 = changed }).Reproduce(leapSeries, lsk);
            Check(rejected.Error == TemeTerrestrialError.ReplayMismatch && rejected.Position is null && rejected.Replay is null,
                "reject missing or changed output hash");
        }

        Check(EarthOrientationSeries.Load("test", "1", Source, Digest, April6, Dec31, bytes, out _) ==
            EarthOrientationLoadError.MissingObservations, "gap");
        Check(EarthOrientationSeries.Load("test", "1", Source, new string('0', 64), April6, April6, bytes, out _) ==
            EarthOrientationLoadError.HashMismatch, "raw pin");
        Check(EarthOrientationSeries.Load("test", "1", Source, Digest, April6, April6, bytes, out _, bytes.Length - 1) ==
            EarthOrientationLoadError.ResourceLimit, "byte ceiling");
        var predicted = rows[0].ToCharArray();
        predicted[57] = 'P';
        var prediction = Encoding.ASCII.GetBytes(predicted);
        Check(EarthOrientationSeries.Load("predicted", "1", Source, Convert.ToHexString(SHA256.HashData(prediction)),
            April6, April6, prediction, out _) == EarthOrientationLoadError.MissingObservations, "observed-only");
        Console.WriteLine("PASS  Earth orientation: UTC leap, observed-only EOP, inclusive endpoints, resource limits and JSON replay");
    }

    private static void CheckSet(LeapSecondsKernel valid, EarthOrientationSeries eop)
    {
        var shortened = LeapSecondsKernel.Load(valid.Id, valid.Version, valid.Source, valid.Sha256, valid.ValidFromUtc,
            Dec31, LskChecks.Bytes(), out var lastCovered);
        Check(shortened == LskStatus.Success && lastCovered!.TryGetDeltaAtEndOfDay(Dec31, out int leap) && leap == 1 &&
            !lastCovered.TryGetDeltaAtEndOfDay(Dec31.AddDays(1), out _), "covered leap lookup ends at the declared date");
        Check(At(eop, lastCovered!, new(Dec31, 12, 0, 0)).IsSuccess &&
            At(eop, lastCovered!, new(Dec31.AddDays(1), 12, 0, 0)).TimeError == TimeConversionError.OutsideCoverage,
            "last covered LSK day participates in the EOP join; next day fails closed");
        string original = Encoding.ASCII.GetString(LskChecks.Bytes());
        byte[] old = Encoding.ASCII.GetBytes(original.Replace("37,   @2017-JAN-1", "", StringComparison.Ordinal));
        Check(LeapSecondsKernel.Load("old-lsk", "missing-2017", new Uri("urn:spice:test:old"),
            Convert.ToHexString(SHA256.HashData(old)), valid.ValidFromUtc, valid.ValidThroughUtc,
            old, out var stale) == LskStatus.Success, "old but correctly hashed LSK");
        var epoch = TimeValue.FromUtc(new(Dec31, 12, 0, 0));
        var vector = new Vector3d(6378.137, 0, 0);
        var request = new FramePositionRequest(PositionFrame.Teme, PositionFrame.Wgs84Ecef, epoch, vector);
        var baseline = FramePositionConverter.Transform(request, valid, null, eop);
        var accepted = TemeTerrestrial.Transform(vector, epoch, TemeTerrestrialDirection.TemeToEarthFixed, eop, valid);
        Check(accepted.EarthOrientation is { } observed &&
            Math.Abs(observed.Ut1MinusUtcSeconds - (-0.40823899445724005)) < 1e-14 &&
            accepted.Position is { } fixedPosition && fixedPosition == baseline.PositionKm, "valid review asset pair at noon");
        Check(baseline.Replay?.AssetSet is { } pins && pins.Lsk?.Sha256 == valid.Sha256 &&
            pins.Lsk.Version == valid.Version && pins.Eop == eop.Pin, "joint provenance");
        var direct = TemeTerrestrial.Transform(vector, epoch, TemeTerrestrialDirection.TemeToEarthFixed, eop, stale);
        Check(direct.Error == TemeTerrestrialError.InconsistentAssetSet && direct.Position == null &&
            direct.Replay == null, "review reproduction in terrestrial API");
        var failure = FramePositionConverter.Transform(request, stale, null, eop);
        Check(failure.Error == "Terrestrial/InconsistentAssetSet" && failure.Replay == null && failure.PositionKm == null &&
            failure.AssetDetail?.Contains("old-lsk/missing-2017") == true && failure.AssetDetail.Contains("2016-12-31") &&
            failure.AssetDetail.Contains(eop.Pin.Id), "review reproduction in composed API");
        Console.WriteLine($"Asset-set review valid pair: DUT1={accepted.EarthOrientation!.Value.Ut1MinusUtcSeconds:R} s, matching direct and composed positions");
        Console.WriteLine($"Asset-set review 2016-12-31 noon: {failure.Error}; {failure.AssetDetail}; no position");
        var after = request with { Epoch = TimeValue.FromUtc(new(eop.Pin.LastMidnightUtc, 0, 0, 0, 0, 1)) };
        var outside = FramePositionConverter.Transform(after, valid, null, eop);
        Check(outside.Error == "Terrestrial/OutsideEopCoverage" && outside.AssetDetail?.Contains(eop.Pin.Id) == true &&
            outside.PositionKm == null, "1 ps beyond last EOP midnight");
        var coeffOutside = new FramePositionRequest(PositionFrame.J2000, PositionFrame.Mod,
            TimeValue.Uniform(TimeScale.Tt, Precession1976.MaxAbsTtNanoseconds, 1), vector);
        var coeff = FramePositionConverter.Transform(coeffOutside, null, null, null);
        Check(coeff.Error == "Precession/OutsideModelRange" && coeff.AssetDetail?.Contains("IAU-1976") == true &&
            coeff.PositionKm == null, "1 ps beyond fixed coefficient validity");
    }

    private static string WithEop(string row, string x, string y, string dut1)
    {
        var fields = row.ToCharArray();
        x.CopyTo(0, fields, 18, 9);
        y.CopyTo(0, fields, 37, 9);
        dut1.CopyTo(0, fields, 58, 10);
        return new(fields);
    }

    private static EarthOrientationSeries Synthetic(string text, DateOnly first, DateOnly last)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        var status = EarthOrientationSeries.Load("fixed-test-eop", "1", new Uri("urn:spice:test-eop"),
            Convert.ToHexString(SHA256.HashData(bytes)), first, last, bytes, out var series);
        return series ?? throw new InvalidOperationException($"Synthetic EOP load: {status}");
    }

    private static EarthOrientationSeries Load(byte[] bytes, string pin, DateOnly first, DateOnly last)
    {
        var status = EarthOrientationSeries.Load("IERS-A", "selected-20261203", Source, pin, first, last, bytes, out var series);
        return series ?? throw new InvalidOperationException($"EOP load: {status}");
    }

    private static TemeTerrestrialResult At(EarthOrientationSeries series, LeapSecondsKernel lsk, UtcLabel label) =>
        TemeTerrestrial.Transform(new(1, 0, 0), TimeValue.FromUtc(label), TemeTerrestrialDirection.TemeToEarthFixed, series, lsk);

    private static void PrintDifferences(string name, Vector3d actual, Vector3d expected, double tolerance)
    {
        var d = new Vector3d(Math.Abs(actual.X - expected.X), Math.Abs(actual.Y - expected.Y), Math.Abs(actual.Z - expected.Z));
        Check(d.X <= tolerance && d.Y <= tolerance && d.Z <= tolerance, $"{name} differences {d}");
        Console.WriteLine($"{name} |dx,dy,dz|={d.X:E6}, {d.Y:E6}, {d.Z:E6} km");
    }

    private static void Check(bool outcome, string name)
    {
        if (!outcome) throw new InvalidOperationException($"Earth orientation check failed: {name}");
    }
}
