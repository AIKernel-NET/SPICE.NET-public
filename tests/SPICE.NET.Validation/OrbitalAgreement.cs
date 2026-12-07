using System.Collections.Immutable;
using System.Numerics;
using SpiceNet.Core;

internal sealed record StateBitGate(int StateRows, long ComparedComponents, long DifferentComponents,
    long DifferentBits, long NonfiniteComponents, int? FirstFailedRow, int? FirstFailedComponent)
{
    public bool Passed => DifferentBits == 0 && NonfiniteComponents == 0;
}

internal sealed record StatePrecision(long Components, int MinimumDigits, int P01Digits, int MedianDigits,
    long[] HistogramZeroThroughSeventeen)
{
    public bool MeetsMinimumNine => MinimumDigits >= 9;
    public bool MeetsTargetTwelve => MinimumDigits >= 12;
}

internal static class OrbitalAgreement
{
    internal static StateBitGate CompareBits(ImmutableArray<SpkState> reference, ImmutableArray<SpkState> candidate)
    {
        CheckShape(reference, candidate);
        long mismatched = 0, bits = 0, nonfinite = 0;
        int? firstRow = null, firstComponent = null;
        for (int i = 0; i < reference.Length; i++)
        for (int k = 0; k < 6; k++)
        {
            double a = Component(reference[i], k), b = Component(candidate[i], k);
            ulong xor = BitConverter.DoubleToUInt64Bits(a) ^ BitConverter.DoubleToUInt64Bits(b);
            bool invalid = !double.IsFinite(a) || !double.IsFinite(b);
            if (xor == 0 && !invalid) continue;
            firstRow ??= i;
            firstComponent ??= k;
            if (xor != 0) mismatched++;
            if (invalid) nonfinite++;
            bits += BitOperations.PopCount(xor);
        }
        return new(reference.Length, 6L * reference.Length, mismatched, bits, nonfinite, firstRow, firstComponent);
    }

    internal static StatePrecision ComparePrecision(ImmutableArray<SpkState> reference, ImmutableArray<SpkState> candidate)
    {
        CheckShape(reference, candidate);
        var histogram = new long[18];
        for (int i = 0; i < reference.Length; i++)
        for (int k = 0; k < 6; k++)
            histogram[Digits(Component(reference[i], k), Component(candidate[i], k))]++;
        long total = 6L * reference.Length;
        return new(total, Array.FindIndex(histogram, n => n > 0), Quantile(1), Quantile(50), histogram);

        int Quantile(int percentile)
        {
            long rank = (percentile * total + 99) / 100;
            long cumulative = 0;
            for (int i = 0; i < histogram.Length; i++)
            {
                cumulative += histogram[i];
                if (cumulative >= rank) return i;
            }
            throw new InvalidOperationException("Empty precision distribution.");
        }
    }

    internal static int Digits(double reference, double candidate)
    {
        if (!double.IsFinite(reference) || !double.IsFinite(candidate))
            throw new InvalidDataException("Nonfinite orbital state component.");
        if (reference == candidate) return 17;
        if (reference == 0 || candidate == 0 || Math.Sign(reference) != Math.Sign(candidate)) return 0;

        // Both values are exact integer multiples of 2^-1074, even for subnormals.
        // Compare the exact error to half a unit at decimal digit d of the reference.
        BigInteger a = InSubnormalUnits(reference);
        BigInteger twiceError = BigInteger.Abs(a - InSubnormalUnits(candidate)) << 1;
        int decade = (int)Math.Floor(Math.Log10(Math.Abs(reference)));
        while (!AtLeastPowerOfTen(a, decade)) decade--;
        while (AtLeastPowerOfTen(a, decade + 1)) decade++;
        int place = decade;
        BigInteger numerator = BigInteger.One << 1074;
        BigInteger denominator = twiceError;
        if (place >= 0) numerator *= BigInteger.Pow(10, place);
        else denominator *= BigInteger.Pow(10, -place);
        int digits = 0;
        while (digits < 17 && denominator <= numerator)
        {
            digits++;
            denominator *= 10;
        }
        return digits;
    }

    private static BigInteger InSubnormalUnits(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(Math.Abs(value));
        int exponent = (int)(bits >> 52);
        ulong fraction = bits & 0x000F_FFFF_FFFF_FFFF;
        return exponent == 0 ? fraction : new BigInteger(fraction | 1UL << 52) << (exponent - 1);
    }

    private static bool AtLeastPowerOfTen(BigInteger value, int exponent) => exponent >= 0
        ? value >= (BigInteger.Pow(10, exponent) << 1074)
        : value * BigInteger.Pow(10, -exponent) >= (BigInteger.One << 1074);

    private static void CheckShape(ImmutableArray<SpkState> left, ImmutableArray<SpkState> right)
    {
        if (left.IsDefaultOrEmpty || right.IsDefault || left.Length != right.Length)
            throw new InvalidDataException("Expected equal, nonempty orbital state batches.");
    }

    private static double Component(SpkState state, int k) => k switch
    {
        0 => state.PositionKm.X, 1 => state.PositionKm.Y, 2 => state.PositionKm.Z,
        3 => state.VelocityKmPerSecond.X, 4 => state.VelocityKmPerSecond.Y, 5 => state.VelocityKmPerSecond.Z,
        _ => throw new ArgumentOutOfRangeException(nameof(k))
    };
}
