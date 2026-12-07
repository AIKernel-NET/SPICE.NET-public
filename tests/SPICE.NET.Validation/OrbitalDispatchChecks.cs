using System.Collections.Immutable;
using SpiceNet.Core;

internal static class OrbitalDispatchChecks
{
    internal static void Run()
    {
        var indices = Enumerable.Range(0, 19).ToImmutableArray();
        const int width = 4;
        var direct = new OrbitalEngineOptions(OrbitalEngine.Geodesic, OrbitalDispatch.Direct, 1, width);
        foreach (var invalid in new[]
        {
            direct with { Engine = OrbitalEngine.Meridian, Dispatch = OrbitalDispatch.Chunked },
            direct with { MaxDegreeOfParallelism = 2 }, direct with { ChunkSize = 0 },
            direct with { Engine = (OrbitalEngine)99 }, direct with { Dispatch = (OrbitalDispatch)99 },
            direct with { FailurePolicy = (OrbitalFailurePolicy)99 }
        })
        {
            try
            {
                OrbitalBatchEngine.Evaluate<int, int>(indices,
                    _ => throw new InvalidOperationException("Invalid route reached the evaluator."), invalid);
                throw new InvalidOperationException("Invalid route was accepted.");
            }
            catch (OrbitalEngineOptionsException ex) when (ex.Code == "InvalidOptions" && ex.ParamName == "options" &&
                ex.Detail == invalid.Check()?.Detail && ex.Detail.Contains($"engine={invalid.Engine}, dispatch={invalid.Dispatch}"))
            { }
        }
        double Scalar(int i) => i == 0 ? -0d : Math.Sin(i * 0.25);
        var reference = OrbitalBatchEngine.Evaluate(indices, Scalar, direct);
        Check(reference.IsSuccess && reference.Provenance.LogicalChunkCount == 5, "direct geometry");
        foreach (int degree in new[] { 1, 2, 4, 40 })
        {
            var options = direct with { Dispatch = OrbitalDispatch.Chunked, MaxDegreeOfParallelism = degree };
            var parallel = OrbitalBatchEngine.Evaluate(indices, Scalar, options);
            Check(parallel.IsSuccess && parallel.Provenance.Options == options && parallel.FallbackCount == 0 &&
                reference.Outputs.Select(BitConverter.DoubleToInt64Bits).SequenceEqual(
                    parallel.Outputs.Select(BitConverter.DoubleToInt64Bits)), "bitwise order");

            double residual = double.BitIncrement(0.25);
            OrbitalConditionViolation? Gate(int i, double _) => i is 1 or 2 or 18
                ? new("test residual", residual, 0.25) : null;
            var rejected = OrbitalBatchEngine.Evaluate(indices, Scalar, options, checkCondition: Gate);
            Check(!rejected.IsSuccess && rejected.Outputs.IsEmpty && rejected.FallbackCount == 0 &&
                rejected.ConditionViolation is { ChunkId: 0, Start: 0, Length: 4, InputIndex: 1, Input: 1 } &&
                rejected.ConditionViolation.Violation == new OrbitalConditionViolation("test residual", residual, 0.25),
                "strict numerical failure, exact input and residual");
            int[] calls = new int[indices.Length];
            double Counted(int i) { Interlocked.Increment(ref calls[i]); return Scalar(i); }
            var fallback = OrbitalBatchEngine.Evaluate(indices, Counted,
                options with { FailurePolicy = OrbitalFailurePolicy.FallbackToMeridian }, checkCondition: Gate);
            var affected = fallback.Provenance.Fallbacks;
            Check(fallback.IsSuccess && fallback.FallbackCount == 2 && affected[0] == rejected.ConditionViolation &&
                affected[1] is { ChunkId: 4, Start: 16, Length: 3, InputIndex: 18, Input: 18 } &&
                affected[1].Violation == affected[0].Violation, "ordered local fallback provenance");
            Check(indices.All(i => calls[i] == (i < width || i >= 16 ? 2 : 1)) &&
                reference.Outputs.Select(BitConverter.DoubleToInt64Bits).SequenceEqual(
                    fallback.Outputs.Select(BitConverter.DoubleToInt64Bits)), "only rejected chunks rerun");
            var strictDistinct = OrbitalBatchEngine.Evaluate(indices, Scalar, options, checkCondition: Gate,
                evaluateGeodesic: i => 1000d + i);
            Check(!strictDistinct.IsSuccess && strictDistinct.Outputs.IsEmpty &&
                strictDistinct.ConditionViolation == rejected.ConditionViolation, "strict candidate output discarded");
            Array.Clear(calls);
            var recovered = OrbitalBatchEngine.Evaluate(indices, Counted,
                options with { FailurePolicy = OrbitalFailurePolicy.FallbackToMeridian }, checkCondition: Gate,
                evaluateGeodesic: i => 1000d + i);
            Check(recovered.IsSuccess && recovered.FallbackCount == 2 && indices.All(i =>
            {
                bool failedChunk = i < width || i >= 16;
                return calls[i] == (failedChunk ? 1 : 0) && BitConverter.DoubleToInt64Bits(recovered.Outputs[i]) ==
                    BitConverter.DoubleToInt64Bits(failedChunk ? Scalar(i) : 1000d + i);
            }), "only failed candidate slices are replaced by canonical arithmetic");
            var hardError = new IOException("test asset read failed");
            try
            {
                OrbitalBatchEngine.Evaluate(indices, i => i == 14 ? throw hardError : Scalar(i),
                    options with { FailurePolicy = OrbitalFailurePolicy.FallbackToMeridian }, checkCondition: Gate);
                throw new InvalidOperationException("Unexpected success after I/O failure.");
            }
            catch (IOException ex) when (ReferenceEquals(ex, hardError)) { }
        }
        var empty = OrbitalBatchEngine.Evaluate(ImmutableArray<int>.Empty, Scalar, direct);
        Check(empty.IsSuccess && empty.Outputs.IsEmpty && empty.Provenance.LogicalChunkCount == 0, "empty batch");
        var wide = OrbitalBatchEngine.Evaluate(indices, Scalar, direct with { ChunkSize = int.MaxValue });
        Check(wide.IsSuccess && wide.Provenance.LogicalChunkCount == 1, "large logical width");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            OrbitalBatchEngine.Evaluate(indices, Scalar, direct, cancel.Token);
            throw new InvalidOperationException("Unexpected success after cancellation.");
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }
        CheckEvaluatorCancellation(direct);
        CheckCallerCancellation(direct);
        CheckConcurrentFailures(direct);
        CheckRunningChunkAfterStop(direct);
        Console.WriteLine("PASS  ordered orbital dispatch, strict gates, isolated chunk fallback, hard I/O and cancellation");
    }

    private static void CheckEvaluatorCancellation(OrbitalEngineOptions direct)
    {
        using var batch = new CancellationTokenSource();
        using var foreign = new CancellationTokenSource();
        foreign.Cancel();
        var cancelled = new OperationCanceledException("evaluation cancelled", foreign.Token);
        var sample = ImmutableArray.Create(0);
        double Cancel(int _) => throw cancelled;
        var chunked = direct with { Dispatch = OrbitalDispatch.Chunked, ChunkSize = 1 };
        foreach (var options in new[] { direct with { Engine = OrbitalEngine.Meridian }, direct, chunked,
                     chunked with { MaxDegreeOfParallelism = 2 } })
        {
            try
            {
                OrbitalBatchEngine.Evaluate(sample, Cancel, options, batch.Token);
                throw new InvalidOperationException("Evaluator cancellation was lost.");
            }
            catch (OperationCanceledException error) when (ReferenceEquals(error, cancelled) &&
                error.CancellationToken == foreign.Token) { }
        }

        int attempts = 0;
        double MixedFailures(int _)
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException("asset unavailable");
            throw cancelled;
        }
        try
        {
            OrbitalBatchEngine.Evaluate(ImmutableArray.Create(0, 1), MixedFailures, chunked, batch.Token);
            throw new InvalidOperationException("Mixed chunk failures were lost.");
        }
        catch (OperationCanceledException error) when (ReferenceEquals(error, cancelled)) { }
        Check(attempts == 2, "observed cancellation takes priority over a hard failure");
    }

    private static void CheckCallerCancellation(OrbitalEngineOptions direct)
    {
        var chunked = direct with { Dispatch = OrbitalDispatch.Chunked, ChunkSize = 1 };
        foreach (var options in new[] { direct with { Engine = OrbitalEngine.Meridian }, direct, chunked,
                     chunked with { MaxDegreeOfParallelism = 2 } })
        {
            using var caller = new CancellationTokenSource();
            var failure = new IOException("evaluator failed after cancelling the caller");
            int Fail(int _) { caller.Cancel(); throw failure; }
            ExpectSame(failure, () => OrbitalBatchEngine.Evaluate(ImmutableArray.Create(0, 1), Fail, options, caller.Token));

            using var completed = new CancellationTokenSource();
            int Succeed(int i) { completed.Cancel(); return i; }
            try { OrbitalBatchEngine.Evaluate(ImmutableArray.Create(0, 1), Succeed, options, completed.Token); }
            catch (OperationCanceledException e) when (e.CancellationToken == completed.Token) { continue; }
            throw new InvalidOperationException("Successful callbacks must still honor caller cancellation.");
        }
    }

    private static readonly TimeSpan WorkerTimeout = TimeSpan.FromSeconds(15);

    private static void CheckConcurrentFailures(OrbitalEngineOptions direct)
    {
        var options = direct with { Dispatch = OrbitalDispatch.Chunked, MaxDegreeOfParallelism = 2, ChunkSize = 1 };
        using var ready = new Barrier(2);
        var cancelled = new OperationCanceledException(new CancellationToken(canceled: true));
        var threads = new int[2];
        int Fail(int i)
        {
            threads[i] = Environment.CurrentManagedThreadId;
            if (!ready.SignalAndWait(WorkerTimeout)) throw new TimeoutException("Second failing worker did not start.");
            if (i == 0) throw new IOException("simultaneous evaluator failure");
            throw cancelled;
        }
        ExpectSame(cancelled, () => OrbitalBatchEngine.Evaluate(ImmutableArray.Create(0, 1), Fail, options));
        Check(threads[0] != 0 && threads[1] != 0 && threads[0] != threads[1], "concurrent failures on two workers");
    }

    private static void CheckRunningChunkAfterStop(OrbitalEngineOptions direct)
    {
        const int width = 2;
        var options = direct with { Dispatch = OrbitalDispatch.Chunked, MaxDegreeOfParallelism = 2, ChunkSize = width };
        var inputs = Enumerable.Range(0, 16).ToImmutableArray();
        var visits = new int[inputs.Length];
        var cancelled = new OperationCanceledException(new CancellationToken(canceled: true));
        using var running = new ManualResetEventSlim();
        using var stoppedWorkerExited = new ManualResetEventSlim();
        // The throwing worker unwinds its execution context after its loop body has handled the exception
        // and called Stop. Release the other worker at that observable boundary, without sleeping.
        var cancelledWorker = new AsyncLocal<bool>(change =>
        {
            if (change.ThreadContextChanged && change.PreviousValue && !change.CurrentValue) stoppedWorkerExited.Set();
        });
        int drivingThread = Environment.CurrentManagedThreadId;
        int runningStart = -1;
        int Evaluate(int i)
        {
            Interlocked.Increment(ref visits[i]);
            if (i % width != 0) return i;
            if (Environment.CurrentManagedThreadId == drivingThread)
            {
                runningStart = i;
                running.Set();
                if (!stoppedWorkerExited.Wait(WorkerTimeout)) throw new TimeoutException("Stopped worker did not exit.");
                return i;
            }
            if (!running.Wait(WorkerTimeout)) throw new TimeoutException("Concurrent chunk did not start.");
            cancelledWorker.Value = true;
            throw cancelled;
        }
        ExpectSame(cancelled, () => OrbitalBatchEngine.Evaluate(inputs, Evaluate, options));
        Check(runningStart >= 0 && visits[runningStart + 1] == 1 && visits.Sum() == width + 1,
            "the in-flight chunk completes its next sample after Stop, with no fresh chunks started");
    }

    private static void ExpectSame(Exception expected, Action run)
    {
        try { run(); }
        catch (Exception error) when (ReferenceEquals(error, expected)) { return; }
        throw new InvalidOperationException("Expected the original " + expected.GetType().Name);
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException($"Orbital dispatch failed: {label}");
    }
}
