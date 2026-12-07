namespace SpiceNet.Core;

/// <summary>A geometric state of one body relative to one center in J2000 axes.</summary>
public sealed record HistorySample(double EpochTdbSeconds, CartesianState State);

/// <summary>Vectorial osculating elements avoid undefined periapsis and node angles on circular/equatorial orbits.</summary>
public sealed record HistoryElements(double EpochTdbSeconds, Vector3d EccentricityVector,
    Vector3d AngularMomentumKm2PerSecond, double ReciprocalSemiMajorAxisPerKm, double InclinationRad);

public sealed record HistorySummary(int Count, double MinRadiusKm, double MaxRadiusKm, double MeanRadiusKm,
    double ClosestSampleTdbSeconds, HistoryElements[] Elements);

public static class OrbitHistory
{
    public const string AlgorithmVersion = "meridian-history-vectorial-1";

    /// <summary>Validate the caller's maximum time between observations, in TDB seconds.</summary>
    public static string? CheckMaxGapSeconds(double seconds) =>
        double.IsFinite(seconds) && seconds > 0 ? null : "InvalidMaxGapSeconds";

    /// <summary>Analyze every supplied sample in order. The interval limit is a caller-specified data-quality condition.</summary>
    public static HistorySummary Analyze(ReadOnlySpan<HistorySample> samples, GravityAsset gravity, double maxGapSeconds)
    {
        ArgumentNullException.ThrowIfNull(gravity);
        if (samples.IsEmpty || CheckMaxGapSeconds(maxGapSeconds) is not null)
            throw new ArgumentException("InvalidHistory");
        var elements = new HistoryElements[samples.Length];
        double minimum = double.PositiveInfinity, maximum = 0, mean = 0, closest = 0;
        double mu = gravity.Km3PerSecond2;
        for (int i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            if (sample?.State is null || !double.IsFinite(sample.EpochTdbSeconds))
                throw new ArgumentException("InvalidHistorySample");
            double et = sample.EpochTdbSeconds;
            if (!gravity.Covers(et)) throw new ArgumentException("OutsideCoverage");
            if (i > 0 && et <= samples[i - 1].EpochTdbSeconds) throw new ArgumentException("UnorderedHistory");
            if (i > 0 && et - samples[i - 1].EpochTdbSeconds > maxGapSeconds) throw new ArgumentException("HistoryGap");
            var r = sample.State.PositionKm;
            var v = sample.State.VelocityKmPerSecond;
            if (!Finite(r) || !Finite(v)) throw new ArgumentException("InvalidHistorySample");
            double radius = double.Hypot(double.Hypot(r.X, r.Y), r.Z);
            if (radius == 0) throw new ArgumentException("ZeroRadius");
            var h = Cross(r, v);
            var vxh = Cross(v, h);
            var e = new Vector3d(vxh.X / mu - r.X / radius, vxh.Y / mu - r.Y / radius, vxh.Z / mu - r.Z / radius);
            double reciprocalAxis = 2 / radius - (v.X * v.X + v.Y * v.Y + v.Z * v.Z) / mu;
            if (!double.IsFinite(radius) || !Finite(e) || !Finite(h) || !double.IsFinite(reciprocalAxis))
                throw new ArgumentException("NumericalRange");
            if (h == default) throw new ArgumentException("UndefinedOrbitalPlane");
            double horizontalMomentum = double.Hypot(h.X, h.Y);
            if (!double.IsFinite(horizontalMomentum)) throw new ArgumentException("NumericalRange");
            double inclination = Math.Atan2(horizontalMomentum, h.Z);
            elements[i] = new(et, e, h, reciprocalAxis, inclination);
            if (radius < minimum) { minimum = radius; closest = et; }
            maximum = Math.Max(maximum, radius);
            mean += (radius - mean) / (i + 1);
        }
        return new(samples.Length, minimum, maximum, mean, closest, elements);
    }

    private static bool Finite(Vector3d v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);
    private static Vector3d Cross(Vector3d a, Vector3d b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
}
