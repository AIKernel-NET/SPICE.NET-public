using SpiceNet.Core;

internal static class TleChecks
{
    // NOAA 14, CelesTrak's published standard-format example.
    internal const string First = "1 23455U 94089A   97320.90946019  .00000140  00000-0  10191-3 0  2621";
    internal const string Second = "2 23455  99.0090 272.6745 0008546 223.1686 136.8816 14.11711747148495";

    internal static void Run()
    {
        string two = First + "\n" + Second;
        var parsed = TleParser.Parse(two).Elements ?? throw new InvalidOperationException("NOAA 14 parse failed");
        var named = TleParser.Parse("NOAA 14\r\n" + two + "\r\n").Elements;
        var epoch = new DateTimeOffset(1997, 11, 16, 0, 0, 0, TimeSpan.Zero).AddTicks(90_946_019L * 8640);
        if (named != (parsed with { Name = "NOAA 14" }) || parsed.EpochUtc != epoch ||
            parsed.BStar != 0.00010191 || parsed.Eccentricity != 0.0008546)
            throw new InvalidOperationException("TLE parse did not preserve fixed-column elements");
        Check(First[..68] + "0", Second, "TleLine1ChecksumMismatch");
        Check(First, Second[..68] + "0", "TleLine2ChecksumMismatch");
        Check(First, Replace(Second, 2, "12345"), "TleSatelliteMismatch");
        Check(Replace(First, 20, "366"), Second, "InvalidTleEpoch");
        Check(First, Replace(Second, 8, "181.0000"), "InvalidTleInclination");
        Check(First, Replace(Second, 17, "360.0000"), "InvalidTleRightAscension");
        Check(First, Replace(Second, 52, " 0.00000000"), "InvalidTleMeanMotion");
        Check(First, Replace(Second, 26, "X005466"), "InvalidTleEccentricity");
        Check(Replace(First, 62, "4"), Second, "UnsupportedTleEphemeris");
        if (TleParser.Parse(Replace(First, 2, "A1234") + "\n" + Replace(Second, 2, "A1234")).Elements?.SatelliteNumber != "A1234")
            throw new InvalidOperationException("Alpha-5 catalog number");
        if (TleParser.Parse(Replace(First, 2, "00005") + "\n" + Replace(Second, 2, "    5")).Elements?.SatelliteNumber != "00005")
            throw new InvalidOperationException("Numeric catalog number must use a stable five-digit form.");
        var dayZero = TleParser.Parse(Replace(First, 18, "98000.50000000") + "\n" + Second).Elements;
        if (dayZero?.EpochUtc != new DateTimeOffset(1997, 12, 31, 12, 0, 0, TimeSpan.Zero))
            throw new InvalidOperationException("TLE day 000.5 epoch");
        Console.WriteLine("PASS  TLE review: opposite padding resolves to catalog 00005; 98000.5 = 1997-12-31T12:00:00Z");
        Console.WriteLine("PASS  TLE: NOAA 14 2/3 lines, UTC epoch ticks, both checksums, catalog identity, fixed columns and element ranges");
    }

    private static void Check(string a, string b, string expected)
    {
        var result = TleParser.Parse(a + "\n" + b);
        if (result.Error != expected || result.Elements is not null)
            throw new InvalidOperationException($"Expected {expected}, received {result.Error}");
    }

    private static string Replace(string line, int offset, string field)
    {
        string prefix = line[..offset] + field + line[(offset + field.Length)..68];
        return prefix + (prefix.Sum(c => char.IsAsciiDigit(c) ? c - '0' : c == '-' ? 1 : 0) % 10);
    }
}
