extern alias released;
global using Vector3d = released::SpiceNet.Core.Vector3d;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using SpiceNet.Core;
using ReleasedKernel = released::SpiceNet.Core.SpkKernel;

string? oracleFile = null, oracleSha256 = null;
if (args is ["--formal-oracle", var kernel, var manifest, var oracle, var sha256, var outputPath])
{
    (oracleFile, oracleSha256) = (oracle, sha256);
    args = [kernel, manifest, outputPath];
}
if (args is not [var kernelFile, var sourceManifest, var outputFile])
    throw new ArgumentException("Usage: SpkCandidate.dll KERNEL sources.json NEW-RESULT.json or " +
        "SpkCandidate.dll --formal-oracle KERNEL sources.json ORACLE.bin EXPECTED-SHA256 NEW-RESULT.json");
if (File.Exists(outputFile)) throw new IOException($"Output already exists: {outputFile}");
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const int epochs = 10_000, chunkWidth = 64, repetitions = 3;
const string digest = "C1C7FEEAB882263FC493A9D5A5B2DDD71B54826CDF65D8D17A76126B260A49F2";
var bytes = File.ReadAllBytes(kernelFile);
var reference = ReleasedKernel.Open(bytes);
var control = SpkKernel.Open(bytes);
var candidate = SpkKernel.Open(bytes);
candidate.CandidateB = true;
var sources = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(sourceManifest))!;
using (var file = File.OpenRead(typeof(ReleasedKernel).Assembly.Location))
    if (sources["SPICE.NET.Core.dll"] != Convert.ToHexStringLower(SHA256.HashData(file)))
        throw new InvalidDataException("The loaded Release Core DLL differs from the build manifest.");
if (reference.Sha256 != digest || candidate.Sha256 != digest || control.Sha256 != digest)
    throw new InvalidDataException("The formal cohort requires the pinned DE440s kernel.");

SpkState Released(int target, int observer, int frame, double et)
{
    var state = reference.Evaluate(target, observer, frame, et);
    return new(state.PositionKm, state.VelocityKmPerSecond);
}

var golden = Run(Released, 0);
var controlGate = OrbitalAgreement.CompareBits(golden, Run(control.Evaluate, 0));
Require(controlGate);
var direct = Run(candidate.Evaluate, 0);
if (oracleFile is not null)
    return FormalOracle.Compare(oracleFile, oracleSha256!, outputFile, digest, sources, golden, direct, epochs);
var precision = OrbitalAgreement.ComparePrecision(golden, direct);
object? firstWorst = null;
for (int row = 0; row < golden.Length && firstWorst == null; row++)
{
    var referenceComponents = FormalOracle.Components(golden[row]);
    var alternative = FormalOracle.Components(direct[row]);
    for (int k = 0; k < 6; k++)
        if (OrbitalAgreement.Digits(referenceComponents[k], alternative[k]) == precision.MinimumDigits)
        {
            firstWorst = new { row, target = row % 2 == 0 ? 301 : 399, observer = row % 2 == 0 ? 399 : 301,
                et = (row / 2) * 3600d, component = new[] { "x", "y", "z", "vx", "vy", "vz" }[k],
                meridian = referenceComponents[k], candidate = alternative[k] };
            break;
        }
}

var rows = new List<object>();
foreach (int workers in new[] { 0, 1, 2, 4, 40 })
{
    // Full untimed warmup per implementation in each mode; interleave the measured order.
    Require(OrbitalAgreement.CompareBits(golden, Run(Released, workers)));
    var gate = OrbitalAgreement.CompareBits(direct, Run(candidate.Evaluate, workers));
    Require(gate);
    double[] meridianTimes = new double[repetitions], candidateTimes = new double[repetitions];
    for (int repetition = 0; repetition < repetitions; repetition++)
    {
        void Measure(Func<int, int, int, double, SpkState> evaluator, ImmutableArray<SpkState> expected, double[] times)
        {
            long start = Stopwatch.GetTimestamp();
            var result = Run(evaluator, workers);
            times[repetition] = Stopwatch.GetElapsedTime(start).TotalSeconds;
            Require(OrbitalAgreement.CompareBits(expected, result));
        }
        if (repetition % 2 == 0)
        {
            Measure(Released, golden, meridianTimes);
            Measure(candidate.Evaluate, direct, candidateTimes);
        }
        else
        {
            Measure(candidate.Evaluate, direct, candidateTimes);
            Measure(Released, golden, meridianTimes);
        }
    }
    double baseline = golden.Length / meridianTimes.Order().ElementAt(repetitions / 2);
    double alternative = golden.Length / candidateTimes.Order().ElementAt(repetitions / 2);
    rows.Add(new { mode = workers == 0 ? "direct" : "chunked", workers = Math.Max(1, workers),
        bitGate = gate, meridianSeconds = meridianTimes, candidateSeconds = candidateTimes,
        meridianEvaluationsPerSecond = baseline, candidateEvaluationsPerSecond = alternative, ratio = alternative / baseline });
    Console.WriteLine($"workers {workers,2}: {baseline:F0} vs {alternative:F0} eval/s (ratio {alternative / baseline:F3})");
}

var report = new { schema = "spicenet.spk-candidate-b.v1", kernelSha256 = digest, sources,
    utc = DateTimeOffset.UtcNow, runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(), logicalProcessors = Environment.ProcessorCount,
    cpu = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), stopwatchFrequency = Stopwatch.Frequency,
    epochs, epochStepEtSeconds = 3600, firstEt = 0, orderedPairs = new[] { "301 relative to 399", "399 relative to 301" },
    frame = 1, states = epochs * 2, termsPerBlock = SpkKernel.TermsPerBlock, queryChunkWidth = chunkWidth,
    repetitions, warmupsPerMode = 1, controlGate, precision, firstWorst, rows };
using (var output = new FileStream(outputFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    JsonSerializer.Serialize(output, report, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
Console.WriteLine($"precision min/p01/p50 {precision.MinimumDigits}/{precision.P01Digits}/{precision.MedianDigits}; bit gates passed");
return 0;

static ImmutableArray<SpkState> Run(Func<int, int, int, double, SpkState> evaluator, int workers)
{
    var states = new SpkState[epochs * 2];
    void Chunk(int chunk)
    {
        int end = Math.Min(states.Length, (chunk + 1) * chunkWidth);
        for (int row = chunk * chunkWidth; row < end; row++)
        {
            bool moon = row % 2 == 0;
            states[row] = evaluator(moon ? 301 : 399, moon ? 399 : 301, 1, (row / 2) * 3600d);
        }
    }
    int chunks = (states.Length + chunkWidth - 1) / chunkWidth;
    if (workers == 0)
        for (int chunk = 0; chunk < chunks; chunk++) Chunk(chunk);
    else
        Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = workers }, Chunk);
    return ImmutableCollectionsMarshal.AsImmutableArray(states);
}

static void Require(StateBitGate gate)
{
    if (!gate.Passed) throw new InvalidDataException($"Bitwise gate failed: {gate}.");
}
