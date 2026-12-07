using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text;
using SpiceNet.Core;

internal static class GroupThreeChecks
{
    public static void Run()
    {
        const double c = 299792.458;
        CheckFifthPass();
        CheckDiagnosticOrder();
        foreach (double fraction in new[] { 0d, 0.75 })
        {
            double speed = c * (1 - fraction);
            var kernel = Segment(8, -1, 0, [fraction * c, 0, 0, speed, 0, 0, c, 0, 0, speed, 0, 0, -1, 1, 1, 2]);
            var expected = fraction == 0 ? IterationLimitCause.NumericalResolutionStall : IterationLimitCause.IterationBudgetExhausted;
            foreach (var mode in new[] { SpkCorrection.CN, SpkCorrection.CNPlusS })
            {
                var query = new SpkQuery(3, 0, 1, 0) { Correction = mode };
                AssertError(() => kernel.Evaluate(3, 0, 1, 0, mode), "IterationLimit", expected);
                AssertError(() => kernel.CheckNativeQueries([query], default), "IterationLimit", expected);
                AssertError(() => kernel.EvaluateBatch([query, query], new(OrbitalEngine.Geodesic,
                    OrbitalDispatch.Chunked, 2, 1)), "IterationLimit", expected);
            }
            kernel.Evaluate(3, 0, 1, 0, SpkCorrection.LT);
            AssertError(() => kernel.Evaluate(3, 0, 17, 0, SpkCorrection.LT), "InvalidQuery");
        }
        CheckBatchedGeometry();
        CheckSelectedTables();
        foreach (int type in new[] { 18, 19 })
        {
            var unsupported = Segment(type, 0, 1, [0]);
            AssertError(() => unsupported.Evaluate(3, 0, 1, 0), "UnsupportedSpkType");
            AssertError(() => unsupported.CheckNativeQueries([new(3, 0, 1, 0)], default), "UnsupportedSpkType");
        }
        // Cubic Lagrange interpolates all six independently, including a velocity
        // series different from the derivative of the position series.
        var samples = new List<double>();
        for (int i = 0; i < 7; i++)
            samples.AddRange(Enumerable.Range(1, 6).Select(axis => (double)(axis + i * i * i)));
        samples.AddRange([0, 1, 3, 7]);
        var cubic = Segment(8, 0, 6, samples.ToArray());
        foreach (double et in new[] { 0, 0.5, 2.5, 5.75, 6 })
        {
            double q = et * et * et;
            var state = cubic.Evaluate(3, 0, 1, et);
            if (state != new SpkState(new(1 + q, 2 + q, 3 + q), new(4 + q, 5 + q, 6 + q)))
                throw new InvalidOperationException("Type 8 cubic state.");
        }
        AssertError(() => Segment(21, 0, 1, [1, 1]).EvaluateSegment(0, 0), "InvalidSpk");
        const string secular = "KPL/PCK\n\\begindata\nBODY399_POLE_RA = 0\nBODY399_POLE_DEC = 90\nBODY399_PM = 0\n";
        void RejectPck(string extra, TextKernelError error)
        {
            var pool = TextKernelPool.Parse(Encoding.ASCII.GetBytes(secular + extra));
            try { TextPck.J2000ToIau(pool, 399, 0); }
            catch (TextKernelException ex) when (ex.Code == error) { return; }
            throw new InvalidOperationException($"Expected IAU rejection {error}.");
        }
        RejectPck("BODY399_NUT_PREC_PM = 4\n", TextKernelError.MissingVariable);
        RejectPck("BODY399_NUT_PREC_PM = ( 1 2 )\nBODY3_NUT_PREC_ANGLES = ( 90 0 )\n", TextKernelError.InvalidValue);
        RejectPck("BODY3_CONSTANTS_REF_FRAME = 2\n", TextKernelError.UnsupportedPckFrame);
        RejectPck("BODY3_CONSTANTS_JED_EPOCH = 2452000\nBODY3_CONSTS_JED_EPOCH = 2452000\n", TextKernelError.InvalidValue);
        Console.WriteLine("PASS  type 8 polynomial, unsupported SPK paths, CN stall and budget, incomplete IAU models");
    }

    // Reuse the physical DAF header and name records from the geometric fixture.
    private static SpkKernel Segment(int type, double start, double end, double[] words, int frame = 1)
        => TestKernel((3, frame, type, start, end, words));

    private static SpkKernel TestKernel(params (int Body, int Frame, int Type, double Start, double End, double[] Words)[] segments)
    {
        var bytes = SpkChecks.Fixture()[..4096];
        void Int(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
        void Double(int offset, double value) => BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(offset), value);
        Int(80, 2);
        Double(1024, 0);
        Double(1040, segments.Length);
        int address = 385;
        for (int i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            int offset = 1048 + i * 40;
            Double(offset, segment.Start);
            Double(offset + 8, segment.End);
            Int(offset + 16, segment.Body);
            Int(offset + 20, 0);
            Int(offset + 24, segment.Frame);
            Int(offset + 28, segment.Type);
            Int(offset + 32, address);
            Int(offset + 36, address + segment.Words.Length - 1);
            foreach (double word in segment.Words) Double(8 * (address++ - 1), word);
        }
        Int(84, address);
        return SpkKernel.Open(bytes);
    }

    private static double[] LinearSamples(double end, double width, double ratio)
    {
        const double c = 299792.458;
        double v = ratio * c;
        return [c * (1 - width * ratio), 0, 0, v, 0, 0, c, 0, 0, v, 0, 0, end - width, width, 1, 2];
    }

    private static void CheckFifthPass()
    {
        const double c = 299792.458;
        foreach (var (et, width, ratio) in new[] { (100000d, 2d, 0.003), (0d, 1d, 1.8e-4) })
        {
            var words = LinearSamples(et, width, ratio);
            var kernel = Segment(8, et - width, et, words);
            double lightTime = 1, fourth = 0, fifth = 0;
            var epochs = new List<double> { et };
            for (int pass = 1; pass <= 5; pass++)
            {
                double emission = et - lightTime;
                epochs.Add(emission);
                double position = kernel.EvaluateSegment(0, emission).PositionKm.X;
                double next = position / c;
                bool converged = Math.Abs(next - lightTime) / Math.Max(1, Math.Abs(emission)) <= 1e-17;
                if (converged != (pass == 5)) throw new InvalidOperationException($"CN boundary on pass {pass}.");
                if (pass == 4) fourth = position;
                if (pass == 5) fifth = position;
                lightTime = next;
            }
            if (et == 100000 && fourth == fifth) throw new InvalidOperationException("Expected distinct fourth and fifth positions.");
            if (kernel.Evaluate(3, 0, 1, et, SpkCorrection.CN).PositionKm.X != fifth)
                throw new InvalidOperationException("Expected the converged fifth position.");
            var rotated = Segment(8, et - width, et, words, 17);
            var provider = new GeometryProvider(rotated);
            var query = new SpkQuery(3, 0, 1, et) { Correction = SpkCorrection.CN };
            rotated.CheckNativeQueries([query, query], default, provider);
            if (!provider.Sizes.SequenceEqual(Enumerable.Repeat(2, 6)) ||
                !provider.Epochs.SequenceEqual(epochs.SelectMany(epoch => new[] { epoch, epoch })))
                throw new InvalidOperationException("Batched CN must request the fifth emission for both rows.");
        }
        var exhausted = Segment(8, -1, 0, LinearSamples(0, 1, 0.25), 17);
        var budgetProvider = new GeometryProvider(exhausted);
        var cn = new SpkQuery(3, 0, 1, 0) { Correction = SpkCorrection.CN };
        AssertError(() => exhausted.CheckNativeQueries([cn, cn], default, budgetProvider),
            "IterationLimit", IterationLimitCause.IterationBudgetExhausted);
        if (!budgetProvider.Sizes.SequenceEqual(Enumerable.Repeat(2, 6)))
            throw new InvalidOperationException("Batched CN must exhaust exactly five emission passes.");
        Console.WriteLine("PASS  fifth CN position, five batched emissions and exhausted fifth pass without CSPICE");
    }

    private static void CheckDiagnosticOrder()
    {
        var budget = (3, 1, 8, -1d, 0d, LinearSamples(0, 1, 0.25));
        var stall = (4, 1, 8, -1d, 0d, LinearSamples(0, 1, 1));
        var unrelated = (5, 17, 8, -1d, 0d, LinearSamples(0, 1, 0));
        var a = new SpkQuery(3, 0, 1, 0) { Correction = SpkCorrection.CN };
        var b = a with { TargetNaifId = 4 };
        var invalid = a with { FrameNaifId = 0 };
        var missing = new SpkQuery(99, 0, 1, 0);
        foreach (var kernel in new[] { TestKernel(budget, stall, unrelated), TestKernel(budget, stall) })
        {
            var provider = new GeometryProvider(kernel);
            void Check(ImmutableArray<SpkQuery> queries, string code, IterationLimitCause? cause = null) =>
                AssertError(() => kernel.EvaluateBatch(queries, new(OrbitalEngine.Cspice, OrbitalDispatch.Direct, 1, 1),
                    provider, default), code, cause);
            Check([a, b], "IterationLimit", IterationLimitCause.IterationBudgetExhausted);
            Check([b, a], "IterationLimit", IterationLimitCause.NumericalResolutionStall);
            Check([a, invalid], "IterationLimit", IterationLimitCause.IterationBudgetExhausted);
            Check([invalid, a], "InvalidQuery");
            Check([b, missing], "IterationLimit", IterationLimitCause.NumericalResolutionStall);
            Check([missing, b], "OutsideSpkCoverage");
        }
        // A native-only final failure in an earlier row must precede a later preflight error.
        var native = TestKernel(budget, stall);
        var sample = new SpkQuery(3, 0, 1, 0);
        var route = new OrbitalEngineOptions(OrbitalEngine.Cspice, OrbitalDispatch.Direct, 1, 1);
        var tagged = new DiagnosticProvider(rows => throw new SpkException("CspiceEvaluationFailed", "Native row failed."));
        AssertError(() => native.EvaluateBatch([sample, invalid], route, tagged, default), "CspiceEvaluationFailed");
        var batchOnly = new DiagnosticProvider(rows =>
        {
            if (rows.Length > 1) throw new SpkException("CspiceEvaluationFailed", "Batch failed.");
            return new([default], new(CspiceIdentity.SupportedToolkitVersion, new string('A', 64)));
        });
        AssertError(() => native.EvaluateBatch([sample, sample], route, batchOnly, default), "CspiceEvaluationFailed");
        Console.WriteLine("PASS  first failing SPK input in both orders, with and without unrelated frame 17");
    }

    private sealed class DiagnosticProvider(Func<ImmutableArray<SpkQuery>, CspiceSpkEvaluation> evaluate) : ICspiceSpkProvider
    {
        public bool SupportsCorrection(SpkCorrection correction) => Enum.IsDefined(correction);
        public CspiceSpkEvaluation Evaluate(ReadOnlySpan<byte> data, string pin, ImmutableArray<SpkQuery> queries,
            CancellationToken token) => evaluate(queries);
    }

    private sealed class GeometryProvider(SpkKernel kernel) : ICspiceSpkProvider
    {
        internal List<int> Sizes { get; } = [];
        internal List<double> Epochs { get; } = [];
        internal bool Incomplete { get; init; }
        public bool SupportsCorrection(SpkCorrection mode) => Enum.IsDefined(mode);
        public CspiceSpkEvaluation Evaluate(ReadOnlySpan<byte> data, string pin, ImmutableArray<SpkQuery> queries,
            CancellationToken token)
        {
            Sizes.Add(queries.Length);
            Epochs.AddRange(queries.Select(q => q.Et));
            if (queries.Any(q => q.Correction != SpkCorrection.NONE || q.FrameNaifId != 1))
                throw new InvalidOperationException("Preflight must send geometric queries only.");
            // A common inertial rotation preserves norms. This fixture only checks dispatch and convergence.
            return new(Incomplete ? [] : queries.Select(q => kernel.Evaluate(q.TargetNaifId, q.ObserverNaifId, 17, q.Et)).ToImmutableArray(),
                new(CspiceIdentity.SupportedToolkitVersion, new string('A', 64)));
        }
    }

    private static void CheckBatchedGeometry()
    {
        var kernel = Segment(8, -10, 10, [100, 10, 5, 1, 0, 0, 120, 10, 5, 1, 0, 0, -10, 20, 1, 2], 17);
        var batch = ImmutableArray.CreateBuilder<SpkQuery>(128);
        for (int i = 0; i < 64; i++)
        {
            batch.Add(new SpkQuery(3, 0, 1, i / 64d) { Correction = SpkCorrection.LT });
            batch.Add(new SpkQuery(0, 3, 1, i / 64d) { Correction = SpkCorrection.CNPlusS });
        }
        var queries = batch.MoveToImmutable();
        var provider = new GeometryProvider(kernel);
        kernel.CheckNativeQueries(queries, default, provider);
        if (!provider.Sizes.SequenceEqual(new[] { 192, 64, 128 }))
            throw new InvalidOperationException("Expected grouped initial, emission and paired velocity samples.");
        AssertError(() => kernel.CheckNativeQueries(queries, default, new GeometryProvider(kernel) { Incomplete = true }),
            "InvalidCspiceResult");
        var pin = new CspiceIdentity(CspiceIdentity.SupportedToolkitVersion, new string('A', 64));
        var identity = new SpkKernel.NativeBatchIdentity();
        identity.Observe(pin);
        identity.Observe(pin with { LibrarySha256 = new string('a', 64) });
        AssertError(() => identity.Observe(pin with { LibrarySha256 = new string('B', 64) }),
            "ReplayEnvironmentMismatch");
    }

    private static void CheckSelectedTables()
    {
        foreach (int type in new[] { 8, 13, 21 })
        {
            byte[] bytes = SpkChecks.Fixture();
            // An unrelated type 9 and a selected descriptor with a mismatching table shape.
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1076), 9);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1116), type);
            var kernel = SpkKernel.Open(bytes);
            AssertError(() => kernel.CheckNativeQueries([new(301, 3, 1, 0)], default), "InvalidSpk");
            kernel.CheckNativeQueries([new(399, 3, 1, 0)], default);
        }
    }

    private static void AssertError(Action evaluate, string code, IterationLimitCause? cause = null)
    {
        try { evaluate(); }
        catch (SpkException e) when (e.Code == code && e.IterationCause == cause) { return; }
        throw new InvalidOperationException($"Expected {code} {cause}.");
    }
}
