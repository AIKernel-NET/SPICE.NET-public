using System.Globalization;

namespace SpiceNet.Core;

internal static class CoordinateOutputBits
{
    // Each value occupies exactly 16 hex digits; an absent inverse residual occupies zero digits.
    private static string Encode(double value) => BitConverter.DoubleToUInt64Bits(value).ToString("X16", CultureInfo.InvariantCulture);
    internal static string Capture(Vector3d position) => Encode(position.X) + Encode(position.Y) + Encode(position.Z);
    internal static string Capture(GeodeticPosition g, Wgs84Cartesian c, int iterations, double? residual) =>
        Encode(g.LatitudeRad) + Encode(g.LongitudeRad) + Encode(g.HeightKm) + Encode(c.XKm) + Encode(c.YKm) +
        Encode(c.ZKm) + iterations.ToString("X8", CultureInfo.InvariantCulture) + (residual.HasValue ? Encode(residual.Value) : "");
}
