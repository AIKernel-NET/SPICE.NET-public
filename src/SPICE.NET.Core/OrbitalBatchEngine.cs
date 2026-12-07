using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace SpiceNet.Core;

public enum OrbitalEngine { Meridian, Geodesic, Cspice }
public enum OrbitalDispatch { Direct, Chunked }
public enum OrbitalFailurePolicy { StrictFailClosed, FallbackToMeridian }

/// <summary>Logical chunk width is independent of the host worker budget. Direct uses a single worker.</summary>
public sealed record OrbitalEngineOptions(OrbitalEngine Engine, OrbitalDispatch Dispatch,
    int MaxDegreeOfParallelism, int ChunkSize, OrbitalFailurePolicy FailurePolicy = OrbitalFailurePolicy.StrictFailClosed)
{
    /// <summary>Validate the selected engine, dispatch, worker budget and failure policy together.</summary>
    public bool IsValid() => Check() is null;

    /// <summary>Describe an invalid route before applying a host limit or opening an asset.</summary>
    public OrbitalEngineOptionsException? Check()
    {
        if (!Enum.IsDefined(Engine) || !Enum.IsDefined(Dispatch) || !Enum.IsDefined(FailurePolicy))
            return Invalid("Use a defined engine, dispatch and failure policy.");
        if (ChunkSize < 1 || MaxDegreeOfParallelism < 1)
            return Invalid("Chunk size and worker limit must both be positive.");
        if (Engine == OrbitalEngine.Meridian && Dispatch == OrbitalDispatch.Chunked)
            return Invalid("Meridian requires Direct dispatch.", previouslyAccepted: true);
        if (Engine == OrbitalEngine.Cspice &&
            (Dispatch != OrbitalDispatch.Direct || FailurePolicy != OrbitalFailurePolicy.StrictFailClosed))
            return Invalid("Cspice requires Direct dispatch and StrictFailClosed.");
        if (Dispatch == OrbitalDispatch.Direct && MaxDegreeOfParallelism != 1)
            return Invalid("Direct dispatch requires a worker limit of one.", previouslyAccepted: true);
        return null;
    }

    private OrbitalEngineOptionsException Invalid(string reason, bool previouslyAccepted = false) => new(
        FormattableString.Invariant($"engine={Engine}, dispatch={Dispatch}, maxDegreeOfParallelism={MaxDegreeOfParallelism}, chunkSize={ChunkSize}, failurePolicy={FailurePolicy}. {reason}"),
        previouslyAccepted);
}

/// <summary>Shared diagnostic for an invalid engine/dispatch combination, including the supplied settings.</summary>
public sealed class OrbitalEngineOptionsException : ArgumentOutOfRangeException
{
    internal OrbitalEngineOptionsException(string detail, bool previouslyAccepted) : base("options", detail)
        => (Detail, AcceptedByPreviousRules) = (detail, previouslyAccepted);

    public string Code => "InvalidOptions";
    public string Detail { get; }
    public bool AcceptedByPreviousRules { get; }
}

/// <summary>Evidence reported by a named numerical validation gate. Residual and limit retain their binary64 values.</summary>
public sealed record OrbitalConditionViolation(string Condition, double Residual, double Limit);

/// <summary>The logical range, exact offending input, and first violation in that chunk.</summary>
public sealed record OrbitalChunkViolation(int ChunkId, int Start, int Length, int InputIndex, object? Input,
    OrbitalConditionViolation Violation);

/// <summary>Requested execution policy and the first numerical gate failure for each recomputed logical chunk.</summary>
public sealed record OrbitalBatchProvenance(OrbitalEngineOptions Options, int LogicalChunkCount,
    ImmutableArray<OrbitalChunkViolation> Fallbacks)
{
    // MVID identifies the compiled module even when the package version is unchanged.
    internal static Guid CurrentBuildId { get; } = typeof(OrbitalBatchProvenance).Module.ModuleVersionId;
    internal const int CurrentRouteVersion = 2;
    internal const int CspiceRouteVersion = 3;
    public Guid? BuildId { get; init; }
    public int? RouteValidationVersion { get; init; }
    public int FallbackCount => Fallbacks.Length;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? AppliedSpkStateLimit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CspiceIdentity? Cspice { get; init; }

    internal static OrbitalBatchProvenance Capture(OrbitalEngineOptions options, int length, int? spkLimit,
        CspiceIdentity? cspice = null) =>
        new(options, (int)(((long)length + options.ChunkSize - 1) / options.ChunkSize), [])
        {
            BuildId = CurrentBuildId, RouteValidationVersion = cspice is null ? CurrentRouteVersion : CspiceRouteVersion,
            AppliedSpkStateLimit = spkLimit, Cspice = cspice
        };

}

public sealed class OrbitalBatchResult<TOutput>
{
    public bool IsSuccess => ConditionViolation is null;
    public ImmutableArray<TOutput> Outputs { get; }
    public OrbitalChunkViolation? ConditionViolation { get; }
    public OrbitalBatchProvenance Provenance { get; }
    public int FallbackCount => Provenance.FallbackCount;

    internal OrbitalBatchResult(TOutput[] outputs, OrbitalBatchProvenance provenance,
        OrbitalChunkViolation? conditionViolation = null)
        => (Outputs, Provenance, ConditionViolation) = (ImmutableCollectionsMarshal.AsImmutableArray(outputs),
            provenance, conditionViolation);

    internal OrbitalBatchResult(OrbitalBatchProvenance provenance, ImmutableArray<TOutput> outputs)
        => (Outputs, Provenance) = (outputs, provenance);
}

/// <summary>Ordered batch evaluation of independent astronomical samples on a shared read-only input snapshot.</summary>
public static class OrbitalBatchEngine
{
    /// <remarks>Evaluators must be reentrant, use immutable input assets, and throw on input or I/O failure.
    /// Geodesic defaults to the canonical arithmetic for independent-sample dispatch. Its optional gate reports
    /// numerical conditions only. Failed chunks recompute with evaluateMeridian. Direct evaluation propagates the
    /// first exception it encounters. Across chunks an evaluator's cancellation precedes its ordinary failures;
    /// ties are resolved in logical chunk order. Caller cancellation alone is reported only if no callback threw.</remarks>
    public static OrbitalBatchResult<TOutput> Evaluate<TInput,TOutput>(ImmutableArray<TInput> inputs,
        Func<TInput,TOutput> evaluateMeridian, OrbitalEngineOptions options, CancellationToken cancellationToken = default,
        Func<TInput,TOutput,OrbitalConditionViolation?>? checkCondition = null,
        Func<TInput,TOutput>? evaluateGeodesic = null) =>
        EvaluateWithProvenance(inputs, evaluateMeridian, options, cancellationToken, checkCondition, evaluateGeodesic, null);

    internal static OrbitalBatchResult<TOutput> EvaluateWithProvenance<TInput,TOutput>(ImmutableArray<TInput> inputs,
        Func<TInput,TOutput> evaluateMeridian, OrbitalEngineOptions options, CancellationToken cancellationToken,
        Func<TInput,TOutput,OrbitalConditionViolation?>? checkCondition, Func<TInput,TOutput>? evaluateGeodesic,
        int? appliedSpkStateLimit)
    {
        ArgumentNullException.ThrowIfNull(evaluateMeridian);
        ArgumentNullException.ThrowIfNull(options);
        if (inputs.IsDefault) throw new ArgumentException("A populated input snapshot is required.", nameof(inputs));
        if (options.Check() is { } invalid) throw invalid;
        if (options.Engine == OrbitalEngine.Cspice)
            throw new SpkException("UnsupportedCspiceOperation", "Use the CSPICE provider for the selected calculation.");
        cancellationToken.ThrowIfCancellationRequested();
        var provenance = OrbitalBatchProvenance.Capture(options, inputs.Length, appliedSpkStateLimit);
        int chunks = provenance.LogicalChunkCount;
        var outputs = new TOutput[inputs.Length];
        if (options.Engine == OrbitalEngine.Meridian && options.Dispatch == OrbitalDispatch.Direct)
        {
            EvaluateRange(0, inputs.Length, 0, evaluateMeridian, null);
            cancellationToken.ThrowIfCancellationRequested();
            return new(outputs, provenance);
        }

        // The public PrimePhaseParallelSample pattern only schedules independent fixed input/output slices.
        // Both schedules use the same scalar arithmetic. No orbital phase formula is inferred from the sampler.
        var violations = options.Engine == OrbitalEngine.Geodesic && checkCondition is not null
            ? new OrbitalChunkViolation?[chunks] : null;
        var primary = options.Engine == OrbitalEngine.Geodesic ? evaluateGeodesic ?? evaluateMeridian : evaluateMeridian;
        if (options.Dispatch == OrbitalDispatch.Direct)
        {
            for (int chunk = 0; chunk < chunks; chunk++)
                if (!EvaluateChunk(chunk)) break;
        }
        else
        {
            var errors = new ExceptionDispatchInfo?[chunks];
            // A false return signals caller cancellation. Only exceptions from evaluation enter the fault slots.
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism };
            Parallel.For(0, chunks, parallel, (chunk, loop) =>
            {
                try
                {
                    if (!EvaluateChunk(chunk)) loop.Stop();
                }
                catch (Exception error)
                {
                    errors[chunk] = ExceptionDispatchInfo.Capture(error);
                    if (error is OperationCanceledException) loop.Stop();
                }
            });
            ExceptionDispatchInfo? firstFailure = null;
            foreach (var error in errors)
            {
                if (error?.SourceException is OperationCanceledException) error.Throw();
                firstFailure ??= error;
            }
            firstFailure?.Throw();
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (violations is null) return new(outputs, provenance);

        var fallbacks = ImmutableArray.CreateBuilder<OrbitalChunkViolation>();
        foreach (var violation in violations)
        {
            if (violation is null) continue;
            if (options.FailurePolicy == OrbitalFailurePolicy.StrictFailClosed)
                return new([], provenance, violation);
            if (!EvaluateRange(violation.Start, violation.Length, violation.ChunkId, evaluateMeridian, null)) break;
            fallbacks.Add(violation);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(outputs, provenance with { Fallbacks = fallbacks.ToImmutable() });

        bool EvaluateChunk(int chunk)
        {
            int start = chunk * options.ChunkSize;
            return EvaluateRange(start, Math.Min(options.ChunkSize, inputs.Length - start), chunk, primary, violations);
        }

        bool EvaluateRange(int start, int count, int chunk, Func<TInput,TOutput> evaluate, OrbitalChunkViolation?[]? checks)
        {
            var source = inputs.AsSpan(start, count);
            var destination = outputs.AsSpan(start, count);
            for (int offset = 0; offset < source.Length; offset++)
            {
                if (cancellationToken.IsCancellationRequested) return false;
                var value = evaluate(source[offset]);
                destination[offset] = value;
                if (checks is null || checks[chunk] is not null) continue;
                if (checkCondition!(source[offset], value) is not { } violation) continue;
                if (string.IsNullOrWhiteSpace(violation.Condition) || !double.IsFinite(violation.Limit) || violation.Limit < 0)
                    throw new ArgumentException("A numerical gate requires a named condition and a finite nonnegative limit.");
                checks[chunk] = new(chunk, start, count, start + offset, source[offset], violation);
            }
            return true;
        }
    }
}
