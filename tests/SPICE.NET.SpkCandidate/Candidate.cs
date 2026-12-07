namespace SpiceNet.Core;

// Compiled only in the disposable probe. Nothing in the released evaluator references this type.
public sealed partial class SpkKernel
{
    internal bool CandidateB { get; set; }
    internal const int TermsPerBlock = 4;

    private static double NormalizedTime(double et, double midpoint, double radius)
    {
        // TwoDiff: high + low represents the difference of the two binary64 inputs exactly.
        double high = et - midpoint;
        double bVirtual = et - high;
        double low = (et - (high + bVirtual)) + (bVirtual - midpoint);
        double normalized = high / radius;
        double remainder = Math.FusedMultiplyAdd(-normalized, radius, high) + low;
        return normalized + remainder / radius;
    }

    private struct Compensated
    {
        private double sum, correction;
        internal double Total => sum + correction;
        internal void Add(double term)
        {
            double next = sum + term;
            correction += Math.Abs(sum) >= Math.Abs(term) ? (sum - next) + term : (term - next) + sum;
            sum = next;
        }
        internal void Merge(Compensated other)
        {
            Add(other.sum);
            Add(other.correction);
        }
    }

    private struct Block
    {
        internal Compensated Value, Derivative;
    }

    private (double Value, double Derivative) FixedBlockSum(int start, int count, double x, bool differentiate)
    {
        int length = (count - 1) / TermsPerBlock + 1;
        Span<Block> blocks = length <= 32 ? stackalloc Block[length] : new Block[length];
        blocks.Clear();
        blocks[0].Value.Add(Word(start));
        double previous = 1, current = x, previousSlope = 0, currentSlope = 1;
        for (int degree = 1; degree < count; degree++)
        {
            ref var block = ref blocks[degree / TermsPerBlock];
            double coefficient = Word(start + degree);
            block.Value.Add(coefficient * current);
            if (differentiate)
            {
                block.Derivative.Add(coefficient * currentSlope);
                (previousSlope, currentSlope) = (currentSlope, 2 * current + 2 * x * currentSlope - previousSlope);
            }
            (previous, current) = (current, 2 * x * current - previous);
        }
        for (int stride = 1; stride < length; stride *= 2)
        for (int left = 0; left < length - stride; left += stride * 2)
        {
            blocks[left].Value.Merge(blocks[left + stride].Value);
            if (differentiate) blocks[left].Derivative.Merge(blocks[left + stride].Derivative);
        }
        return (blocks[0].Value.Total, blocks[0].Derivative.Total);
    }
}
