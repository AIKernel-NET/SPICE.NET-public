using System.Collections.Immutable;

namespace SpiceNet.Core;

public sealed record CspiceOrbitQuery(EllipticElements Elements, double TargetTdbSeconds, double Mu);
public sealed record CspiceOrbitEvaluation(ImmutableArray<CartesianState> States, CspiceIdentity Identity);

/// <summary>Host-supplied conics_c evaluations, in J2000 km and km/s, in request order.</summary>
public interface ICspiceOrbitProvider
{
    /// <summary>Verify the library without executing native code. Return a provider restricted to the
    /// verified bytes on every evaluation, or null if the pin differs or pinning is unsupported.</summary>
    ICspiceOrbitProvider? BindOrbitReplay(CspiceIdentity expected) => null;

    CspiceOrbitEvaluation EvaluateOrbits(ImmutableArray<CspiceOrbitQuery> queries, CancellationToken cancellationToken);
}

public static partial class TwoBodyBatch
{
    public const string CspiceAlgorithmVersion = "cspice-conics-elliptic-checked/1";

    /// <summary>Evaluate a named engine with the same gravity, work limits and error budgets as the scalar API.</summary>
    public static TwoBodyBatchResult Propagate(ImmutableArray<TwoBodyBatchRequest> requests, TwoBodyBatchOptions limits,
        OrbitalEngineOptions route, ICspiceOrbitProvider? cspice = null, CancellationToken cancellationToken = default)
    {
        if (limits is null || limits.MaxObjects < 1 || route is null || !route.IsValid() ||
            route.MaxDegreeOfParallelism != limits.MaxDegreeOfParallelism)
            return new(limits, TwoBodyBatchError.InvalidOptions);
        if (requests.IsDefault) return new(limits, TwoBodyBatchError.MissingSnapshot);
        if (requests.Length > limits.MaxObjects) return new(limits, TwoBodyBatchError.ObjectLimitExceeded);
        if (route.Engine != OrbitalEngine.Cspice)
        {
            var batch = OrbitalBatchEngine.Evaluate(requests, VerifyInput, route, cancellationToken);
            return Complete(batch.Outputs, limits, batch.Provenance);
        }
        if (cspice is null) throw new SpkException("CspiceProviderUnavailable", "Select an installed CSPICE adapter.");
        var references = new PropagationResult[requests.Length];
        var earlierReferences = new IEnumerable<PropagationResult>?[requests.Length];
        var queries = ImmutableArray.CreateBuilder<CspiceOrbitQuery>(requests.Length);
        for (int i = 0; i < requests.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = requests[i];
            var reference = request is null ? PropagationResult.Failure(PropagationError.InvalidInput)
                : TwoBodyPropagator.Propagate(request.Elements, request.TargetTdbSeconds, request.Gravity,
                    request.Settings, reserveComparisonMargin: true, out earlierReferences[i]);
            if (!reference.IsSuccess) return new(limits, TwoBodyBatchError.ObjectFailed, i, reference);
            references[i] = reference;
            queries.Add(new(request!.Elements, request.TargetTdbSeconds, request.Gravity.Km3PerSecond2));
        }
        cancellationToken.ThrowIfCancellationRequested();
        var native = cspice.EvaluateOrbits(queries.MoveToImmutable(), cancellationToken);
        if (native?.Identity is not { IsValid: true } || native.States.IsDefault ||
            native.States.Length != requests.Length)
            throw new SpkException("InvalidCspiceResult", "Incomplete native orbit states or library identity.");
        cancellationToken.ThrowIfCancellationRequested();
        for (int i = 0; i < requests.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = native.States[i];
            if (state is null) throw new SpkException("InvalidCspiceResult", "Missing native orbit state.");
            var accepted = CheckConic(requests[i], references[i], state, native.Identity);
            if (!accepted.IsSuccess && earlierReferences[i] is { } alternatives)
            {
                // The same native state must remain acceptable if a smaller solver budget already certified it.
                foreach (var reference in alternatives)
                {
                    var retry = CheckConic(requests[i], reference, state, native.Identity);
                    if (!retry.IsSuccess) continue;
                    accepted = retry;
                    break;
                }
            }
            if (!accepted.IsSuccess) return new(limits, TwoBodyBatchError.ObjectFailed, i, accepted);
            references[i] = accepted;
        }
        return new(limits, references)
        {
            Provenance = OrbitalBatchProvenance.Capture(route, requests.Length, null, native.Identity)
        };
    }

    private static PropagationResult VerifyInput(TwoBodyBatchRequest request) => request is null
        ? PropagationResult.Failure(PropagationError.InvalidInput)
        : TwoBodyPropagator.Propagate(request.Elements, request.TargetTdbSeconds, request.Gravity, request.Settings);

    private static TwoBodyBatchResult Complete(ImmutableArray<PropagationResult> values,
        TwoBodyBatchOptions options, OrbitalBatchProvenance provenance)
    {
        for (int i = 0; i < values.Length; i++)
            if (!values[i].IsSuccess) return new(options, TwoBodyBatchError.ObjectFailed, i, values[i]);
        return new(options, values) { Provenance = provenance };
    }

    private static PropagationResult CheckConic(TwoBodyBatchRequest request, PropagationResult reference,
        CartesianState native, CspiceIdentity identity)
    {
        if (!TwoBodyPropagator.HasRepresentableMagnitude(native.PositionKm) ||
            !TwoBodyPropagator.HasRepresentableMagnitude(native.VelocityKmPerSecond))
            return PropagationResult.Failure(PropagationError.NumericalRange);
        // The reference solver supplies a posteriori diagnostics; only conics_c supplies the output state.
        var diagnostics = Estimate(reference, native, request.Elements);
        if (!double.IsFinite(diagnostics.EstimatedPositionErrorKm) ||
            !double.IsFinite(diagnostics.EstimatedVelocityErrorKmPerSecond) ||
            !double.IsFinite(diagnostics.EstimatedAnomalyErrorRad))
            return PropagationResult.Failure(PropagationError.NumericalRange);
        if (diagnostics.EstimatedAnomalyErrorRad > request.Settings.AnomalyToleranceRad)
            return PropagationResult.Failure(PropagationError.UnattainableTolerance);
        if (diagnostics.EstimatedPositionErrorKm > request.Settings.MaxEstimatedPositionErrorKm ||
            diagnostics.EstimatedVelocityErrorKmPerSecond > request.Settings.MaxEstimatedVelocityErrorKmPerSecond)
            return PropagationResult.Failure(PropagationError.ErrorBudgetExceeded);
        return PropagationResult.Success(native, diagnostics, reference.Replay! with
        {
            AlgorithmVersion = CspiceAlgorithmVersion, Cspice = identity
        });
    }

    private static PropagationDiagnostics Estimate(PropagationResult reference, CartesianState native, EllipticElements e)
    {
        var expected = reference.State!;
        var diagnostics = reference.Diagnostics!;
        double dr = Distance(expected.PositionKm, native.PositionKm);
        double dv = Distance(expected.VelocityKmPerSecond, native.VelocityKmPerSecond);
        double minorAxis = e.SemiMajorAxisKm * Math.Sqrt((1 - e.Eccentricity) * (1 + e.Eccentricity));
        // In the normalized orbital plane the reference is a unit vector. A positional displacement d
        // maps to a disk of radius at most d/b. Its maximum angular displacement is asin(d/b) for d/b<1.
        double ratio = dr / minorAxis;
        return diagnostics with
        {
            EstimatedAnomalyErrorRad = diagnostics.EstimatedAnomalyErrorRad + (ratio < 1 ? Math.Asin(ratio) : Math.PI),
            EstimatedPositionErrorKm = diagnostics.EstimatedPositionErrorKm + dr,
            EstimatedVelocityErrorKmPerSecond = diagnostics.EstimatedVelocityErrorKmPerSecond + dv
        };
    }

    private static double Distance(Vector3d a, Vector3d b) =>
        double.Hypot(double.Hypot(a.X - b.X, a.Y - b.Y), a.Z - b.Z);
}
