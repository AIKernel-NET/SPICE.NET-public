using System.Text.Json.Serialization;

namespace SpiceNet.Core;

/// <summary>Reception corrections in an inertial J2000 frame at the observer epoch.</summary>
public enum SpkCorrection
{
    NONE, LT, [JsonStringEnumMemberName("LT+S")] LTPlusS, CN, [JsonStringEnumMemberName("CN+S")] CNPlusS
}

public sealed partial class SpkKernel
{
    internal static string CorrectionName(SpkCorrection correction) => correction switch
    {
        SpkCorrection.NONE => "NONE", SpkCorrection.LT => "LT", SpkCorrection.LTPlusS => "LT+S",
        SpkCorrection.CN => "CN", SpkCorrection.CNPlusS => "CN+S",
        _ => throw new SpkException("InvalidQuery", "Unknown SPK correction.")
    };

    internal static void CheckSpkQuery(int frame, SpkCorrection correction)
    {
        if (!Enum.IsDefined(correction) || frame == 0 || (correction != SpkCorrection.NONE && frame != 1))
            throw new SpkException("InvalidQuery", "Use a defined correction and a nonzero frame; reception corrections require J2000.");
    }

    private const double LightSpeedKmPerSecond = 299792.458;

    public SpkState Evaluate(int target, int observer, int frame, double et, SpkCorrection correction)
        => EvaluateAt(target, observer, frame, et, correction, archivedReception: false);

    internal SpkState EvaluateAt(int target, int observer, int frame, double et, SpkCorrection correction,
        bool archivedReception)
    {
        CheckSpkQuery(frame, correction);
        if (correction == SpkCorrection.NONE) return Evaluate(target, observer, frame, et);
        ValidateTime(et);
        if (target == observer) return default;
        var step = new ReceptionStep(Evaluate(observer, 0, frame, et), Evaluate(target, observer, frame, et));
        for (int pass = 1; !step.Complete; pass++)
        {
            double epoch = et - step.LightTime;
            step.Advance(Evaluate(target, 0, frame, epoch), epoch, pass, correction, archivedReception);
        }
        if (!step.NeedsAcceleration) return step.Finish(default);
        var before = Evaluate(observer, 0, frame, et - 1);
        var after = Evaluate(observer, 0, frame, et + 1);
        return step.Finish(ObserverAcceleration(before, after));
    }

    private static Vector3d ObserverAcceleration(SpkState before, SpkState after) =>
        RotationGeometry.Scale(Subtract(after.VelocityKmPerSecond, before.VelocityKmPerSecond), 0.5);

    // Both the scalar solver and the batched native preflight advance this same recurrence.
    private struct ReceptionStep(SpkState observer, SpkState geometric)
    {
        internal double LightTime { get; private set; } = RotationGeometry.Length(geometric.PositionKm) / LightSpeedKmPerSecond;
        internal bool Complete { get; private set; }
        internal bool NeedsAcceleration { get; private set; }
        private double previous = double.NaN;
        private double range;
        private Vector3d direction;
        private SpkState state;

        internal void Advance(SpkState emission, double epoch, int pass, SpkCorrection mode, bool archived)
        {
            var position = Subtract(emission.PositionKm, observer.PositionKm);
            range = RotationGeometry.Length(position);
            double next = range / LightSpeedKmPerSecond;
            if (!double.IsFinite(next)) throw new SpkException("SpkNumericalRange", "Nonfinite light time.");
            double difference = Math.Abs(next - LightTime), scale = Math.Max(1, Math.Abs(epoch));
            bool withinTolerance = archived ? difference <= 1e-17 * scale : difference / scale <= 1e-17;
            if (mode is SpkCorrection.CN or SpkCorrection.CNPlusS && !withinTolerance)
            {
                if (next == previous) throw new SpkException(IterationLimitCause.NumericalResolutionStall);
                if (pass == 5) throw new SpkException(IterationLimitCause.IterationBudgetExhausted);
                previous = LightTime;
                LightTime = next;
                return;
            }
            Complete = true;
            var velocity = Subtract(emission.VelocityKmPerSecond, observer.VelocityKmPerSecond);
            if (range != 0)
            {
                direction = RotationGeometry.Scale(position, 1 / range);
                double divisor = LightSpeedKmPerSecond + RotationGeometry.Dot(direction, emission.VelocityKmPerSecond);
                if (!(divisor > 1e-10 * LightSpeedKmPerSecond)) throw new SpkException("SpkNumericalRange", "Singular light time derivative.");
                double rate = RotationGeometry.Dot(direction, velocity) / divisor;
                velocity = Subtract(RotationGeometry.Scale(emission.VelocityKmPerSecond, 1 - rate), observer.VelocityKmPerSecond);
                NeedsAcceleration = mode is SpkCorrection.LTPlusS or SpkCorrection.CNPlusS;
            }
            state = new(position, velocity);
        }

        internal readonly SpkState Finish(Vector3d acceleration) => NeedsAcceleration
            ? Stellar(state.PositionKm, range, direction, state.VelocityKmPerSecond, observer.VelocityKmPerSecond, acceleration)
            : Checked(state);
    }

    private static SpkState Stellar(Vector3d position, double range, Vector3d direction, Vector3d velocity,
        Vector3d observerVelocity, Vector3d acceleration)
    {
        var beta = RotationGeometry.Scale(observerVelocity, 1 / LightSpeedKmPerSecond);
        if (!(RotationGeometry.Length(beta) < 1)) throw new SpkException("SpkNumericalRange", "Observer speed reaches light speed.");
        double projection = RotationGeometry.Dot(beta, direction);
        var transverse = Subtract(beta, RotationGeometry.Scale(direction, projection));
        double cosine = Math.Sqrt(1 - RotationGeometry.Dot(transverse, transverse));
        var apparent = Add(RotationGeometry.Scale(direction, cosine), transverse);
        if (RotationGeometry.Length(transverse) < 1e-6)
        {
            // At small aberration angles N0067 differentiates the correction itself
            // at ±1 second, using linearized target position and observer velocity.
            var before = StellarOffset(Subtract(position, velocity), Subtract(observerVelocity, acceleration));
            var after = StellarOffset(Add(position, velocity), Add(observerVelocity, acceleration));
            return Checked(new(RotationGeometry.Scale(apparent, range),
                Add(velocity, RotationGeometry.Scale(Subtract(after, before), 0.5))));
        }
        double rangeRate = RotationGeometry.Dot(direction, velocity);
        var directionRate = RotationGeometry.Scale(Subtract(velocity, RotationGeometry.Scale(direction, rangeRate)), 1 / range);
        var betaRate = RotationGeometry.Scale(acceleration, 1 / LightSpeedKmPerSecond);
        double projectionRate = RotationGeometry.Dot(betaRate, direction) + RotationGeometry.Dot(beta, directionRate);
        var transverseRate = Subtract(Subtract(betaRate, RotationGeometry.Scale(direction, projectionRate)),
            RotationGeometry.Scale(directionRate, projection));
        double cosineRate = -RotationGeometry.Dot(transverse, transverseRate) / cosine;
        var apparentRate = Add(Add(RotationGeometry.Scale(directionRate, cosine),
            RotationGeometry.Scale(direction, cosineRate)), transverseRate);
        return Checked(new(RotationGeometry.Scale(apparent, range),
            Add(RotationGeometry.Scale(apparent, rangeRate), RotationGeometry.Scale(apparentRate, range))));
    }

    private static Vector3d StellarOffset(Vector3d position, Vector3d observerVelocity)
    {
        double range = RotationGeometry.Length(position);
        if (range == 0) return default;
        var unit = RotationGeometry.Scale(position, 1 / range);
        var beta = RotationGeometry.Scale(observerVelocity, 1 / LightSpeedKmPerSecond);
        var transverse = Subtract(beta, RotationGeometry.Scale(unit, RotationGeometry.Dot(beta, unit)));
        double cosine = Math.Sqrt(Math.Max(0, 1 - RotationGeometry.Dot(transverse, transverse)));
        return Add(RotationGeometry.Scale(transverse, range), RotationGeometry.Scale(position, cosine - 1));
    }
}
