using System.Text.Json;
using SpiceNet.Core;

/// <summary>One UTC observation, three pinned Earth/time data sets, and the complete position path.</summary>
internal static class FrameChainChecks
{
    public static void Run()
    {
        CheckSingleStageReplayHash();
        var lsk = LskChecks.Fixture();
        var coefficients = NutationChecks.Fixture();
        var eop = EarthOrientationChecks.Fixture();
        var utc = TimeValue.FromUtc(new(new DateOnly(2004, 4, 6), 7, 51, 28, 386_000_000));
        var j2000 = new Vector3d(5102.5096, 6123.01152, 6378.1363);
        var mod = Precession1976.Transform(j2000, utc, PrecessionDirection.J2000ToMod, lsk);
        var tod = Nutation1980.Transform(Require(mod.Position, "J2000 → MOD"), utc, NutationDirection.ModToTod, coefficients, lsk);
        var teme = Nutation1980.Transform(Require(tod.Position, "MOD → TOD"), utc, NutationDirection.TodToTeme, coefficients, lsk);
        var terrestrial = TemeTerrestrial.Transform(Require(teme.Position, "TOD → TEME"), utc,
            TemeTerrestrialDirection.TemeToEarthFixed, eop, lsk);
        var xyz = Require(terrestrial.Position, "TEME → Earth-fixed");
        var result = Wgs84Coordinates.ToGeodetic(new(xyz.X, xyz.Y, xyz.Z));
        var geodetic = result.Geodetic ?? throw new InvalidOperationException($"WGS84 failed: {result.Error}");

        // Independently generated with IAU SOFA release 2023-10-11. The time split, observed EOP
        // interpolation, rotation order and reproduction recipe are in docs/design/frame-chain.md.
        const double xRef = -1033.47973102366, yRef = 7901.2951932900287, zRef = 6380.356641095992;
        double dx = Math.Abs(xyz.X - xRef), dy = Math.Abs(xyz.Y - yRef), dz = Math.Abs(xyz.Z - zRef);
        double dlat = Math.Abs(geodetic.LatitudeRad - 0.67720528787240331);
        double dlon = Math.Abs(geodetic.LongitudeRad - 1.7008567503817087);
        double dh = Math.Abs(geodetic.HeightKm - 3838.4371070160528);
        Console.WriteLine($"Full frame chain / SOFA |dx,dy,dz|={dx:E3},{dy:E3},{dz:E3} km; " +
            $"|dlat,dlon|={dlat:E3},{dlon:E3} rad; |dh|={dh:E3} km");
        // SOFA's noniterative geodetic inverse at this height has an independent 38.67 µm closure
        // error. Translate that observed residual to latitude via the local meridional length
        // per radian (> 6300 + h km) and also test against an independent 80-digit bisection.
        const double sofaClosureKm = 3.8674372571117637e-8;
        double latitudeVsBisection = Math.Abs(geodetic.LatitudeRad - 0.6772052878686112332963760042023);
        Console.WriteLine($"Full chain |dlat| vs decimal bisection={latitudeVsBisection:E3} rad; " +
            $"geodetic reconstruction={result.ReconstructionResidualKm:E3} km");
        if (Math.Max(dx, Math.Max(dy, dz)) > 2e-9 || dlon > 3e-13 || dh > 2e-9 ||
            dlat > sofaClosureKm / (6300 + geodetic.HeightKm) + 3e-13 || latitudeVsBisection > 3e-13 ||
            result.ReconstructionResidualKm is not (< 2e-9))
            throw new InvalidOperationException("Full forward frame chain differs from the SOFA composition.");

        // Replay each stage with its original epoch and matching immutable assets.
        if (RoundTrip(mod.Replay!).Reproduce(lsk).Position != mod.Position ||
            RoundTrip(tod.Replay!).Reproduce(coefficients, lsk).Position != tod.Position ||
            RoundTrip(teme.Replay!).Reproduce(coefficients, lsk).Position != teme.Position ||
            RoundTrip(terrestrial.Replay!).Reproduce(eop, lsk).Position != xyz ||
            RoundTrip(result.Replay!).Reproduce().Geodetic != geodetic)
            throw new InvalidOperationException("Frame chain JSON replay or asset mismatch.");

        var back = Wgs84Coordinates.ToCartesian(geodetic).Cartesian!.Value;
        var toTeme = TemeTerrestrial.Transform(new(back.XKm, back.YKm, back.ZKm), utc,
            TemeTerrestrialDirection.EarthFixedToTeme, eop, lsk);
        var toTod = Nutation1980.Transform(Require(toTeme.Position, "Earth-fixed → TEME"), utc,
            NutationDirection.TemeToTod, coefficients, lsk);
        var toMod = Nutation1980.Transform(Require(toTod.Position, "TEME → TOD"), utc, NutationDirection.TodToMod, coefficients, lsk);
        var restored = Require(Precession1976.Transform(Require(toMod.Position, "TOD → MOD"), utc,
            PrecessionDirection.ModToJ2000, lsk).Position, "MOD → J2000");
        double distance = double.Hypot(double.Hypot(restored.X - j2000.X, restored.Y - j2000.Y), restored.Z - j2000.Z);
        Console.WriteLine($"Full frame chain reverse |dr|={distance:E3} km; JSON replay of all five stages verified");
        if (distance > 3e-11) throw new InvalidOperationException("Full reverse frame chain failed.");
    }

    private static void CheckSingleStageReplayHash()
    {
        var epoch = TimeValue.Uniform(TimeScale.Tt, 0);
        var request = new FramePositionRequest(PositionFrame.J2000, PositionFrame.Mod, epoch, new(1, 2, -3));
        var replay = RoundTrip(FramePositionConverter.Transform(request, null, null, null).Replay!);
        // At J2000 the precession angles are zero. The expected digest is SHA-256 of the three input doubles.
        if (replay.SchemaVersion != 2 ||
            replay.ExpectedOutputSha256 != "A91E661D2FCE7A5E139F8BEF0375386D898B57BE0F2FFFFF4DC5DB6D235B7C94" ||
            replay.Reproduce(null, null, null).PositionKm != request.PositionKm)
            throw new InvalidOperationException("J2000 to MOD final output SHA-256 mismatch.");

        var other = FramePositionConverter.Transform(request with { PositionKm = new(1, 2, -4) }, null, null, null).Replay!;
        foreach (var invalid in new[] { replay with { ExpectedOutputSha256 = null },
            replay with { ExpectedOutputSha256 = other.ExpectedOutputSha256 },
            replay with { SchemaVersion = 1, ExpectedOutputSha256 = null } })
        {
            var result = invalid.Reproduce(null, null, null);
            if (result.Error != "ReplayMismatch" || result.PositionKm is not null)
                throw new InvalidOperationException("Invalid single-stage frame replay produced a position.");
        }
    }

    private static Vector3d Require(Vector3d? v, string stage) =>
        v ?? throw new InvalidOperationException($"Frame chain failed at {stage}.");

    private static T RoundTrip<T>(T input) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(input)) ?? throw new InvalidOperationException("Missing replay.");
}
