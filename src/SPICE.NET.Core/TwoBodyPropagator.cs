namespace SpiceNet.Core;

/// <summary>Analytic elliptic two-body propagation relative to a single central body.</summary>
public static class TwoBodyPropagator
{
    public const string AlgorithmVersion = "j2000-elliptic-bisection/1";
    private const double UnitRoundoff = 1.1102230246251565e-16; // binary64, 2^-53

    public static PropagationResult Propagate(
        EllipticElements elements, double targetTdbSeconds, GravityAsset gravity, SolverSettings settings) =>
        Propagate(elements, targetTdbSeconds, gravity, settings, reserveComparisonMargin: false, out _);

    internal static PropagationResult Propagate(EllipticElements elements, double targetTdbSeconds,
        GravityAsset gravity, SolverSettings settings, bool reserveComparisonMargin, out IEnumerable<PropagationResult>? alternatives)
    {
        alternatives = null;
        if (elements is null || gravity is null || !double.IsFinite(targetTdbSeconds) ||
            !double.IsFinite(elements.EpochTdbSeconds) || !double.IsFinite(elements.SemiMajorAxisKm) ||
            !double.IsFinite(elements.Eccentricity) || !double.IsFinite(elements.InclinationRad) ||
            !double.IsFinite(elements.AscendingNodeRad) || !double.IsFinite(elements.ArgumentOfPeriapsisRad) ||
            !double.IsFinite(elements.MeanAnomalyRad))
            return PropagationResult.Failure(PropagationError.InvalidInput);

        if (settings is null || !double.IsFinite(settings.AnomalyToleranceRad) ||
            settings.AnomalyToleranceRad <= 0 || settings.AnomalyToleranceRad > Math.PI || settings.MaxIterations < 1 ||
            !ValidOptionalLimit(settings.MaxEstimatedPositionErrorKm) ||
            !ValidOptionalLimit(settings.MaxEstimatedVelocityErrorKmPerSecond))
            return PropagationResult.Failure(PropagationError.InvalidSettings);

        double axis = elements.SemiMajorAxisKm;
        double ecc = elements.Eccentricity;
        if (axis <= 0 || ecc < 0 || ecc > 0.9 || elements.InclinationRad < 0 || elements.InclinationRad > Math.PI ||
            Math.Abs(elements.AscendingNodeRad) > Math.Tau || Math.Abs(elements.ArgumentOfPeriapsisRad) > Math.Tau ||
            Math.Abs(elements.MeanAnomalyRad) > Math.Tau)
            return PropagationResult.Failure(PropagationError.UnsupportedOrbit);

        if (!gravity.Covers(elements.EpochTdbSeconds) || !gravity.Covers(targetTdbSeconds))
            return PropagationResult.Failure(PropagationError.OutsideCoverage);

        double speedScale = Math.Sqrt(gravity.Km3PerSecond2) / Math.Sqrt(axis);
        double meanMotion = speedScale / axis;
        double elapsed = targetTdbSeconds - elements.EpochTdbSeconds;
        double advance = meanMotion * elapsed;
        if (!double.IsNormal(meanMotion) || !double.IsNormal(speedScale) ||
            !double.IsNormal(axis * (1 - ecc)) || !double.IsNormal(axis * (1 + ecc)) ||
            !double.IsNormal(speedScale / (1 - ecc)) || !double.IsFinite(advance) ||
            (elapsed != 0 && !double.IsNormal(advance)))
            return PropagationResult.Failure(PropagationError.NumericalRange);

        double phase = elements.MeanAnomalyRad + advance;
        if (!double.IsFinite(phase))
            return PropagationResult.Failure(PropagationError.NumericalRange);

        double mean = Math.IEEERemainder(phase, Math.Tau);
        double phaseNoise = 8 * UnitRoundoff * (1 + Math.Abs(elements.MeanAnomalyRad) + Math.Abs(advance) + Math.Abs(mean));
        var solution = SolveAnomaly(mean, ecc, phaseNoise, settings, reserveComparisonMargin, out var earlier);
        var result = solution.Error is { } error ? PropagationResult.Failure(error, solution.IterationLimitCause)
            : CalculateState(elements, targetTdbSeconds, gravity, settings, speedScale, solution);
        if (earlier is not null)
        {
            alternatives = EarlierStates(elements, targetTdbSeconds, gravity, settings, speedScale, earlier, solution.Iterations);
            if (!result.IsSuccess) result = alternatives.FirstOrDefault() ?? result;
        }
        return result;
    }

    private static IEnumerable<PropagationResult> EarlierStates(EllipticElements elements, double targetTdbSeconds,
        GravityAsset gravity, SolverSettings settings, double speedScale, List<AnomalySolution> earlier, int iterations)
    {
        // Convert earlier qualifying iterates to Cartesian states only if the preferred reference fails.
        // Report the actual number of bisections even when an earlier iterate certifies the native state.
        for (int i = earlier.Count - 1; i >= 0; i--)
        {
            var state = CalculateState(elements, targetTdbSeconds, gravity, settings, speedScale,
                earlier[i] with { Iterations = iterations });
            if (state.IsSuccess) yield return state;
        }
    }

    private static PropagationResult CalculateState(EllipticElements elements, double targetTdbSeconds,
        GravityAsset gravity, SolverSettings settings, double speedScale, AnomalySolution solution)
    {
        double axis = elements.SemiMajorAxisKm, ecc = elements.Eccentricity;
        var (sinE, cosE) = Math.SinCos(solution.Anomaly);
        double halfSin = Math.Sin(0.5 * solution.Anomaly);
        double denominator = (1 - ecc) + 2 * ecc * halfSin * halfSin;
        double beta = Math.Sqrt((1 - ecc) * (1 + ecc));
        double speedFactor = speedScale / denominator;
        double x = axis * (cosE - ecc);
        double y = axis * (beta * sinE);
        double vx = -speedFactor * sinE;
        double vy = speedFactor * (beta * cosE);

        var (sinNode, cosNode) = Math.SinCos(elements.AscendingNodeRad);
        var (sinI, cosI) = Math.SinCos(elements.InclinationRad);
        var (sinArg, cosArg) = Math.SinCos(elements.ArgumentOfPeriapsisRad);
        var periapsis = new Vector3d(cosNode * cosArg - sinNode * sinArg * cosI,
            sinNode * cosArg + cosNode * sinArg * cosI, sinArg * sinI);
        var transverse = new Vector3d(-cosNode * sinArg - sinNode * cosArg * cosI,
            -sinNode * sinArg + cosNode * cosArg * cosI, cosArg * sinI);
        var position = Rotate(periapsis, transverse, x, y);
        var velocity = Rotate(periapsis, transverse, vx, vy);
        double positionError = axis * (solution.Uncertainty + 32 * UnitRoundoff * (1 + ecc));
        double velocityError = (speedScale / (1 - ecc)) * (solution.Uncertainty + 64 * UnitRoundoff);
        if (!HasRepresentableMagnitude(position) || !HasRepresentableMagnitude(velocity) ||
            !double.IsNormal(positionError) || !double.IsNormal(velocityError))
            return PropagationResult.Failure(PropagationError.NumericalRange);
        if (positionError > settings.MaxEstimatedPositionErrorKm || velocityError > settings.MaxEstimatedVelocityErrorKmPerSecond)
            return PropagationResult.Failure(PropagationError.ErrorBudgetExceeded);

        var diagnostics = new PropagationDiagnostics(solution.Iterations, solution.Uncertainty, positionError, velocityError);
        var replay = new PropagationReplay(elements, targetTdbSeconds, gravity, settings, AlgorithmVersion, PropagationReplay.CurrentRuntime);
        return PropagationResult.Success(new CartesianState(position, velocity), diagnostics, replay);
    }

    private readonly record struct AnomalySolution(double Anomaly, int Iterations, double Uncertainty,
        PropagationError? Error, IterationLimitCause? IterationLimitCause = null);

    private static AnomalySolution SolveAnomaly(double mean, double ecc, double phaseNoise, SolverSettings settings,
        bool reserveComparisonMargin, out List<AnomalySolution>? earlier)
    {
        earlier = null;
        double slopeMinimum = 1 - ecc;
        double uncertainty = phaseNoise / slopeMinimum;
        if (uncertainty > settings.AnomalyToleranceRad)
            return new(0, 0, 0, PropagationError.UnattainableTolerance);

        if (ecc == 0 || mean == 0)
            return new(mean, 0, uncertainty, null);

        // Uncertainty in evaluating the residual can also affect which bisection endpoint is chosen.
        double meanAbs = Math.Abs(mean);
        double residualNoise = 8 * UnitRoundoff * (1 + Math.PI + meanAbs);
        uncertainty = (phaseNoise + residualNoise) / slopeMinimum;
        if (uncertainty > settings.AnomalyToleranceRad)
            return new(0, 0, 0, PropagationError.UnattainableTolerance);

        // Leave room in the requested tolerance for a separately computed native state.
        // The comparison margin is optional. Remember every iterate that meets the user's tolerance.
        double target = reserveComparisonMargin
            ? uncertainty + (settings.AnomalyToleranceRad - uncertainty) / 4 : settings.AnomalyToleranceRad;
        double low = 0;
        double high = Math.PI;
        for (int iteration = 1; iteration <= settings.MaxIterations; iteration++)
        {
            double middle = low + (high - low) / 2;
            double residual = (middle - ecc * Math.Sin(middle)) - meanAbs;
            double bracketRadius = Math.Max(middle - low, high - middle);
            double estimatedError = uncertainty + Math.Min(bracketRadius, Math.Abs(residual) / slopeMinimum);
            bool stalled = middle == low || middle == high;
            if (estimatedError <= settings.AnomalyToleranceRad)
            {
                var candidate = new AnomalySolution(Math.CopySign(middle, mean), iteration, estimatedError, null);
                if (estimatedError <= target || iteration == settings.MaxIterations || stalled)
                    return candidate;
                (earlier ??= []).Add(candidate);
            }
            if (stalled)
                return new(0, iteration, 0, PropagationError.IterationLimit, IterationLimitCause.NumericalResolutionStall);
            if (residual > 0)
                high = middle;
            else
                low = middle;
        }
        return new(0, settings.MaxIterations, 0, PropagationError.IterationLimit, IterationLimitCause.IterationBudgetExhausted);
    }

    private static Vector3d Rotate(Vector3d p, Vector3d q, double x, double y)
        => new(p.X * x + q.X * y, p.Y * x + q.Y * y, p.Z * x + q.Z * y);

    internal static bool HasRepresentableMagnitude(Vector3d vector) =>
        double.IsNormal(Math.Max(Math.Abs(vector.X), Math.Max(Math.Abs(vector.Y), Math.Abs(vector.Z))));

    private static bool ValidOptionalLimit(double? limit) =>
        limit is null || (double.IsFinite(limit.Value) && limit.Value > 0);
}
