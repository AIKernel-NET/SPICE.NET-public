using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SpiceNet.Core;

internal static class ReplayOutputHash
{
    internal static string Position(Vector3d value)
    {
        Span<byte> bytes = stackalloc byte[24];
        WriteComponents(bytes, value);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal static string Coordinate(CoordinateRepresentation representation, Vector3d value)
    {
        Span<byte> bytes = stackalloc byte[28];
        BinaryPrimitives.WriteInt32BigEndian(bytes, (int)representation);
        WriteComponents(bytes[4..], value);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static void WriteComponents(Span<byte> bytes, Vector3d value)
    {
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value.X);
        BinaryPrimitives.WriteDoubleBigEndian(bytes[8..], value.Y);
        BinaryPrimitives.WriteDoubleBigEndian(bytes[16..], value.Z);
    }

    internal static string Time(TimeValue value)
    {
        Span<byte> bytes = stackalloc byte[28];
        BinaryPrimitives.WriteInt32BigEndian(bytes, (int)value.Scale);
        if (value.Utc is { } utc)
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes[4..], utc.Date.DayNumber);
            BinaryPrimitives.WriteInt32BigEndian(bytes[8..], utc.Hour);
            BinaryPrimitives.WriteInt32BigEndian(bytes[12..], utc.Minute);
            BinaryPrimitives.WriteInt32BigEndian(bytes[16..], utc.Second);
            BinaryPrimitives.WriteInt32BigEndian(bytes[20..], utc.Nanosecond);
            BinaryPrimitives.WriteInt32BigEndian(bytes[24..], utc.PicosecondRemainder);
        }
        else
        {
            bytes = bytes[..16];
            BinaryPrimitives.WriteInt64BigEndian(bytes[4..], value.Nanoseconds!.Value);
            BinaryPrimitives.WriteInt32BigEndian(bytes[12..], value.PicosecondRemainder);
        }
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
