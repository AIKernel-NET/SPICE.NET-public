using System.Collections.Immutable;
using System.Globalization;

namespace SpiceNet.Core;

public readonly record struct SpkQuery(int TargetNaifId, int ObserverNaifId, int FrameNaifId, double Et)
{
    public SpkCorrection Correction { get; init; }
}

/// <summary>Identity of the native library used for every state in an ABI batch.</summary>
public sealed record CspiceIdentity(string ToolkitVersion, string LibrarySha256)
{
    public const string SupportedToolkitVersion = "CSPICE_N0067";
    internal bool IsValid => ToolkitVersion == SupportedToolkitVersion &&
        LibrarySha256 is { Length: 64 } && LibrarySha256.All(Uri.IsHexDigit);
}

public sealed record CspiceSpkEvaluation(ImmutableArray<SpkState> States, CspiceIdentity Identity);

/// <summary>Optional host-supplied implementation of J2000 states against the read-only SPK snapshot.</summary>
public interface ICspiceSpkProvider
{
    /// <summary>Explicit opt-in for reception modes. Existing providers support geometric queries by default.</summary>
    bool SupportsCorrection(SpkCorrection correction) => correction == SpkCorrection.NONE;

    /// <summary>Verify the library without executing native code. Return a provider restricted to the
    /// verified bytes on every evaluation, or null if the pin differs or pinning is unsupported.</summary>
    ICspiceSpkProvider? BindSpkReplay(CspiceIdentity expected) => null;

    CspiceSpkEvaluation Evaluate(ReadOnlySpan<byte> kernel, string kernelSha256, ImmutableArray<SpkQuery> queries,
        CancellationToken cancellationToken);

    internal CspiceSpkEvaluation EvaluateValidated(ReadOnlySpan<byte> kernel, string kernelSha256,
        ImmutableArray<SpkQuery> queries, CancellationToken cancellationToken) =>
        Evaluate(kernel, kernelSha256, queries, cancellationToken);
}

public sealed class SpkBatchLimitException : InvalidOperationException
{
    internal SpkBatchLimitException(string code, string detail, long requested, int? limit) : base(detail)
        => (Code, Requested, Limit) = (code, requested, limit);

    public string Code { get; }
    public long Requested { get; }
    public int? Limit { get; }
}

/// <summary>Host limit on the number of output states in one SPK evaluation request.</summary>
public static class SpkBatchPolicy
{
    public const int DefaultMaxStates = 1_048_576;
    public const string Setting = "SPICENET_MAX_SPK_STATES";

    public static SpkBatchLimitException? CheckStateCount(long requested) => Capture().CheckStateCount(requested);

    // Reading the host setting is separate from reporting an invalid value. Route validation takes precedence.
    internal static Snapshot Capture()
    {
        string? setting = Environment.GetEnvironmentVariable(Setting);
        if (setting is null) return new(DefaultMaxStates);
        return int.TryParse(setting, NumberStyles.None, CultureInfo.InvariantCulture, out int limit) && limit > 0
            ? new(limit) : default;
    }

    internal readonly record struct Snapshot(int MaxStates)
    {
        internal SpkBatchLimitException? CheckStateCount(long requested)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(requested);
            if (MaxStates <= 0)
                return new("InvalidHostSpkStateLimit", $"{Setting} must be a positive Int32.", requested, null);
            return requested > MaxStates ? new("SpkStateLimitExceeded",
                FormattableString.Invariant($"requested={requested}, limit={MaxStates}"), requested, MaxStates) : null;
        }
    }
}

public sealed partial class SpkKernel
{
    /// <summary>Evaluate states in request order. Capture SPICENET_MAX_SPK_STATES once for the entire batch.</summary>
    public OrbitalBatchResult<SpkState> EvaluateBatch(ImmutableArray<SpkQuery> queries,
        OrbitalEngineOptions options, CancellationToken cancellationToken = default) =>
        EvaluateBatchWithPolicy(queries, options, SpkBatchPolicy.Capture(), cancellationToken);

    /// <summary>Use the supplied adapter only when the route selects CSPICE. An ABI failure never falls back.</summary>
    public OrbitalBatchResult<SpkState> EvaluateBatch(ImmutableArray<SpkQuery> queries,
        OrbitalEngineOptions options, ICspiceSpkProvider cspice, CancellationToken cancellationToken) =>
        EvaluateBatchWithPolicy(queries, options, SpkBatchPolicy.Capture(), cancellationToken, cspice);

    internal OrbitalBatchResult<SpkState> EvaluateBatchWithPolicy(ImmutableArray<SpkQuery> queries,
        OrbitalEngineOptions options, SpkBatchPolicy.Snapshot spkPolicy, CancellationToken cancellationToken = default,
        ICspiceSpkProvider? cspice = null, int? replaySchema = null)
    {
        if (queries.IsDefault) throw new ArgumentException("A populated query snapshot is required.", nameof(queries));
        ArgumentNullException.ThrowIfNull(options);
        if (options.Check() is { } invalid) throw invalid;
        if (spkPolicy.CheckStateCount(queries.Length) is { } error) throw error;
        if (options.Engine == OrbitalEngine.Cspice)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cspice is null)
                throw new SpkException("CspiceProviderUnavailable", "Select an installed CSPICE adapter.");
            var native = EvaluateNativeBatch(queries, cspice, cancellationToken, replaySchema);
            return new(OrbitalBatchProvenance.Capture(options, queries.Length, spkPolicy.MaxStates, native.Identity),
                native.States);
        }
        return OrbitalBatchEngine.EvaluateWithProvenance(queries, query =>
            EvaluateAt(query.TargetNaifId, query.ObserverNaifId, query.FrameNaifId, query.Et, query.Correction, replaySchema == 3), options, cancellationToken,
            checkCondition: null, evaluateGeodesic: null, appliedSpkStateLimit: spkPolicy.MaxStates);
    }

    internal CspiceSpkEvaluation EvaluateNativeBatch(ImmutableArray<SpkQuery> queries, ICspiceSpkProvider provider,
        CancellationToken token, int? replaySchema = null)
    {
        var identity = new NativeBatchIdentity();
        return EvaluateRange(queries);

        CspiceSpkEvaluation EvaluateRange(ImmutableArray<SpkQuery> rows)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                CheckNativeQueries(rows, token, provider, replaySchema, identity);
                var result = provider.EvaluateValidated(data, Sha256, rows, token);
                token.ThrowIfCancellationRequested();
                if (result?.Identity is not { IsValid: true } || result.States.IsDefault || result.States.Length != rows.Length)
                    throw new SpkException("InvalidCspiceResult", "The adapter returned incomplete states or library identity.");
                identity.Observe(result.Identity);
                foreach (var state in result.States) Checked(state);
                return result;
            }
            catch (SpkException error) when (rows.Length > 1 && IsQueryFailure(error.Code))
            {
                // A failed phase (including the final native call) does not identify the input row.
                // Inspect contiguous halves in input order. Only failures subdivide again.
                int middle = rows.Length / 2;
                EvaluateRange(rows[..middle]);
                EvaluateRange(rows[middle..]);
                throw; // A batch-only failure must never become a success.
            }
        }
    }

    private static bool IsQueryFailure(string code) => code is "InvalidQuery" or "InvalidSpkEpoch" or
        "UnsupportedSpkCorrection" or "UnsupportedSpkType" or "UnsupportedSpkFrame" or "InvalidSpk" or
        "OutsideSpkCoverage" or "IterationLimit" or "SpkNumericalRange" or "CspiceEvaluationFailed" or "CspiceNumericalRange";

    internal void CheckNativeQueries(ImmutableArray<SpkQuery> queries, CancellationToken cancellationToken,
        ICspiceSpkProvider? provider = null, int? replaySchema = null, NativeBatchIdentity? identity = null)
    {
        foreach (var query in queries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckSpkQuery(query.FrameNaifId, query.Correction);
            if (query.FrameNaifId != 1)
                throw new SpkException("InvalidQuery", "The CSPICE route requires frame 1 (J2000).");
            ValidateTime(query.Et);
            if (provider != null && query.Correction != SpkCorrection.NONE && !provider.SupportsCorrection(query.Correction))
                throw new SpkException("UnsupportedSpkCorrection", $"The provider does not support {CorrectionName(query.Correction)}.");
        }
        // Historical native archives bind their own N0067 and use its original type policy.
        if (replaySchema == 2) return;
        bool inspectGeometric = Segments.Any(s => s.Type is not (2 or 3));
        bool allJ2000 = Segments.All(s => s.Frame == 1);
        var corrected = new List<SpkQuery>();
        foreach (var query in queries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (query.Correction == SpkCorrection.NONE)
            {
                if (inspectGeometric) CheckNativePath(query.TargetNaifId, query.ObserverNaifId, query.Et);
            }
            else if (allJ2000)
                EvaluateAt(query.TargetNaifId, query.ObserverNaifId, 1, query.Et, query.Correction, replaySchema == 3);
            else if (query.TargetNaifId != query.ObserverNaifId)
                corrected.Add(query);
        }
        if (corrected.Count > 0)
            CheckNativeReception(corrected, provider, replaySchema == 3, cancellationToken, identity ?? new NativeBatchIdentity());
    }
}
