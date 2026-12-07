using SpiceNet.Core.Vallado;

namespace SpiceNet.Core;

public enum Sgp4GravityModel { Wgs72 = 1, Wgs84 = 2 }

/// <summary>Geocentric position and velocity in the True Equator Mean Equinox frame.</summary>
public sealed record TemeState(Vector3d PositionKm, Vector3d VelocityKmPerSecond);

public sealed record Sgp4Provenance(Sgp4GravityModel GravityModel, string ConstantsVersion,
    string AlgorithmVersion, string Mode, string Branch);

public sealed record Sgp4Result(TemeState? State, Sgp4Provenance? Provenance, string? Error)
{
    public bool IsSuccess => Error is null;
}

public static class Sgp4Propagator
{
    public const string AlgorithmVersion = "Vallado-SGP4/aholinch-552cb148/spicenet-2";
    public const string ConstantsVersion = "Vallado-getgravconst/aholinch-552cb148";
    public const string OperationMode = "AFSPC-dpper/Vallado-gstime";

    // A numerical work limit of 16,384 deep-space integration steps. This is not an accuracy guarantee.
    public const double MaximumAbsoluteMinutes = 16_384 * 720.0;

    public static Sgp4Result Propagate(TleElements elements, Sgp4GravityModel gravityModel, double minutesSinceEpoch)
    {
        if (gravityModel is not (Sgp4GravityModel.Wgs72 or Sgp4GravityModel.Wgs84))
            return Failure("UnknownSgp4GravityModel");
        if (!double.IsFinite(minutesSinceEpoch)) return Failure("InvalidMinutesSinceEpoch");
        if (Math.Abs(minutesSinceEpoch) > MaximumAbsoluteMinutes) return Failure("Sgp4ComputationBudgetExceeded");
        if (elements is null || !Valid(elements)) return Failure("InvalidTleElements");

        const double radiansPerDegree = Math.PI / 180;
        const double minutesPerRadian = 1440 / (2 * Math.PI);
        var epoch = elements.EpochUtc.UtcDateTime;
        // Scratch variables and resonance integration state belong to a single call.
        var record = new ElsetRec
        {
            whichconst = gravityModel == Sgp4GravityModel.Wgs72 ? SGP4.wgs72 : SGP4.wgs84,
            satid = elements.SatelliteNumber,
            jdsatepoch = 1721425.5 + DateOnly.FromDateTime(epoch).DayNumber,
            jdsatepochF = (double)epoch.TimeOfDay.Ticks / TimeSpan.TicksPerDay,
            ndot = elements.MeanMotionFirstDerivative / (minutesPerRadian * 1440),
            nddot = elements.MeanMotionSecondDerivative / (minutesPerRadian * 1440 * 1440),
            bstar = elements.BStar,
            inclo = elements.InclinationDegrees * radiansPerDegree,
            nodeo = elements.RightAscensionDegrees * radiansPerDegree,
            ecco = elements.Eccentricity,
            argpo = elements.ArgumentOfPerigeeDegrees * radiansPerDegree,
            mo = elements.MeanAnomalyDegrees * radiansPerDegree,
            no_kozai = elements.MeanMotionRevolutionsPerDay / minutesPerRadian
        };
        // Select 'a' for Lyddane node handling. The pinned initl uses gstime for both modes.
        SGP4.sgp4init('a', record);
        if (record.error != 0) return ModelFailure(record.error);
        var position = new double[3];
        var velocity = new double[3];
        if (!SGP4.sgp4(record, minutesSinceEpoch, position, velocity) || record.error != 0)
            return ModelFailure(record.error);
        if (!position.All(double.IsFinite) || !velocity.All(double.IsFinite)) return Failure("Sgp4NumericalRange");
        return new(new(new(position[0], position[1], position[2]), new(velocity[0], velocity[1], velocity[2])),
            new(gravityModel, ConstantsVersion, AlgorithmVersion, OperationMode, record.method == 'd' ? "DeepSpace" : "NearEarth"), null);
    }

    private static bool Valid(TleElements e)
    {
        if (string.IsNullOrWhiteSpace(e.SatelliteNumber) || e.EpochYear is < 1957 or > 2056 ||
            !(e.EpochDay >= 0 && e.EpochDay < (DateTime.IsLeapYear(e.EpochYear) ? 367 : 366)))
            return false;
        // The encoded epoch day has eight decimal places. Confirm the redundant calendar representation.
        var yearStart = new DateTimeOffset(e.EpochYear, 1, 1, 0, 0, 0, TimeSpan.Zero);
        double epochDay = (e.EpochUtc - yearStart).TotalDays + 1;
        return Math.Abs(e.EpochDay - epochDay) <= 1e-12 &&
            e.InclinationDegrees is >= 0 and <= 180 && e.RightAscensionDegrees is >= 0 and < 360 &&
            e.ArgumentOfPerigeeDegrees is >= 0 and < 360 && e.MeanAnomalyDegrees is >= 0 and < 360 &&
            e.Eccentricity is >= 0 and < 1 && e.MeanMotionRevolutionsPerDay is > 0 and < 100 &&
            double.IsFinite(e.BStar) && double.IsFinite(e.MeanMotionFirstDerivative) && double.IsFinite(e.MeanMotionSecondDerivative);
    }

    private static Sgp4Result ModelFailure(int code) => Failure(code switch
    {
        1 => "Sgp4MeanEccentricityOutOfRange",
        2 => "Sgp4NonpositiveMeanMotion",
        3 => "Sgp4PerturbedEccentricityOutOfRange",
        4 => "Sgp4NegativeSemilatusRectum",
        5 => "Sgp4SuborbitalEpoch",
        6 => "Sgp4SatelliteDecayed",
        7 => "Sgp4KeplerIterationLimit",
        _ => "Sgp4NumericalRange"
    });

    private static Sgp4Result Failure(string reason) => new(null, null, reason);
}
