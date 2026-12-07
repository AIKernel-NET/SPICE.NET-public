using System.Runtime.InteropServices;

namespace SpiceNet.Core;

/// <summary>Classical elements relative to the central body in J2000, at a TDB epoch in seconds past J2000.</summary>
public sealed record EllipticElements(
    double SemiMajorAxisKm,
    double Eccentricity,
    double InclinationRad,
    double AscendingNodeRad,
    double ArgumentOfPeriapsisRad,
    double MeanAnomalyRad,
    double EpochTdbSeconds);

/// <summary>Requested numerical resolution, work limit and optional limits on estimated state errors.</summary>
public sealed record SolverSettings(
    double AnomalyToleranceRad,
    int MaxIterations,
    double? MaxEstimatedPositionErrorKm = null,
    double? MaxEstimatedVelocityErrorKmPerSecond = null);

public readonly record struct Vector3d(double X, double Y, double Z);

/// <summary>Central-body-relative state in J2000 inertial axes.</summary>
public sealed record CartesianState(Vector3d PositionKm, Vector3d VelocityKmPerSecond);

/// <summary>Numerical estimates for the specified two-body model, excluding physical and input uncertainties.</summary>
public sealed record PropagationDiagnostics(
    int Iterations,
    double EstimatedAnomalyErrorRad,
    double EstimatedPositionErrorKm,
    double EstimatedVelocityErrorKmPerSecond);

/// <summary>Why elliptic bisection stopped before it could certify the requested tolerance.</summary>
public enum IterationLimitCause
{
    IterationBudgetExhausted,
    NumericalResolutionStall
}

public enum PropagationError
{
    InvalidInput,
    UnsupportedOrbit,
    InvalidSettings,
    OutsideCoverage,
    NumericalRange,
    UnattainableTolerance,
    IterationLimit,
    ErrorBudgetExceeded,
    ReplayEnvironmentMismatch,
    CspiceLibraryNotFound
}

public sealed record PropagationReplay(
    EllipticElements Elements,
    double TargetTdbSeconds,
    GravityAsset Gravity,
    SolverSettings Settings,
    string AlgorithmVersion,
    string NumericRuntime)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CspiceIdentity? Cspice { get; init; }
    internal static string CurrentRuntime { get; } =
        $"{RuntimeInformation.FrameworkDescription}/{RuntimeInformation.RuntimeIdentifier}/{RuntimeInformation.ProcessArchitecture}";

    public PropagationResult Reproduce() => Reproduce(null);

    public PropagationResult Reproduce(ICspiceOrbitProvider? cspice)
    {
        if (NumericRuntime != CurrentRuntime)
            return PropagationResult.Failure(PropagationError.ReplayEnvironmentMismatch);
        if (AlgorithmVersion == TwoBodyBatch.CspiceAlgorithmVersion && Cspice is { IsValid: true })
        {
            if (cspice is null) return PropagationResult.Failure(PropagationError.ReplayEnvironmentMismatch);
            TwoBodyBatchResult batch;
            try
            {
                var pinned = cspice.BindOrbitReplay(Cspice);
                if (pinned is null) return PropagationResult.Failure(PropagationError.ReplayEnvironmentMismatch);
                batch = TwoBodyBatch.Propagate([new(Elements, TargetTdbSeconds, Gravity, Settings)], new(1, 1),
                    new(OrbitalEngine.Cspice, OrbitalDispatch.Direct, 1, 1), pinned);
            }
            catch (SpkException error) when (error.Code == nameof(PropagationError.CspiceLibraryNotFound))
            {
                return PropagationResult.Failure(PropagationError.CspiceLibraryNotFound);
            }
            catch (SpkException error) when (error.Code == nameof(PropagationError.ReplayEnvironmentMismatch))
            {
                return PropagationResult.Failure(PropagationError.ReplayEnvironmentMismatch);
            }
            if (!batch.IsSuccess)
                return PropagationResult.Failure(batch.ObjectError ?? PropagationError.InvalidInput, batch.IterationLimitCause);
            return batch.Provenance!.Cspice == Cspice ? batch.Results[0]
                : PropagationResult.Failure(PropagationError.ReplayEnvironmentMismatch);
        }
        if (AlgorithmVersion != TwoBodyPropagator.AlgorithmVersion || Cspice is not null)
            return PropagationResult.Failure(PropagationError.ReplayEnvironmentMismatch);

        return TwoBodyPropagator.Propagate(Elements, TargetTdbSeconds, Gravity, Settings);
    }
}

/// <summary>A failed request returns an error code and no state.</summary>
public sealed class PropagationResult
{
    public bool IsSuccess => Error is null;
    public PropagationError? Error { get; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IterationLimitCause? IterationLimitCause { get; }
    public CartesianState? State { get; }
    public PropagationDiagnostics? Diagnostics { get; }
    public PropagationReplay? Replay { get; }

    private PropagationResult(PropagationError error, IterationLimitCause? cause) => (Error, IterationLimitCause) = (error, cause);

    private PropagationResult(CartesianState state, PropagationDiagnostics diagnostics, PropagationReplay replay)
        => (State, Diagnostics, Replay) = (state, diagnostics, replay);

    internal static PropagationResult Failure(PropagationError error, IterationLimitCause? cause = null) => new(error, cause);
    internal static PropagationResult Success(CartesianState state, PropagationDiagnostics diagnostics, PropagationReplay replay)
        => new(state, diagnostics, replay);
}
