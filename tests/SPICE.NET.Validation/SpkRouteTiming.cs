using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using SpiceNet.Core;

internal static class SpkRouteTiming
{
    private const int Warmups = 3, Repetitions = 101;
    private const string StateSha256 = "764C25B876CED40DBEC8F64102280C6E0EC4293F8F302E9C9F33343CC0FDF5E6";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static int Run(string kernelPath, string baselineCore, string output, string phase)
    {
        if (phase is not ("profile" or "compare")) throw new ArgumentException("Use profile or compare.");
        if (File.Exists(output)) throw new IOException("Specify a new output file.");
        var baseline = LoadSide(kernelPath, baselineCore);
        byte[] reference = baseline.Capture();
        string digest = Convert.ToHexString(SHA256.HashData(reference));
        if (digest != StateSha256 || reference.Length != 960_000)
            throw new InvalidDataException("The previous Release differs from the formal state witness.");
        var candidate = phase == "profile" ? baseline : LoadSide(kernelPath, typeof(SpkKernel).Assembly.Location);
        if (!candidate.Capture().AsSpan().SequenceEqual(reference)) throw new InvalidDataException("Candidate state mismatch.");

        var rows = new List<object>();
        string[] routes = phase == "profile" ? ["scalar"] : ["Meridian", "Geodesic", "1", "2", "4", "40"];
        foreach (string route in routes)
        {
            string secondRoute = phase == "profile" ? "segments" : route;
            var before = new List<(long Ticks, long Allocated)>();
            var after = new List<(long Ticks, long Allocated)>();
            void Measure(int index, bool record)
            {
                (long, long) first, second;
                if ((index & 1) == 0)
                {
                    first = baseline.Sample(route, reference);
                    second = candidate.Sample(secondRoute, reference);
                }
                else
                {
                    second = candidate.Sample(secondRoute, reference);
                    first = baseline.Sample(route, reference);
                }
                if (record) { before.Add(first); after.Add(second); }
            }
            for (int i = 0; i < Warmups; i++) Measure(i, false);
            for (int i = 0; i < Repetitions; i++) Measure(i, true);
            double Ratio(int parity)
            {
                bool Selected(int i) => parity < 0 || i % 2 == parity;
                return before.Where((_, i) => Selected(i)).Sum(x => (double)x.Ticks)
                    / after.Where((_, i) => Selected(i)).Sum(x => (double)x.Ticks);
            }
            rows.Add(new { route, secondRoute, before = Summarize(before), after = Summarize(after),
                throughputRatio = Ratio(-1), beforeFirstRatio = Ratio(0), afterFirstRatio = Ratio(1) });
        }
        using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, new { phase, referenceBytes = reference.Length, stateSha256 = digest,
            baseline = baseline.Conditions(), candidate = candidate.Conditions(), rows }, Json);
        return 0;
    }

    private static object Summarize(List<(long Ticks, long Allocated)> samples)
    {
        var sorted = samples.Select(s => s.Ticks).Order().ToArray();
        double Milliseconds(int percentile) =>
            1000d * sorted[(sorted.Length * percentile + 99) / 100 - 1] / Stopwatch.Frequency;
        double rate = (2 * De440sWorkload.EpochCount) * samples.Count * (double)Stopwatch.Frequency / samples.Sum(s => (double)s.Ticks);
        return new { statesPerSecond = rate, logicalBytesPerSecond = rate * De440sWorkload.LogicalPayloadBytesPerState,
            p50Ms = Milliseconds(50), p99Ms = Milliseconds(99), allocatedBytesPerBatch = samples.Average(s => s.Allocated),
            elapsedTicks = samples.Select(s => s.Ticks), allocatedBytes = samples.Select(s => s.Allocated) };
    }

    private sealed record Side(Func<byte[]> Capture, Func<string, byte[], (long, long)> Sample, Func<JsonElement> Conditions);

    private static Side LoadSide(string kernelPath, string corePath)
    {
        // Keep each version of the identically named product assembly in its own load context.
        var context = new AssemblyLoadContext("SPK timing " + corePath);
        context.LoadFromAssemblyPath(Path.GetFullPath(corePath));
        var driver = context.LoadFromAssemblyPath(typeof(SpkTimingSide).Assembly.Location);
        var type = driver.GetType(typeof(SpkTimingSide).FullName!, throwOnError: true)!;
        object instance = Activator.CreateInstance(type, kernelPath)!;
        T Bind<T>(string name) where T : Delegate => type.GetMethod(name)!.CreateDelegate<T>(instance);
        return new(Bind<Func<byte[]>>(nameof(SpkTimingSide.Capture)),
            Bind<Func<string, byte[], (long, long)>>(nameof(SpkTimingSide.Sample)),
            Bind<Func<JsonElement>>(nameof(SpkTimingSide.Conditions)));
    }
}

internal sealed class SpkTimingSide
{
    private readonly De440sWorkload workload;
    private readonly int moon, earth;

    public SpkTimingSide(string kernelPath)
    {
        workload = new(kernelPath);
        // These descriptors span the complete pinned grid and both have the Earth-Moon barycenter as center.
        int Segment(int body) => workload.Kernel.Segments.Select((s, i) => (s, i))
            .Single(p => p.s.Target == body && p.s.Center == 3 && p.s.Frame == 1 &&
                p.s.StartEt <= workload.Queries[0].Et && p.s.EndEt >= workload.Queries[^1].Et).i;
        moon = Segment(301);
        earth = Segment(399);
    }

    public byte[] Capture() => MemoryMarshal.AsBytes(workload.Evaluate(Route("Meridian")).AsSpan()).ToArray();
    public JsonElement Conditions() => JsonSerializer.SerializeToElement(workload.Conditions(3, 101, 32),
        new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public (long, long) Sample(string mode, byte[] reference)
    {
        var options = mode is "scalar" or "segments" ? null : Route(mode);
        long startBytes = GC.GetTotalAllocatedBytes(true);
        long start = Stopwatch.GetTimestamp();
        var states = options is null ? Profile(mode == "segments") : workload.Evaluate(options);
        long ticks = Stopwatch.GetTimestamp() - start;
        long allocated = GC.GetTotalAllocatedBytes(true) - startBytes;
        if (!MemoryMarshal.AsBytes(states.AsSpan()).SequenceEqual(reference))
            throw new InvalidDataException($"Formal state bytes changed in {mode}.");
        return (ticks, allocated);
    }

    private static OrbitalEngineOptions Route(string route) => route switch
    {
        "Meridian" => new(OrbitalEngine.Meridian, OrbitalDispatch.Direct, 1, 32),
        "Geodesic" => new(OrbitalEngine.Geodesic, OrbitalDispatch.Direct, 1, 32),
        _ => new(OrbitalEngine.Geodesic, OrbitalDispatch.Chunked, int.Parse(route), 32)
    };

    private ImmutableArray<SpkState> Profile(bool segmentsOnly)
    {
        var states = ImmutableArray.CreateBuilder<SpkState>(workload.StateCount);
        foreach (var q in workload.Queries)
        {
            if (!segmentsOnly) states.Add(workload.Kernel.Evaluate(q.TargetNaifId, q.ObserverNaifId, q.FrameNaifId, q.Et));
            else
            {
                var target = workload.Kernel.EvaluateSegment(q.TargetNaifId == 301 ? moon : earth, q.Et);
                var observer = workload.Kernel.EvaluateSegment(q.ObserverNaifId == 301 ? moon : earth, q.Et);
                states.Add(new(Difference(target.PositionKm, observer.PositionKm), Difference(target.VelocityKmPerSecond, observer.VelocityKmPerSecond)));
            }
        }
        return states.MoveToImmutable();
    }
    private static Vector3d Difference(Vector3d a, Vector3d b) =>
        new((0d + a.X) - (0d + b.X), (0d + a.Y) - (0d + b.Y), (0d + a.Z) - (0d + b.Z));
}
