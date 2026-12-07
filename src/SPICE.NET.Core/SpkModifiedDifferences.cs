namespace SpiceNet.Core;

public sealed partial class SpkKernel
{
    private sealed record DifferenceTable(int Dimension, int RecordSize, double[] EndEpochs);

    private DifferenceTable ReadDifferenceTable(SpkSegment segment)
    {
        int last = segment.LastAddress;
        long length = (long)last - segment.FirstAddress + 1;
        if (length < 2) throw Invalid("Missing type 21 trailer.");
        int dimension = Natural(Word(last - 1)), count = Natural(Word(last));
        if (dimension is < 1 or > 25 || count == 0) throw Invalid("Invalid type 21 table dimensions.");
        int size = 4 * dimension + 11;
        if ((long)(size + 1) * count + count / 100 + 2 != length)
            throw Invalid("Type 21 record and directory sizes disagree.");
        int times = segment.FirstAddress + count * size;
        var ends = new double[count];
        for (int i = 0; i < count; i++)
        {
            double end = Word(times + i);
            if (!double.IsFinite(end) || (i > 0 && end <= ends[i - 1]) ||
                ((i + 1) % 100 == 0 && Word(times + count + i / 100) != end))
                throw Invalid("Invalid type 21 final epoch or directory entry.");
            ends[i] = end;
        }
        if (segment.EndEt > ends[^1]) throw Invalid("Type 21 records do not cover their descriptor.");
        return new(dimension, size, ends);
    }

    private SpkState EvaluateDifferences(SpkSegment segment, DifferenceTable table, double et)
    {
        // Each difference line owns its final epoch, including a shared interior boundary.
        int index = Array.BinarySearch(table.EndEpochs, et);
        if (index < 0) index = ~index;
        int start = segment.FirstAddress + index * table.RecordSize;
        int dimension = table.Dimension, reference = start + 1 + dimension;
        int orders = start + 7 + 4 * dimension;
        int maximum = Natural(Word(orders));
        if (maximum < 2 || maximum > dimension + 1) throw Invalid("Invalid type 21 integration order.");
        double delta = et - Word(start), step = delta;
        Span<double> forward = stackalloc double[25], backward = stackalloc double[25];
        for (int i = 0; i < maximum - 2; i++)
        {
            double spacing = Word(start + 1 + i);
            if (spacing == 0 || !double.IsFinite(spacing)) throw Invalid("Invalid type 21 step size.");
            forward[i] = step / spacing;
            backward[i] = delta / spacing;
            step = delta + spacing;
        }

        // Integrate the modified divided-difference basis twice for position,
        // then once for velocity. Each row consumes the preceding row in place.
        Span<double> weights = stackalloc double[27], state = stackalloc double[6];
        for (int i = 0; i < maximum; i++) weights[i] = 1d / (i + 1);
        for (int offset = maximum - 1; offset >= 2; offset--)
            AdvanceWeights(weights, forward, backward, offset, maximum - offset);
        for (int axis = 0; axis < 3; axis++)
        {
            int order = Natural(Word(orders + 1 + axis));
            if (order < 1 || order >= maximum) throw Invalid("Invalid type 21 component order.");
            int differences = reference + 6 + dimension * axis;
            double sum = DifferenceSum(differences, order, weights[1..]);
            state[axis] = Word(reference + 2 * axis) + delta * (Word(reference + 2 * axis + 1) + delta * sum);
        }
        AdvanceWeights(weights, forward, backward, 1, maximum - 2);
        for (int axis = 0; axis < 3; axis++)
        {
            int order = (int)Word(orders + 1 + axis);
            double sum = DifferenceSum(reference + 6 + dimension * axis, order, weights);
            state[axis + 3] = Word(reference + 2 * axis + 1) + delta * sum;
        }
        return Checked(new(new(state[0], state[1], state[2]), new(state[3], state[4], state[5])));
    }

    private static void AdvanceWeights(Span<double> weights, ReadOnlySpan<double> forward,
        ReadOnlySpan<double> backward, int offset, int count)
    {
        for (int i = 0; i < count; i++)
            weights[offset + i] = forward[i] * weights[offset + i - 1] - backward[i] * weights[offset + i];
    }

    private double DifferenceSum(int address, int order, ReadOnlySpan<double> weights)
    {
        double sum = 0;
        for (int i = order - 1; i >= 0; i--) sum += Word(address + i) * weights[i];
        return sum;
    }
}
