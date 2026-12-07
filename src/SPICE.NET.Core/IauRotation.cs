using System.Collections.Immutable;
using System.Globalization;

namespace SpiceNet.Core;

public static partial class TextPck
{
    /// <summary>Passive J2000 to body-fixed orientation at ET seconds past J2000 TDB.</summary>
    public static Matrix3d J2000ToIau(TextKernelPool pool, int body, double et) =>
        J2000ToIau(pool, body, et, archivedRemainder: false);

    internal static Matrix3d J2000ToIau(TextKernelPool pool, int body, double et, bool archivedRemainder)
    {
        if (!double.IsFinite(et)) throw new TextKernelException(TextKernelError.InvalidQuery, "ET must be finite.");
        int system = body switch { >= 100 and <= 999 => body / 100, >= 10000 and <= 99999 => body / 10000, _ => body };
        string prefix = "BODY" + system.ToString(CultureInfo.InvariantCulture) + "_";
        double jd = ReferenceConstant(pool, prefix, "JED_EPOCH", 2451545);
        if (ReferenceConstant(pool, prefix, "REF_FRAME", 1) != 1)
            throw new TextKernelException(TextKernelError.UnsupportedPckFrame, prefix + "CONSTANTS_REF_FRAME");
        double elapsed = et - (jd - 2451545) * 86400;
        double ra = EvaluatePolynomial(pool, body, PckQuantity.PoleRa, elapsed);
        double dec = EvaluatePolynomial(pool, body, PckQuantity.PoleDec, elapsed);
        double meridian = EvaluatePolynomial(pool, body, PckQuantity.PrimeMeridian, elapsed);
        string nutation = "BODY" + body.ToString(CultureInfo.InvariantCulture) + "_NUT_PREC_";
        var raAmplitudes = Optional(pool, nutation + "RA");
        var decAmplitudes = Optional(pool, nutation + "DEC");
        var meridianAmplitudes = Optional(pool, nutation + "PM");
        int used = Math.Max(raAmplitudes.Length, Math.Max(decAmplitudes.Length, meridianAmplitudes.Length));
        const double radians = Math.PI / 180;
        if (used != 0)
        {
            var angles = pool.Numbers(prefix + "NUT_PREC_ANGLES");
            string degreeName = prefix + "MAX_PHASE_DEGREE";
            double degree = pool.Contains(degreeName) ? pool.Numbers(degreeName, 1)[0] : 1;
            if (degree is not (1 or 2 or 3)) throw new TextKernelException(TextKernelError.InvalidValue, degreeName);
            int width = (int)degree + 1;
            if (angles.Length % width != 0 || angles.Length / width > 200 || used > angles.Length / width)
                throw new TextKernelException(TextKernelError.InvalidValue, prefix + "NUT_PREC_ANGLES");
            double centuries = elapsed / (36525d * 86400d);
            double raSum = 0, decSum = 0, meridianSum = 0;
            for (int i = 0; i < used; i++)
            {
                int start = i * width;
                double angle = angles[start] + centuries * angles[start + 1];
                if (width > 2) angle += centuries * centuries * angles[start + 2];
                if (width > 3) angle += centuries * centuries * centuries * angles[start + 3];
                var (sin, cos) = Math.SinCos(angle * radians);
                if (i < raAmplitudes.Length) raSum += raAmplitudes[i] * sin;
                if (i < decAmplitudes.Length) decSum += decAmplitudes[i] * cos;
                if (i < meridianAmplitudes.Length) meridianSum += meridianAmplitudes[i] * sin;
            }
            ra += raSum;
            dec += decSum;
            meridian += meridianSum;
        }
        double w = meridian * radians;
        // N0067 tisbod calls f2c d_mod after converting W to radians.
        double reduced = archivedRemainder ? w % Math.Tau : w - Math.Truncate(w / Math.Tau) * Math.Tau;
        var result = RotationGeometry.FromEuler(CartesianAxis.Z, CartesianAxis.X, CartesianAxis.Z,
            new(reduced, Math.PI / 2 - dec * radians, Math.PI / 2 + ra * radians));
        return result.Value ?? throw new TextKernelException(TextKernelError.InvalidValue, "PCK orientation");
    }

    public static Matrix3d IauToJ2000(TextKernelPool pool, int body, double et) => J2000ToIau(pool, body, et).Transpose();

    private static ImmutableArray<double> Optional(TextKernelPool pool, string name) =>
        pool.Contains(name) ? pool.Numbers(name) : [];

    private static double ReferenceConstant(TextKernelPool pool, string prefix, string suffix, double fallback)
    {
        string full = prefix + "CONSTANTS_" + suffix, abbreviated = prefix + "CONSTS_" + suffix;
        if (pool.Contains(full) && pool.Contains(abbreviated))
            throw new TextKernelException(TextKernelError.InvalidValue, full + " and " + abbreviated);
        return pool.Contains(full) ? pool.Numbers(full, 1)[0] :
            pool.Contains(abbreviated) ? pool.Numbers(abbreviated, 1)[0] : fallback;
    }
}
