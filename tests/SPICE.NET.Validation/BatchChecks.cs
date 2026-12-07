using System.Collections.Immutable;
using System.Diagnostics;
using SpiceNet.Core;

internal static class BatchChecks
{
    internal static void Run()
    {
        var gravity = AssetChecks.RegisterFixture("398600.4418", -120_000, 120_000);
        var settings = new SolverSettings(1e-12, 64);
        var requests = Enumerable.Range(0, 512).Select(i => new TwoBodyBatchRequest(
            new EllipticElements(8000 + 13 * i, (i % 23) / 32.0, 0.6, 0.07, 0.1, (i % 16) * 0.1, 0),
            1000 + i, gravity, settings)).ToImmutableArray();
        var direct = requests.Select(r => TwoBodyPropagator.Propagate(r.Elements, r.TargetTdbSeconds, r.Gravity, r.Settings))
            .ToImmutableArray();
        Check(direct.All(r => r.IsSuccess), "direct fixture");

        foreach (int degree in new[] { 1, 2, 4 })
        {
            var options = new TwoBodyBatchOptions(degree, requests.Length);
            foreach (int size in new[] { 0, 1, 24, 512 })
            {
                var run = TwoBodyBatch.Propagate(requests[..size], options);
                Check(run.IsSuccess && run.Options == options && run.Results.Length == size && run.FailedIndex is null, "size and order");
                for (int i = 0; i < size; i++)
                {
                    VerifyBits(direct[i], run.Results[i]);
                    VerifyBits(direct[i], run.Results[i].Replay!.Reproduce());
                }
            }
            // Timings cover only the synchronous batch entry point, after verification warm-up.
            // The harness records local observations; numerical correctness never depends on timing.
            var milliseconds = new double[7];
            for (int i = 0; i < milliseconds.Length; i++)
            {
                long start = Stopwatch.GetTimestamp();
                var timed = TwoBodyBatch.Propagate(requests, options);
                milliseconds[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Check(timed.IsSuccess, "timing fixture failed");
            }
            Array.Sort(milliseconds);
            Console.WriteLine($"PASS  batch max degree {degree}: 0, 1, 24, 512 objects; 0 bit differences; " +
                $"512-object median of 7 = {milliseconds[3]:F3} ms");
        }

        var reversed = TwoBodyBatch.Propagate(requests.Reverse().ToImmutableArray(), new(4, 512));
        for (int i = 0; i < direct.Length; i++)
            VerifyBits(direct[direct.Length - 1 - i], reversed.Results[i]);

        var invalid = requests.SetItem(5, requests[5] with { TargetTdbSeconds = 120_001 })
            .SetItem(400, null!);
        foreach (int degree in new[] { 1, 2, 4 })
        {
            var failure = TwoBodyBatch.Propagate(invalid, new(degree, 512));
            Check(failure.Error == TwoBodyBatchError.ObjectFailed && failure.Results.IsEmpty &&
                failure.FailedIndex == 5 && failure.ObjectError == PropagationError.OutsideCoverage, "first error and no partial state");
        }
        var absent = TwoBodyBatch.Propagate(requests.SetItem(0, null!), new(2, 512));
        Check(absent.FailedIndex == 0 && absent.ObjectError == PropagationError.InvalidInput && absent.Results.IsEmpty, "absent request");
        foreach (var options in new TwoBodyBatchOptions?[] { null, new(-1, 10), new(0, 10), new(3, 0) })
            Check(TwoBodyBatch.Propagate(requests, options!).Error == TwoBodyBatchError.InvalidOptions, "invalid ceiling");
        Check(TwoBodyBatch.Propagate(default, new(1, 1)).Error == TwoBodyBatchError.MissingSnapshot, "uninitialized snapshot");
        var overLimit = TwoBodyBatch.Propagate(requests, new(40, 511));
        Check(overLimit.Error == TwoBodyBatchError.ObjectLimitExceeded && overLimit.Results.IsEmpty &&
            overLimit.FailedIndex is null, "40-way config accepted; fail before worker dispatch on object count");
        Console.WriteLine("PASS  ordered batch replay, deterministic failures, object limits; 40-way performance unmeasured");
    }

    private static void VerifyBits(PropagationResult expected, PropagationResult actual)
    {
        Check(actual.IsSuccess && actual.Replay == expected.Replay, "replay inputs");
        var (r, v) = actual.State!;
        var (referenceR, referenceV) = expected.State!;
        var d = actual.Diagnostics!;
        var referenceD = expected.Diagnostics!;
        Check(SameVector(r, referenceR) && SameVector(v, referenceV) && d.Iterations == referenceD.Iterations &&
            SameBits(d.EstimatedAnomalyErrorRad, referenceD.EstimatedAnomalyErrorRad) &&
            SameBits(d.EstimatedPositionErrorKm, referenceD.EstimatedPositionErrorKm) &&
            SameBits(d.EstimatedVelocityErrorKmPerSecond, referenceD.EstimatedVelocityErrorKmPerSecond),
            "state or diagnostics changed");
    }

    private static bool SameVector(Vector3d a, Vector3d b) =>
        SameBits(a.X, b.X) && SameBits(a.Y, b.Y) && SameBits(a.Z, b.Z);

    private static bool SameBits(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException($"Two-body batch check failed: {label}");
    }
}
