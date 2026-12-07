using System.Collections.Immutable;
using System.Globalization;

namespace SpiceNet.Core;

public enum PckQuantity { Radii, GM, PoleRa, PoleDec, PrimeMeridian }

public static partial class TextPck
{
    /// <summary>Read km, km³/s², or all published angle coefficients in ascending degree.</summary>
    public static ImmutableArray<double> Read(TextKernelPool pool, int body, PckQuantity quantity)
    {
        var (suffix, length) = quantity switch
        {
            PckQuantity.Radii => ("RADII", 3),
            PckQuantity.GM => ("GM", 1),
            PckQuantity.PoleRa => ("POLE_RA", 0),
            PckQuantity.PoleDec => ("POLE_DEC", 0),
            PckQuantity.PrimeMeridian => ("PM", 0),
            _ => throw new TextKernelException(TextKernelError.InvalidValue, "PCK quantity")
        };
        string name = "BODY" + body.ToString(CultureInfo.InvariantCulture) + "_" + suffix;
        return length == 0 ? pool.Numbers(name) : pool.Numbers(name, length);
    }

    /// <summary>Evaluate the secular angle in degrees at TDB seconds from the polynomial's reference epoch.</summary>
    public static double EvaluatePolynomial(TextKernelPool pool, int body, PckQuantity quantity, double elapsedSeconds)
    {
        if (quantity is not (PckQuantity.PoleRa or PckQuantity.PoleDec or PckQuantity.PrimeMeridian) ||
            !double.IsFinite(elapsedSeconds)) throw new TextKernelException(TextKernelError.InvalidQuery, "PCK polynomial");
        var coefficients = Read(pool, body, quantity);
        if (coefficients.Length > 3) throw new TextKernelException(TextKernelError.InvalidValue, "PCK polynomial degree");
        double t = elapsedSeconds / (quantity == PckQuantity.PrimeMeridian ? 86400d : 36525d * 86400d);
        double value = coefficients[^1];
        for (int i = coefficients.Length - 2; i >= 0; i--) value = value * t + coefficients[i];
        return double.IsFinite(value) ? value : throw new TextKernelException(TextKernelError.InvalidValue, "PCK polynomial result");
    }
}
