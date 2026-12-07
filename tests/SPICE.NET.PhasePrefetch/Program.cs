extern alias released;

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text.Json;
using SpiceNet.Core;
using Product = released::SpiceNet.Core;

if (args.Length is not (2 or 3) || (args.Length == 3 && args[2] != "--smoke"))
    throw new ArgumentException("Usage: SPICE.NET.PhasePrefetch.dll de440s.bsp NEW-RESULT.json [--smoke]");
var output = Path.GetFullPath(args[1]);
if (File.Exists(output)) throw new IOException($"Output already exists: {output}");
PrefetchChecks.Run();
if (!Sse.IsSupported) throw new PlatformNotSupportedException("The candidate requires hardware support for SSE Prefetch0.");
bool smoke = args.Length == 3;
int warmups = smoke ? 1 : 3, repetitions = smoke ? 2 : 101;
const int width = 32, lookahead = 2;
const string priorStateSha256 = "764C25B876CED40DBEC8F64102280C6E0EC4293F8F302E9C9F33343CC0FDF5E6";
int appliedSpkStateLimit = SpkBatchPolicy.Capture().MaxStates;
var workload = new De440sWorkload(args[0]);
var conditions = workload.Conditions(warmups, repetitions, width);
var indices = Enumerable.Range(0, workload.StateCount).ToImmutableArray();
var product = Product.SpkKernel.Open(File.ReadAllBytes(args[0]));
if (product.Sha256 != De440sWorkload.AssetSha256) throw new InvalidDataException("Release kernel SHA-256 changed.");
var productQueries = workload.Queries.Select(q => new Product.SpkQuery(q.TargetNaifId, q.ObserverNaifId, q.FrameNaifId, q.Et)).ToImmutableArray();
var productOptions = new Product.OrbitalEngineOptions(Product.OrbitalEngine.Meridian, Product.OrbitalDispatch.Direct, 1, width);
var productCapture = ReleasedMeridian();
var reference = ToLocal(productCapture);
var referenceGate = Agreement(reference);
var baseline = new Series(repetitions);
var modes = new List<Comparison>();
ImmutableArray<SpkState> directControl = default, directCandidate = default;
foreach (int degree in new[] { 0, 1, 2, 4, 40 })
{
    var options = new OrbitalEngineOptions(OrbitalEngine.Geodesic, degree == 0 ? OrbitalDispatch.Direct : OrbitalDispatch.Chunked,
        Math.Max(1, degree), width);
    var control = IndexedRunner(options, hint: false);
    var candidate = IndexedRunner(options, hint: true);
    var a = control();
    var b = candidate();
    if (options.Dispatch == OrbitalDispatch.Direct) (directControl, directCandidate) = (a, b);
    modes.Add(new(options, control, candidate, new(repetitions), new(repetitions), Agreement(a), Agreement(b),
        OrbitalAgreement.CompareBits(directControl, a), OrbitalAgreement.CompareBits(directCandidate, b)));
}

bool gatesPassed = referenceGate.Passed && referenceGate.StateSha256 == priorStateSha256 &&
    modes.All(m => m.ControlAgreement.Passed && m.CandidateAgreement.Passed &&
        m.ControlVsDirect.Passed && m.CandidateVsDirect.Passed);
GateFailure? changedBatch = null;
if (gatesPassed)
{
    try
    {
        for (int i = 0; i < warmups + repetitions; i++)
            baseline.Sample(ReleasedMeridian, CheckReleased, i >= warmups, "Meridian Direct", i);
        foreach (var mode in modes)
        {
            for (int phase = 0; phase < 2; phase++)
            {
                bool measured = phase == 1;
                int count = measured ? repetitions : warmups;
                for (int i = 0; i < count; i++)
                {
                    void Control() => mode.Control.Sample(mode.RunControl, CheckIndexed, measured, $"{mode.Label} control", i);
                    void Candidate() => mode.Candidate.Sample(mode.RunCandidate, CheckIndexed, measured, $"{mode.Label} candidate", i);
                    if (i % 2 == 0) { Control(); Candidate(); }
                    else { Candidate(); Control(); }
                }
            }
        }
    }
    catch (GateFailure error) { changedBatch = error; }
}

bool passed = gatesPassed && changedBatch is null;
var result = new
{
    schema = "spicenet.phase-prefetch.v1", mode = smoke ? "smoke" : "formal", passed, conditions,
    candidate = new { lookaheadRows = lookahead, lookaheadEpochs = 1, chunkSize = width, ssePrefetch0Supported = Sse.IsSupported,
        hintQueriesPerBatch = indices.Count(i => HasLookahead(i)),
        schedule = "Both variants use the same fixed-width index scheduler. Only the first row of each bidirectional epoch pair hints the next pair's target and observer records, once per pair, when the next pair is in the same chunk. Each current row calls unmodified SpkKernel.Evaluate. The future record lookup and both hardware hints are timed." },
    protocol = new { order = "Timed released Meridian Direct series first, then fixed route order. Per route A=hint off, B=hint on. Warmups and measurements each restart AB/BA alternation with AB.",
        baseline = "Released SPICE.NET.Core.dll SpkKernel.EvaluateBatch; the indexed variants use the same product source linked into the runner.",
        timing = "Elapsed ticks and process-wide GC allocations per batch. Output checks occur after both counters stop. Reported throughput is total states divided by total elapsed seconds. Batch latency percentiles use nearest rank.",
        hardwareTrafficMeasured = false, hardwareMemoryBandwidthBytesPerSecond = (double?)null,
        logicalTraffic = "68 logical bytes per state: three input IDs, an ET, and six output components. Physical memory traffic and cache misses are unmeasured.",
        stateHashEncoding = "SHA-256 of binary64 little-endian x,y,z,vx,vy,vz in formal input row order.",
        precision = "Minimum, nearest-rank P01 and median across all six components. Minimum 9 digits required, 12 targeted. Exact finite equality is capped at 17. Bit gates distinguish signed zeros and reject every nonfinite value.",
        appliedSpkStateLimit, limitCheck = "The initial host limit was checked against actual provenance on every Release Meridian, indexed control and indexed candidate batch." },
    stage1 = new { referenceAgainstPriorRun = referenceGate.StateSha256 == priorStateSha256, priorStateSha256,
        reference = referenceGate, routes = modes.Select(m => new { m.Label, m.ControlVsDirect, m.CandidateVsDirect }) },
    stage2 = new { passed, changedBatch = changedBatch is null ? null :
            new { changedBatch.Route, changedBatch.Measured, changedBatch.Iteration, changedBatch.Gate },
        baseline = baseline.Summary(workload.StateCount),
        comparisons = modes.Select(m => new { m.Label, dispatch = m.Options.Dispatch.ToString(), degree = m.Options.MaxDegreeOfParallelism,
            m.ControlAgreement, m.CandidateAgreement, control = m.Control.Summary(workload.StateCount),
            candidate = m.Candidate.Summary(workload.StateCount),
            throughputRatioCandidateOverControl = passed ? m.Candidate.Throughput(workload.StateCount) / m.Control.Throughput(workload.StateCount) : (double?)null,
            throughputRatioCandidateOverMeridian = passed ? m.Candidate.Throughput(workload.StateCount) / baseline.Throughput(workload.StateCount) : (double?)null }) }
};
using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    JsonSerializer.Serialize(file, result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
return passed ? 0 : 1;

ImmutableArray<Product.SpkState> ReleasedMeridian()
{
    var batch = product.EvaluateBatch(productQueries, productOptions);
    if (!batch.IsSuccess || batch.FallbackCount != 0) throw new InvalidDataException("Release Meridian batch failed.");
    VerifyAppliedLimit(batch.Provenance.AppliedSpkStateLimit);
    return batch.Outputs;
}

void VerifyAppliedLimit(int? actual)
{
    if (actual != appliedSpkStateLimit)
        throw new InvalidDataException($"SPK batch reports applied limit {actual}; expected initial host limit {appliedSpkStateLimit}.");
}

static ImmutableArray<SpkState> ToLocal(ImmutableArray<Product.SpkState> states) =>
    states.Select(s => new SpkState(s.PositionKm, s.VelocityKmPerSecond)).ToImmutableArray();

StateBitGate? CheckReleased(ImmutableArray<Product.SpkState> states)
{
    // These are the same released value type on both sides. Recompute a component diagnostic if the bytes differ.
    if (MemoryMarshal.AsBytes(states.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(productCapture.AsSpan()))) return null;
    return CheckIndexed(ToLocal(states));
}

StateBitGate? CheckIndexed(ImmutableArray<SpkState> states)
{
    var gate = OrbitalAgreement.CompareBits(reference, states);
    return gate.Passed ? null : gate;
}

CaptureAgreement Agreement(ImmutableArray<SpkState> states)
{
    var bits = OrbitalAgreement.CompareBits(reference, states);
    var precision = bits.NonfiniteComponents == 0 ? OrbitalAgreement.ComparePrecision(reference, states) : null;
    return new(bits, precision, HashState(states));
}

bool HasLookahead(int index) => index % 2 == 0 && index % width < width - lookahead && index + lookahead < workload.StateCount;

Func<ImmutableArray<SpkState>> IndexedRunner(OrbitalEngineOptions options, bool hint)
{
    var queries = workload.Queries;
    var kernel = workload.Kernel;
    SpkState EvaluateIndex(int index)
    {
        if (hint && HasLookahead(index)) kernel.Prefetch(in queries.ItemRef(index + lookahead));
        ref readonly var q = ref queries.ItemRef(index);
        return kernel.Evaluate(q.TargetNaifId, q.ObserverNaifId, q.FrameNaifId, q.Et);
    }
    Func<int, SpkState> callback = EvaluateIndex;
    return () =>
    {
        var policy = SpkBatchPolicy.Capture();
        if (policy.CheckStateCount(indices.Length) is { } error) throw error;
        var batch = OrbitalBatchEngine.EvaluateWithProvenance(indices, callback, options, default, null, null, policy.MaxStates);
        if (!batch.IsSuccess || batch.FallbackCount != 0) throw new InvalidDataException("Indexed batch failed.");
        VerifyAppliedLimit(batch.Provenance.AppliedSpkStateLimit);
        return batch.Outputs;
    };
}

static string HashState(ImmutableArray<SpkState> states)
{
    var bytes = new byte[checked(states.Length * 6 * sizeof(double))];
    int offset = 0;
    foreach (var s in states) { Write(s.PositionKm); Write(s.VelocityKmPerSecond); }
    return Convert.ToHexString(SHA256.HashData(bytes));

    void Write(Vector3d v)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset), v.X);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset + 8), v.Y);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset + 16), v.Z);
        offset += 24;
    }
}

internal sealed record CaptureAgreement(StateBitGate Bits, StatePrecision? Precision, string StateSha256)
{
    public bool Passed => Bits.Passed && Precision is { MeetsMinimumNine: true };
}

internal sealed record Comparison(OrbitalEngineOptions Options, Func<ImmutableArray<SpkState>> RunControl,
    Func<ImmutableArray<SpkState>> RunCandidate, Series Control, Series Candidate,
    CaptureAgreement ControlAgreement, CaptureAgreement CandidateAgreement, StateBitGate ControlVsDirect, StateBitGate CandidateVsDirect)
{
    public string Label => $"{Options.Dispatch}/{Options.MaxDegreeOfParallelism}";
}

internal sealed class GateFailure(string route, bool measured, int iteration, StateBitGate gate) : Exception
{
    public string Route => route;
    public bool Measured => measured;
    public int Iteration => iteration;
    public StateBitGate Gate => gate;
}

internal sealed class Series(int repetitions)
{
    private readonly List<long> ticks = new(repetitions), allocated = new(repetitions);

    internal void Sample<T>(Func<T> evaluate, Func<T, StateBitGate?> check, bool measured, string route, int iteration)
    {
        long before = GC.GetTotalAllocatedBytes(precise: true);
        long start = Stopwatch.GetTimestamp();
        var states = evaluate();
        long elapsed = Stopwatch.GetTimestamp() - start;
        long bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
        if (elapsed <= 0 || bytes < 0) throw new InvalidDataException("Unexpected elapsed time or allocation count.");
        if (measured) { ticks.Add(elapsed); allocated.Add(bytes); }
        if (check(states) is { } gate) throw new GateFailure(route, measured, iteration + 1, gate);
    }

    internal double Throughput(int count) => (double)count * ticks.Count * Stopwatch.Frequency / ticks.Sum(t => (double)t);

    internal object Summary(int count)
    {
        var sorted = ticks.Order().ToArray();
        double? ThroughputOrNull() => sorted.Length == 0 ? null : Throughput(count);
        double? Milliseconds(int percentile) => sorted.Length == 0 ? null :
            sorted[(percentile * sorted.Length + 99) / 100 - 1] * (1000d / Stopwatch.Frequency);
        var throughput = ThroughputOrNull();
        return new { measuredBatches = ticks.Count, throughputStatesPerSecond = throughput,
            batchLatencyP50Milliseconds = Milliseconds(50), batchLatencyP99Milliseconds = Milliseconds(99),
            totalProcessGcAllocatedBytes = allocated.Sum(), meanProcessGcAllocatedBytesPerBatch = allocated.Count == 0 ? (double?)null : allocated.Average(),
            logicalInputReadAndStateWriteBytesPerSecond = throughput * De440sWorkload.LogicalPayloadBytesPerState,
            elapsedTicks = ticks, processGcAllocatedBytes = allocated };
    }
}
