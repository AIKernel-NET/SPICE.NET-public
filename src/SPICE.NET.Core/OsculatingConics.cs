namespace SpiceNet.Core;

/// <summary>NAIF osculating elements at the epoch, in J2000 axes, km, rad, TDB seconds and km³/s².</summary>
public sealed record ConicElements(double PeriapsisKm, double Eccentricity, double InclinationRad,
    double AscendingNodeRad, double ArgumentOfPeriapsisRad, double MeanAnomalyRad, double EpochTdbSeconds, double Gm);

public enum ConicError { InvalidInput, NotElliptic, UndefinedOrbitalPlane, UndefinedNode, UndefinedPeriapsis, AmbiguousConic, NumericalRange, UnresolvedRoundTrip }

public static class OsculatingConics
{
    public const string AlgorithmVersion = "meridian-osculating-conics/2";
    internal const string Version1 = "meridian-osculating-conics/1";
    private const double Roundoff = 64 * 2.2204460492503131e-16;
    private const double ReconstructionTolerance = 8 * Roundoff;
    private static bool Finite(Vector3d v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);
    private static double Positive(double angle)
    {
        if (angle < 0) angle += Math.Tau;
        return angle == Math.Tau || angle == 0 ? 0 : angle;
    }

    // The small differences in Kepler's equations need relative accuracy at the parabolic boundary.
    private static double AnomalyRemainder(double x, bool hyperbolic)
    {
        if (Math.Abs(x) > 0.1) return hyperbolic ? Math.Sinh(x) - x : x - Math.Sin(x);
        double t = (hyperbolic ? 1 : -1) * x * x;
        return x * x * x * (1d / 6 + t * (1d / 120 + t * (1d / 5040 + t * (1d / 362880 + t / 39916800))));
    }

    private static double Mean(double x, double e) => e == 1 ? x + x * (x * (x / 3)) :
        Math.Abs(1 - e) * x + e * AnomalyRemainder(x, e > 1);

    private static double Solve(double m, double e)
    {
        if (m == 0) return 0;
        double target = Math.Abs(m);
        if (e == 1)
        {
            if (target < 1e-8) return m; // Barker's cubic correction is below half an ulp.
            // Barker's equation D + D³/3 = M. Avoid overflow in 1.5*M.
            double a = target < double.MaxValue / 2 ? Math.Asinh(1.5 * target) : Math.Log(target) + Math.Log(3);
            return Math.CopySign(2 * Math.Sinh(a / 3), m);
        }
        double hi = e < 1 ? Math.PI : Math.Asinh(target / e) + 1;
        hi = Math.Min(hi, Math.BitIncrement(target / Math.Abs(1 - e)));
        double lo = 0;
        for (int n = 0; n < 1100; n++)
        {
            double mid = lo + (hi - lo) / 2;
            if (mid == lo || mid == hi) break;
            double y = Mean(mid, e);
            if (y == target) return Math.CopySign(mid, m);
            if (y < target) lo = mid; else hi = mid;
        }
        return Math.CopySign(Math.Abs(Mean(lo, e) - target) < Math.Abs(Mean(hi, e) - target) ? lo : hi, m);
    }

    private static ConicError? Validate(ConicElements? el)
    {
        if (el == null || !double.IsFinite(el.PeriapsisKm) || el.PeriapsisKm <= 0 ||
            !double.IsFinite(el.Gm) || el.Gm <= 0 || !double.IsFinite(el.Eccentricity) || el.Eccentricity < 0 ||
            !double.IsFinite(el.InclinationRad) || el.InclinationRad < 0 || el.InclinationRad > Math.PI ||
            !double.IsFinite(el.AscendingNodeRad) || !double.IsFinite(el.ArgumentOfPeriapsisRad) ||
            !double.IsFinite(el.MeanAnomalyRad) || !double.IsFinite(el.EpochTdbSeconds)) return ConicError.InvalidInput;
        if (el.Eccentricity <= Roundoff) return ConicError.UndefinedPeriapsis;
        if (Math.Sin(el.InclinationRad) <= Roundoff) return ConicError.UndefinedNode;
        return null;
    }

    public static ConicError? FromElliptic(EllipticElements? ellipse, double gm, out ConicElements? elements) =>
        FromElliptic(ellipse, gm, out elements, legacy: false);

    internal static ConicError? FromElliptic(EllipticElements? ellipse, double gm, out ConicElements? elements, bool legacy)
    {
        elements = null;
        if (ellipse == null || !double.IsFinite(ellipse.SemiMajorAxisKm) || ellipse.SemiMajorAxisKm <= 0 ||
            !double.IsFinite(ellipse.Eccentricity) || ellipse.Eccentricity < 0) return ConicError.InvalidInput;
        if (ellipse.Eccentricity >= 1) return ConicError.NotElliptic;
        var result = new ConicElements(ellipse.SemiMajorAxisKm * (1 - ellipse.Eccentricity), ellipse.Eccentricity,
            ellipse.InclinationRad, ellipse.AscendingNodeRad, ellipse.ArgumentOfPeriapsisRad, ellipse.MeanAnomalyRad, ellipse.EpochTdbSeconds, gm);
        if (Validate(result) is { } error) return error;
        if (!legacy && !RecoveredLength(ellipse.SemiMajorAxisKm, result.PeriapsisKm / (1 - ellipse.Eccentricity)))
            return ConicError.UnresolvedRoundTrip;
        elements = result;
        return null;
    }

    public static ConicError? ToElliptic(ConicElements? elements, out EllipticElements? ellipse) =>
        ToElliptic(elements, out ellipse, legacy: false);

    internal static ConicError? ToElliptic(ConicElements? elements, out EllipticElements? ellipse, bool legacy)
    {
        ellipse = null;
        if (Validate(elements) is { } error) return error;
        var el = elements!;
        if (el.Eccentricity >= 1) return ConicError.NotElliptic;
        double a = el.PeriapsisKm / (1 - el.Eccentricity);
        if (!double.IsFinite(a)) return ConicError.NumericalRange;
        if (!legacy && !RecoveredLength(el.PeriapsisKm, a * (1 - el.Eccentricity)))
            return ConicError.UnresolvedRoundTrip;
        ellipse = new(a, el.Eccentricity, el.InclinationRad, el.AscendingNodeRad, el.ArgumentOfPeriapsisRad,
            el.MeanAnomalyRad, el.EpochTdbSeconds);
        return null;
    }

    /// <summary>State at the element epoch. Undefined classical angles on circular or equatorial orbits are refused.</summary>
    public static ConicError? ToState(ConicElements? elements, out CartesianState? state)
    {
        state = null;
        if (Validate(elements) is { } error) return error;
        var el = elements!;
        double e = el.Eccentricity, q = el.PeriapsisKm;
        double mean = el.MeanAnomalyRad;
        if (e < 1 && Math.Abs(mean) > Math.PI)
        {
            // SinCos reduces even large arguments against π with extended internal precision.
            var (sinMean, cosMean) = Math.SinCos(mean);
            mean = Math.Abs(mean) == Math.Tau ? 0 : Math.Atan2(sinMean, cosMean);
        }
        double anomaly = Solve(mean, e);
        double x, y, vx, vy, speed = Math.Sqrt(el.Gm) / Math.Sqrt(q);
        if (e == 1)
        {
            double square = anomaly * anomaly, scale = speed * Math.Sqrt(2) / (1 + square);
            x = q * (1 - square); y = 2 * (q * anomaly); vx = -scale * anomaly; vy = scale;
        }
        else
        {
            bool hyper = e > 1;
            double delta = Math.Abs(1 - e);
            double half = hyper ? Math.Sinh(anomaly / 2) : Math.Sin(anomaly / 2);
            double offset = 2 * (half / Math.Sqrt(delta)) * (half / Math.Sqrt(delta));
            double sine = hyper ? Math.Sinh(anomaly) : Math.Sin(anomaly);
            double cosine = hyper ? Math.Cosh(anomaly) : Math.Cos(anomaly);
            double scale = speed / (1 + e * offset);
            x = q * (1 - offset); y = q * (sine / Math.Sqrt(delta)) * Math.Sqrt(1 + e);
            vx = -scale * (sine / Math.Sqrt(delta)); vy = scale * Math.Sqrt(1 + e) * cosine;
        }
        // Transposing the passive ZXZ transformation gives the perifocal basis in J2000.
        var axes = RotationGeometry.FromEuler(CartesianAxis.Z, CartesianAxis.X, CartesianAxis.Z,
            new(el.ArgumentOfPeriapsisRad, el.InclinationRad, el.AscendingNodeRad)).Value!.Value.Transpose();
        var r = axes.Apply(new(x, y, 0));
        var v = axes.Apply(new(vx, vy, 0));
        if (!Finite(r) || !Finite(v) || RotationGeometry.Length(r) == 0 || RotationGeometry.Length(v) == 0)
            return ConicError.NumericalRange;
        state = new(r, v);
        return null;
    }

    /// <summary>Recover the elements at this state epoch. An unresolved conic type returns AmbiguousConic.
    /// A caller with independent knowledge of a parabola can request its constrained solution.</summary>
    public static ConicError? FromState(CartesianState? state, double epochTdbSeconds, double gm,
        out ConicElements? elements, bool knownParabola = false)
    {
        elements = null;
        if (state == null || !Finite(state.PositionKm) || !Finite(state.VelocityKmPerSecond) ||
            !double.IsFinite(epochTdbSeconds) || !double.IsFinite(gm) || gm <= 0) return ConicError.InvalidInput;
        var r = state.PositionKm;
        var v = state.VelocityKmPerSecond;
        double radius = RotationGeometry.Length(r);
        if (radius == 0) return ConicError.InvalidInput;
        var h = RotationGeometry.Cross(r, v);
        double length = RotationGeometry.Length(h);
        if (length == 0) return ConicError.UndefinedOrbitalPlane;
        double speed = RotationGeometry.Length(v);
        if (!double.IsFinite(radius) || !double.IsFinite(length) || !double.IsFinite(speed)) return ConicError.NumericalRange;
        var normal = RotationGeometry.Scale(h, 1 / length);
        var radial = RotationGeometry.Scale(r, 1 / radius);
        var vxh = RotationGeometry.Cross(v, h);
        var eccentric = new Vector3d(vxh.X / gm - radial.X, vxh.Y / gm - radial.Y, vxh.Z / gm - radial.Z);
        double e = RotationGeometry.Length(eccentric);
        // Cancellation in (v × (r × v))/GM can amplify component roundoff on nearly radial orbits.
        double scaledSpeed = (speed / Math.Sqrt(gm)) * Math.Sqrt(radius);
        double noise = Roundoff * (1 + e + scaledSpeed * scaledSpeed);
        if (!double.IsFinite(noise) || !Finite(normal) || !Finite(radial)) return ConicError.NumericalRange;
        if (noise >= 1) return ConicError.UnresolvedRoundTrip;
        if (e <= noise) return ConicError.UndefinedPeriapsis;
        double sinI = double.Hypot(normal.X, normal.Y);
        double planeNoise = Roundoff * (radius / length) * speed;
        if (planeNoise >= 1) return ConicError.UndefinedOrbitalPlane;
        if (sinI <= planeNoise) return ConicError.UndefinedNode;
        var node = new Vector3d(-normal.Y / sinI, normal.X / sinI, 0);
        var peri = RotationGeometry.Scale(eccentric, 1 / e);
        if (Math.Abs(e - 1) <= noise)
        {
            if (!knownParabola) return ConicError.AmbiguousConic;
            e = 1;
        }
        else if (knownParabola) return ConicError.InvalidInput;
        var transverse = RotationGeometry.Cross(normal, peri);
        double q = (length / gm) * (length / (1 + e));
        if (!double.IsFinite(q) || q <= 0) return ConicError.NumericalRange;
        double transverseDistance = RotationGeometry.Dot(r, transverse) / q;
        double anomaly;
        if (e == 1) anomaly = transverseDistance / 2;
        else if (e < 1)
        {
            double sine = transverseDistance * Math.Sqrt((1 - e) / (1 + e));
            double cosine = e + (1 - e) * (RotationGeometry.Dot(r, peri) / q);
            anomaly = Math.Atan2(sine, cosine);
        }
        else anomaly = Math.Asinh(transverseDistance * Math.Sqrt((e - 1) / (e + 1)));
        double mean = Mean(anomaly, e);
        if (!double.IsFinite(mean)) return ConicError.NumericalRange;
        var result = new ConicElements(q, e, Math.Atan2(sinI, normal.Z), Positive(Math.Atan2(node.Y, node.X)),
            Positive(Math.Atan2(RotationGeometry.Dot(peri, RotationGeometry.Cross(normal, node)), RotationGeometry.Dot(peri, node))),
            e < 1 ? Positive(mean) : mean, epochTdbSeconds, gm);
        // Rounding e close to 1 or a small negative anomaly to a value near 2π can destroy the
        // information needed to recover this state. Check both reconstructed vectors before publishing it.
        if (ToState(result, out var check) != null || !Recovered(r, check!.PositionKm) || !Recovered(v, check.VelocityKmPerSecond))
            return ConicError.UnresolvedRoundTrip;
        elements = result;
        return null;
    }

    private static bool Recovered(Vector3d original, Vector3d actual)
    {
        var delta = new Vector3d(actual.X - original.X, actual.Y - original.Y, actual.Z - original.Z);
        return RotationGeometry.Length(delta) / RotationGeometry.Length(original) <= ReconstructionTolerance;
    }

    private static bool RecoveredLength(double original, double actual) =>
        Math.Abs(actual - original) / original <= ReconstructionTolerance;
}
