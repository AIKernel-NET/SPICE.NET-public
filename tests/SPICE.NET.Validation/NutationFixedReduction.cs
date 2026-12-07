using SpiceNet.Core;

/// <summary>Candidate B diagnostic. Each logical partition sums the original small-to-large term sequence.
/// Partials are merged in ascending chunk ID. Both schedules use that exact tree.</summary>
internal static class NutationFixedReduction
{
    internal const int Width = 16;
    internal const string Model = "diagnostic/iau1980-106-neumaier-chunk16/1";

    internal static NutationResult[] Evaluate(TimeValue[] times, Vector3d position, NutationDirection direction,
        Nutation1980Table table, bool parallel, int degree)
    {
        int chunks = (table.Terms.Length + Width - 1) / Width;
        var arguments = new Nutation1980.SeriesArguments[times.Length];
        var centuries = new double[times.Length];
        for (int i = 0; i < times.Length; i++)
        {
            if (times[i].Scale != TimeScale.Tt || !times[i].IsUniformCoordinate || !Precession1976.Covers(times[i]))
                throw new ArgumentException("Expected TT epochs inside the IAU model range.");
            centuries[i] = Precession1976.JulianCenturies(times[i]);
            arguments[i] = Nutation1980.Arguments(centuries[i]);
        }
        var partials = new (double Psi, double Eps)[checked(times.Length * chunks)];
        if (parallel)
            Parallel.For(0, partials.Length, new ParallelOptions { MaxDegreeOfParallelism = degree }, Compute);
        else
            for (int id = 0; id < partials.Length; id++) Compute(id);

        var result = new NutationResult[times.Length];
        for (int i = 0; i < times.Length; i++)
        {
            var psi = new Nutation1980.CompensatedSum();
            var eps = new Nutation1980.CompensatedSum();
            foreach (var partial in partials.AsSpan(i * chunks, chunks))
            {
                psi.Add(partial.Psi);
                eps.Add(partial.Eps);
            }
            var angles = Nutation1980.Finish(centuries[i], arguments[i].Node, psi.Value, eps.Value);
            result[i] = Nutation1980.TransformCore(position, times[i], direction, table, null, angles, Model);
        }
        return result;

        void Compute(int id)
        {
            int epoch = id / chunks;
            int first = table.Terms.Length - 1 - id % chunks * Width;
            int last = Math.Max(0, first - Width + 1);
            var psi = new Nutation1980.CompensatedSum();
            var eps = new Nutation1980.CompensatedSum();
            for (int term = first; term >= last; term--)
                Nutation1980.Accumulate(centuries[epoch], arguments[epoch], table.Terms[term], ref psi, ref eps);
            partials[id] = (psi.Value, eps.Value);
        }
    }
}
