using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpiceNet.Core;
using SpiceNet.Cspice;

internal static class Program
{
    private const string OracleSha256 = "73A1B781419F8C8B280BE1B24FBD32E309DCEF52421E876F65C664C8D1C1AF20";
    private const int ChunkSize = 32;

    private sealed record Pair(string Reference, string Evaluated, StateBitGate Bits, FormalOracle.Comparison Accuracy);

    internal static int Main(string[] args)
    {
        if (args.Length != 4)
        {
            Console.Error.WriteLine("Usage: ThreeEngineValidation <de440s.bsp> <CSPICE shared library> <formal reference.bin> <new report.json>");
            return 2;
        }
        var workload = new De440sWorkload(args[0]);
        var reference = FormalOracle.ReadStates(args[2], OracleSha256, De440sWorkload.EpochCount, out var oracleDigest);
        var libraryPath = Path.GetFullPath(args[1]);
        string librarySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(libraryPath)));
        var provider = new CspiceSpkProvider(libraryPath);
        var states = new Dictionary<OrbitalEngine, ImmutableArray<SpkState>>();
        var routes = new List<OrbitalBatchProvenance>();
        var repeatGates = new Dictionary<OrbitalEngine, StateBitGate>();
        foreach (var engine in new[] { OrbitalEngine.Meridian, OrbitalEngine.Geodesic, OrbitalEngine.Cspice })
        {
            var options = new OrbitalEngineOptions(engine, OrbitalDispatch.Direct, 1, ChunkSize);
            var first = Run(options);
            var second = Run(options);
            states.Add(engine, first.Outputs);
            routes.Add(first.Provenance);
            repeatGates.Add(engine, OrbitalAgreement.CompareBits(first.Outputs, second.Outputs));
        }
        var chunked = Run(new(OrbitalEngine.Geodesic, OrbitalDispatch.Chunked, 4, ChunkSize));
        var chunkedGate = OrbitalAgreement.CompareBits(states[OrbitalEngine.Geodesic], chunked.Outputs);

        var meridian = states[OrbitalEngine.Meridian];
        var geodesic = states[OrbitalEngine.Geodesic];
        var cspice = states[OrbitalEngine.Cspice];
        Pair[] pairwise =
        [
            Compare("Meridian", meridian, "Geodesic", geodesic),
            Compare("Cspice", cspice, "Meridian", meridian),
            Compare("Cspice", cspice, "Geodesic", geodesic)
        ];
        var versusOracle = states.Select(entry => Compare("PinnedCspiceN0067", reference,
            entry.Key.ToString(), entry.Value)).ToArray();
        bool passed = repeatGates.Values.All(gate => gate.Passed) && chunkedGate.Passed &&
            pairwise.Concat(versusOracle).All(pair => pair.Accuracy.Precision.MeetsMinimumNine);
        var report = new
        {
            schema = "spicenet.three-engine-accuracy.v1", passed, minimumRequiredDigits = 9, targetDigits = 12,
            conditions = workload.Conditions(warmup: 0, repetitions: 2, chunkSize: ChunkSize),
            oracle = new { toolkitVersion = "CSPICE_N0067", generator = "SpiceyPy 8.4.0 spkgeo",
                sha256 = oracleDigest, bytes = reference.Length * 6 * sizeof(double) },
            adapterAssemblySha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(CspiceSpkProvider).Assembly.Location))),
            librarySha256, routes, repeatGates, geodesicFourWorkerRoute = chunked.Provenance,
            geodesicFourWorkerGate = chunkedGate, pairwise, versusOracle
        };
        using var output = new FileStream(args[3], FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(output, report, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true, Converters = { new JsonStringEnumConverter() }
        });
        foreach (Pair pair in pairwise.Concat(versusOracle))
            Console.WriteLine($"{pair.Reference} / {pair.Evaluated}: minimum {pair.Accuracy.Precision.MinimumDigits}, " +
                $"P01 {pair.Accuracy.Precision.P01Digits}, median {pair.Accuracy.Precision.MedianDigits}, " +
                $"{pair.Bits.DifferentComponents} differing components.");
        return passed ? 0 : 1;

        OrbitalBatchResult<SpkState> Run(OrbitalEngineOptions options)
        {
            var result = workload.Kernel.EvaluateBatch(workload.Queries, options, provider, CancellationToken.None);
            if (!result.IsSuccess || result.FallbackCount != 0 || result.Provenance.Options != options ||
                result.Outputs.Length != workload.StateCount)
                throw new InvalidDataException($"Incomplete request or unexpected route: {options}.");
            var native = result.Provenance.Cspice;
            if (options.Engine == OrbitalEngine.Cspice
                ? native?.ToolkitVersion != "CSPICE_N0067" || native.LibrarySha256 != librarySha256
                : native is not null)
                throw new InvalidDataException($"CSPICE provenance mismatch: {options}.");
            return result;
        }
    }

    private static Pair Compare(string referenceName, ImmutableArray<SpkState> reference,
        string evaluatedName, ImmutableArray<SpkState> evaluated) =>
        new(referenceName, evaluatedName, OrbitalAgreement.CompareBits(reference, evaluated),
            FormalOracle.Measure(reference, evaluated));
}
