using System.Numerics;

namespace SpiceNet.Core;

public enum CartesianAxis { X, Y, Z }
public enum RotationError { InvalidAxes, InvalidInput, NotARotation, IndeterminateAngles, IndeterminateAxis, CollinearDirections }
public readonly record struct EulerAngles(double Left, double Middle, double Right);
public readonly record struct AxisAngle(Vector3d Axis, double AngleRad);
public readonly record struct Matrix3d(Vector3d RowX, Vector3d RowY, Vector3d RowZ)
{
    internal Vector3d Row(int i) => i switch { 0 => RowX, 1 => RowY, 2 => RowZ, _ => throw new ArgumentOutOfRangeException(nameof(i)) };
    internal static double Component(Vector3d v, int i) => i switch { 0 => v.X, 1 => v.Y, 2 => v.Z, _ => throw new ArgumentOutOfRangeException(nameof(i)) };
    internal double At(int i, int j) => Component(Row(i), j);
    public Vector3d Apply(Vector3d v) => new(RotationGeometry.Dot(RowX, v), RotationGeometry.Dot(RowY, v), RotationGeometry.Dot(RowZ, v));
    public Matrix3d Transpose() => new(new(RowX.X, RowY.X, RowZ.X), new(RowX.Y, RowY.Y, RowZ.Y), new(RowX.Z, RowY.Z, RowZ.Z));
}

public readonly record struct RotationResult<T> where T : struct
{
    public T? Value { get; }
    public RotationError? Error { get; }
    internal RotationResult(T value) => Value = value;
    internal RotationResult(RotationError error) => Error = error;
}

/// <summary>Meridian rotations. Euler factors are passive coordinate rotations, in left-to-right matrix order.
/// An extracted axis/angle describes the active right-handed rotation of a vector by the matrix.</summary>
public static class RotationGeometry
{
    public const string AlgorithmVersion = "meridian-rotations/2";
    internal const string Version1 = "meridian-rotations/1";
    private const double ReconstructionTolerance = 1e-12;
    // Roundoff margin for unit-vector normalization and three-term dot products on binary64.
    private const double Resolution = 32 * 2.2204460492503131e-16;
    internal static double Dot(Vector3d a, Vector3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    internal static Vector3d Cross(Vector3d a, Vector3d b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    internal static double Length(Vector3d v) => double.Hypot(double.Hypot(v.X, v.Y), v.Z);
    private static double Distance(Vector3d a, Vector3d b) => Length(new(a.X - b.X, a.Y - b.Y, a.Z - b.Z));
    internal static Vector3d Scale(Vector3d v, double factor) => new(v.X * factor, v.Y * factor, v.Z * factor);
    private static bool Unit(Vector3d v, out Vector3d unit)
    {
        unit = default;
        double max = Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z)));
        if (!(max > 0) || !double.IsFinite(max)) return false;
        var scaled = new Vector3d(v.X / max, v.Y / max, v.Z / max);
        unit = Scale(scaled, 1 / Length(scaled));
        return true;
    }

    private static bool Valid(Matrix3d m) =>
        Math.Abs(Dot(m.RowX, m.RowX) - 1) <= Resolution && Math.Abs(Dot(m.RowY, m.RowY) - 1) <= Resolution &&
        Math.Abs(Dot(m.RowZ, m.RowZ) - 1) <= Resolution && Math.Abs(Dot(m.RowX, m.RowY)) <= Resolution &&
        Math.Abs(Dot(m.RowX, m.RowZ)) <= Resolution && Math.Abs(Dot(m.RowY, m.RowZ)) <= Resolution &&
        Dot(Cross(m.RowX, m.RowY), m.RowZ) > 0;

    private static Matrix3d Multiply(Matrix3d a, Matrix3d b)
    {
        var t = b.Transpose();
        return new(t.Apply(a.RowX), t.Apply(a.RowY), t.Apply(a.RowZ));
    }

    private static Matrix3d Factor(CartesianAxis axis, double radians)
    {
        var (s, c) = Math.SinCos(radians);
        if (Math.Abs(radians) == Math.Tau) (s, c) = (0, 1);
        if (Math.Abs(radians) == Math.PI) (s, c) = (0, -1);
        if (Math.Abs(radians) == Math.PI / 2) (s, c) = (Math.Sign(radians), 0);
        return axis switch
        {
            CartesianAxis.X => new(new(1, 0, 0), new(0, c, s), new(0, -s, c)),
            CartesianAxis.Y => new(new(c, 0, -s), new(0, 1, 0), new(s, 0, c)),
            _ => new(new(c, s, 0), new(-s, c, 0), new(0, 0, 1))
        };
    }

    private static bool AxesValid(CartesianAxis a, CartesianAxis b, CartesianAxis c) =>
        Enum.IsDefined(a) && Enum.IsDefined(b) && Enum.IsDefined(c) && a != b && b != c;

    public static RotationResult<Matrix3d> FromEuler(CartesianAxis a, CartesianAxis b, CartesianAxis c, EulerAngles angles)
    {
        if (!AxesValid(a, b, c)) return new(RotationError.InvalidAxes);
        if (!double.IsFinite(angles.Left) || !double.IsFinite(angles.Middle) || !double.IsFinite(angles.Right))
            return new(RotationError.InvalidInput);
        return new(Multiply(Multiply(Factor(a, angles.Left), Factor(b, angles.Middle)), Factor(c, angles.Right)));
    }

    public static RotationResult<EulerAngles> ToEuler(Matrix3d m, CartesianAxis a, CartesianAxis b, CartesianAxis c)
    {
        var result = ExtractEuler(m, a, b, c, singularityThreshold: 0);
        if (result.Error == RotationError.IndeterminateAngles)
        {
            // At a pole the outer angles are coupled. Set the left one to +0
            // and read the remaining right rotation after undoing the middle factor.
            int i = (int)a, j = (int)b;
            int sign = (i + 1) % 3 == j ? 1 : -1;
            double middle = a == c ? (m.At(i, i) < 0 ? Math.PI : 0) :
                Math.CopySign(Math.PI / 2, -sign * m.At(i, 3 - i - j));
            var rightRotation = Multiply(Factor(b, middle).Transpose(), m);
            var representative = new EulerAngles(0, middle, AngleAbout(rightRotation, c));
            return Reconstructs(m, a, b, c, representative) ? new(representative) : result;
        }
        if (result.Value is not { } angles) return result;
        if (Reconstructs(m, a, b, c, angles)) return result;

        // In the (a,b,a×b) basis the first row fixes the middle and right angles.
        // Remove these factors to recover the left rotation from its well-scaled block.
        var tail = Multiply(Factor(b, angles.Middle), Factor(c, angles.Right));
        var corrected = angles with { Left = AngleAbout(Multiply(m, tail.Transpose()), a) };
        return Reconstructs(m, a, b, c, corrected) ? new(corrected) : new(RotationError.IndeterminateAngles);
    }

    private static double AngleAbout(Matrix3d m, CartesianAxis axis)
    {
        int j = ((int)axis + 1) % 3, k = ((int)axis + 2) % 3;
        return Canonical(Math.Atan2(m.At(j, k) - m.At(k, j), m.At(j, j) + m.At(k, k)));
    }

    private static bool Reconstructs(Matrix3d m, CartesianAxis a, CartesianAxis b, CartesianAxis c, EulerAngles angles)
    {
        var rebuilt = FromEuler(a, b, c, angles).Value!.Value;
        return Distance(m.RowX, rebuilt.RowX) <= ReconstructionTolerance &&
            Distance(m.RowY, rebuilt.RowY) <= ReconstructionTolerance && Distance(m.RowZ, rebuilt.RowZ) <= ReconstructionTolerance;
    }

    // Version 1 recordings used these angles without checking the reconstructed matrix.
    internal static RotationResult<EulerAngles> ExtractEuler(Matrix3d m, CartesianAxis a, CartesianAxis b, CartesianAxis c,
        double singularityThreshold = Resolution)
    {
        if (!AxesValid(a, b, c)) return new(RotationError.InvalidAxes);
        if (!Valid(m)) return new(RotationError.NotARotation);
        // In the right-handed basis (a,b,a cross b), the product is X-Y-X or X-Y-(signed Z).
        int i = (int)a, j = (int)b, k = 3 - i - j, sign = (i + 1) % 3 == j ? 1 : -1;
        double left, middle, right;
        if (a == c)
        {
            double sine = double.Hypot(m.At(i, j), m.At(i, k));
            if (sine <= singularityThreshold) return new(RotationError.IndeterminateAngles);
            middle = Math.Atan2(sine, m.At(i, i));
            left = Math.Atan2(m.At(j, i), sign * m.At(k, i));
            right = Math.Atan2(m.At(i, j), -sign * m.At(i, k));
        }
        else
        {
            double cosine = double.Hypot(m.At(i, i), m.At(i, j));
            if (cosine <= singularityThreshold) return new(RotationError.IndeterminateAngles);
            middle = Math.Atan2(-sign * m.At(i, k), cosine);
            left = Math.Atan2(sign * m.At(j, k), m.At(k, k));
            right = sign * Math.Atan2(m.At(i, j), m.At(i, i));
        }
        return new(new EulerAngles(Canonical(left), Canonical(middle), Canonical(right)));
    }

    private static double Canonical(double x) => x == -Math.PI ? Math.PI : x == 0 ? 0 : x;

    public static RotationResult<AxisAngle> ToAxisAngle(Matrix3d m)
    {
        if (!Valid(m)) return new(RotationError.NotARotation);
        var skew = new Vector3d(m.RowZ.Y - m.RowY.Z, m.RowX.Z - m.RowZ.X, m.RowY.X - m.RowX.Y);
        double sine = Length(skew) / 2, cosine = (m.RowX.X + m.RowY.Y + m.RowZ.Z - 1) / 2;
        if (sine <= Resolution) return new(RotationError.IndeterminateAxis);
        if (cosine >= 0) return new(new AxisAngle(Scale(skew, 0.5 / sine), Math.Atan2(sine, cosine)));
        // Near a half turn use the symmetric part to recover the axis, and the skew part only for its sign.
        int i = m.RowX.X >= m.RowY.Y && m.RowX.X >= m.RowZ.Z ? 0 : m.RowY.Y >= m.RowZ.Z ? 1 : 2;
        var column = new Vector3d(m.At(i, 0) + m.At(0, i), m.At(i, 1) + m.At(1, i), m.At(i, 2) + m.At(2, i));
        column = i switch { 0 => column with { X = column.X - 2 * cosine }, 1 => column with { Y = column.Y - 2 * cosine }, _ => column with { Z = column.Z - 2 * cosine } };
        if (!Unit(column, out var axis)) return new(RotationError.IndeterminateAxis);
        return new(new AxisAngle(Dot(axis, skew) < 0 ? Scale(axis, -1) : axis, Math.Atan2(sine, cosine)));
    }

    /// <summary>The chosen primary row follows the first vector. The secondary row lies in their plane
    /// and has positive dot product with the second vector. Rows map input coordinates into this frame.</summary>
    public static RotationResult<Matrix3d> FromTwoVectors(Vector3d primary, CartesianAxis a, Vector3d inPlane, CartesianAxis b) =>
        FromTwoVectors(primary, a, inPlane, b, legacy: false);

    internal static RotationResult<Matrix3d> FromTwoVectors(Vector3d primary, CartesianAxis a, Vector3d inPlane, CartesianAxis b, bool legacy)
    {
        if (!Enum.IsDefined(a) || !Enum.IsDefined(b) || a == b) return new(RotationError.InvalidAxes);
        if (!Unit(primary, out var first) || !Unit(inPlane, out var plane)) return new(RotationError.InvalidInput);
        var normal = Cross(first, plane);
        if (legacy)
        {
            if (Length(normal) <= Resolution || !Unit(normal, out var oldNormal)) return new(RotationError.CollinearDirections);
            return BuildFrame(first, a, oldNormal, b, null);
        }

        var p = ScaleByExponent(primary);
        var q = ScaleByExponent(inPlane);
        var scaledNormal = new Vector3d(DifferenceOfProducts(p.Y, q.Z, p.Z, q.Y), DifferenceOfProducts(p.Z, q.X, p.X, q.Z),
            DifferenceOfProducts(p.X, q.Y, p.Y, q.X));
        Vector3d reference;
        if (Length(scaledNormal) > Resolution * Length(p) * Length(q) && Unit(scaledNormal, out reference))
        {
            // Preserve the arithmetic of previously successful version 2 records.
            if (Unit(normal, out var previous) && Distance(previous, reference) <= ReconstructionTolerance)
            {
                var candidate = BuildFrame(first, a, previous, b, reference);
                if (candidate.Value.HasValue) return candidate;
            }
        }
        else if (!ExactUnitNormal(primary, inPlane, out reference))
            return new(RotationError.CollinearDirections);
        return BuildFrame(first, a, reference, b, reference);
    }

    private static RotationResult<Matrix3d> BuildFrame(Vector3d first, CartesianAxis a, Vector3d normal, CartesianAxis b, Vector3d? reference)
    {
        if (!Unit(Cross(normal, first), out var second)) return new(RotationError.CollinearDirections);
        var third = Cross(first, second);
        if (reference is { } target && !(Distance(third, target) <= ReconstructionTolerance))
            return new(RotationError.CollinearDirections);
        var rows = new Vector3d[3];
        rows[(int)a] = first;
        rows[(int)b] = second;
        rows[3 - (int)a - (int)b] = ((int)a + 1) % 3 == (int)b ? third : Scale(third, -1);
        var frame = new Matrix3d(rows[0], rows[1], rows[2]);
        return reference.HasValue && !Valid(frame) ? new(RotationError.CollinearDirections) : new(frame);
    }

    // Finite binary64 inputs are integers in units of 2^-1074. Form their minors
    // exactly when the fast path cannot resolve the plane, then normalize together.
    private static bool ExactUnitNormal(Vector3d p, Vector3d q, out Vector3d normal)
    {
        var px = SubnormalUnits(p.X); var py = SubnormalUnits(p.Y); var pz = SubnormalUnits(p.Z);
        var qx = SubnormalUnits(q.X); var qy = SubnormalUnits(q.Y); var qz = SubnormalUnits(q.Z);
        var x = py * qz - pz * qy;
        var y = pz * qx - px * qz;
        var z = px * qy - py * qx;
        var largest = BigInteger.Max(BigInteger.Abs(x), BigInteger.Max(BigInteger.Abs(y), BigInteger.Abs(z)));
        int shift = Math.Max(0, (int)largest.GetBitLength() - 64);
        double Component(BigInteger n) => n.Sign * (double)(BigInteger.Abs(n) >> shift);
        return Unit(new(Component(x), Component(y), Component(z)), out normal);
    }

    private static BigInteger SubnormalUnits(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(Math.Abs(value));
        int exponent = (int)(bits >> 52);
        ulong mantissa = bits & 0x000f_ffff_ffff_ffffUL;
        BigInteger units = exponent == 0 ? mantissa : (BigInteger)((1UL << 52) | mantissa) << (exponent - 1);
        return value < 0 ? -units : units;
    }

    private static Vector3d ScaleByExponent(Vector3d v)
    {
        int exponent = Math.ILogB(Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z))));
        return new(Math.ScaleB(v.X, -exponent), Math.ScaleB(v.Y, -exponent), Math.ScaleB(v.Z, -exponent));
    }

    private static double DifferenceOfProducts(double a, double b, double c, double d)
    {
        double cd = c * d;
        return Math.FusedMultiplyAdd(a, b, -cd) + Math.FusedMultiplyAdd(-c, d, cd);
    }
}
