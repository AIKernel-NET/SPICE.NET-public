using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace SpiceNet.Core;

public sealed record TwoBodyBatchRequest(EllipticElements Elements, double TargetTdbSeconds,
    GravityAsset Gravity, SolverSettings Settings);

/// <summary>Caller-selected ceilings for a single batch, including work run on the caller's thread.</summary>
public sealed record TwoBodyBatchOptions(int MaxDegreeOfParallelism, int MaxObjects);

public enum TwoBodyBatchError
{
    InvalidOptions,
    MissingSnapshot,
    ObjectLimitExceeded,
    ObjectFailed
}

public sealed class TwoBodyBatchResult
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OrbitalBatchProvenance? Provenance { get; internal init; }
    public bool IsSuccess => Error is null;
    public TwoBodyBatchError? Error { get; }
    public int? FailedIndex { get; }
    public PropagationError? ObjectError { get; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IterationLimitCause? IterationLimitCause { get; }
    public TwoBodyBatchOptions? Options { get; }
    public ImmutableArray<PropagationResult> Results { get; }

    internal TwoBodyBatchResult(TwoBodyBatchOptions? options, TwoBodyBatchError error,
        int? failedIndex = null, PropagationResult? failedObject = null)
    {
        (Options, Error, FailedIndex) = (options, error, failedIndex);
        ObjectError = failedObject?.Error;
        IterationLimitCause = failedObject?.IterationLimitCause;
        Results = [];
    }

    internal TwoBodyBatchResult(TwoBodyBatchOptions options, PropagationResult[] results)
        : this(options, ImmutableCollectionsMarshal.AsImmutableArray(results)) { }

    internal TwoBodyBatchResult(TwoBodyBatchOptions options, ImmutableArray<PropagationResult> results)
    {
        Options = options;
        // The worker array is private and no worker can write it after Parallel.For joins.
        Results = results;
    }
}

/// <summary>Propagates independent objects. Successful states and replay records follow the input order.</summary>
public static partial class TwoBodyBatch
{
    public static TwoBodyBatchResult Propagate(ImmutableArray<TwoBodyBatchRequest> requests, TwoBodyBatchOptions options)
    {
        if (options is null || options.MaxDegreeOfParallelism <= 0 || options.MaxObjects <= 0)
            return new(options, TwoBodyBatchError.InvalidOptions);
        if (requests.IsDefault)
            return new(options, TwoBodyBatchError.MissingSnapshot);
        if (requests.Length > options.MaxObjects)
            return new(options, TwoBodyBatchError.ObjectLimitExceeded);

        var results = new PropagationResult[requests.Length];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism };
        Parallel.For(0, requests.Length, parallel, i =>
        {
            var request = requests[i];
            results[i] = request is null
                ? PropagationResult.Failure(PropagationError.InvalidInput)
                : TwoBodyPropagator.Propagate(request.Elements, request.TargetTdbSeconds, request.Gravity, request.Settings);
        });

        for (int i = 0; i < results.Length; i++)
        {
            if (!results[i].IsSuccess)
                return new(options, TwoBodyBatchError.ObjectFailed, i, results[i]);
        }
        return new(options, results);
    }
}
