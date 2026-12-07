using System.Security.Cryptography;
using System.Text;
using SpiceNet.Core;

internal static class LskChecks
{
    internal const string Digest = "678E32BDB5A744117A467CD9601CD6B373F0E9BC9BBDE1371D5EEE39600A039B";
    private static readonly DateOnly Start = new(1972, 1, 1);
    private static readonly DateOnly End = new(2025, 12, 31);
    private static readonly Uri Source = new("https://naif.jpl.nasa.gov/pub/naif/generic_kernels/lsk/naif0012.tls");

    internal static byte[] Bytes()
    {
        using var resource = typeof(LskChecks).Assembly.GetManifestResourceStream("fixtures.naif0012.tls")
            ?? throw new InvalidOperationException("Missing offline NAIF LSK fixture.");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        return buffer.ToArray();
    }

    internal static LeapSecondsKernel Fixture()
    {
        var status = LeapSecondsKernel.Load("NAIF-LSK", "naif0012", Source, Digest, Start, End, Bytes(), out var lsk);
        return lsk ?? throw new InvalidOperationException($"naif0012.tls registration failed: {status}");
    }

    internal static void Run()
    {
        var lsk = Fixture();
        byte[] bytes = Bytes();
        Check(bytes.Length == 5257 && lsk.Sha256 == Digest && lsk.Entries.Length == 28, "identity and row count");
        Check(lsk.DeltaTA == 32.184 && lsk.K == 0.001657 && lsk.EB == 0.01671 &&
            lsk.M0 == 6.239996 && lsk.M1 == 1.99096871e-7, "official model constants");
        foreach (var row in lsk.Entries)
        {
            Check(lsk.TryGetTaiMinusUtc(row.EffectiveDate, out int offset) && offset == row.TaiMinusUtcSeconds, "effective day lookup");
            if (row.EffectiveDate == Start) continue;
            var yesterday = row.EffectiveDate.AddDays(-1);
            Check(lsk.TryGetTaiMinusUtc(yesterday, out int before) && before == offset - 1 &&
                lsk.TryGetDeltaAtEndOfDay(yesterday, out int step) && step == 1, "offset before transition");
        }
        Check(!lsk.TryGetTaiMinusUtc(Start.AddDays(-1), out _) && !lsk.TryGetDeltaAtEndOfDay(End.AddDays(1), out _),
            "coverage limits");
        Check(lsk.TryGetTaiMinusUtc(End, out int last) && last == 37 &&
            lsk.TryGetDeltaAtEndOfDay(End, out int noStep) && noStep == 0, "last trusted day");
        var shortEnd = new DateOnly(2016, 12, 31);
        var status = LeapSecondsKernel.Load("NAIF-LSK", "historical", Source, Digest, Start, shortEnd, bytes, out var limited);
        Check(status == LskStatus.Success && limited!.TryGetDeltaAtEndOfDay(shortEnd, out int leap) && leap == 1 &&
            !limited.TryGetTaiMinusUtc(shortEnd.AddDays(1), out _), "positive leap at inclusive coverage end");

        status = LeapSecondsKernel.Load("NAIF-LSK", "bad-pin", Source, new string('A', 64), Start, End, bytes, out var invalid);
        Check(status == LskStatus.HashMismatch && invalid is null, "digest mismatch");
        status = LeapSecondsKernel.Load("NAIF-LSK", "limited", Source, Digest, Start, End, bytes, out invalid, maxContentBytes: bytes.Length - 1);
        Check(status == LskStatus.ResourceLimit && invalid is null, "byte budget");
        status = LeapSecondsKernel.Load("NAIF-LSK", "bad-range", Source, Digest, Start.AddDays(-1), End, bytes, out invalid);
        Check(status == LskStatus.InvalidMetadata && invalid is null, "pre-1972 metadata");

        string original = Encoding.ASCII.GetString(bytes);
        (string From, string To)[] malformed =
        [
            ("KPL/LSK", "KPL/PCK"),
            ("DELTET/K               =", "DELTET/EB              ="),
            ("DELTET/K               =", "DELTET/K              +="),
            ("32.184", "32.0"),
            ("1.657D-3", "1D999"),
            ("1.99096871D-7", "1D308"),
            ("37,   @2017-JAN-1", "40,   @2017-JAN-1"),
            ("@2017-JAN-1", "@2015-JUL-1"),
            ("@2017-JAN-1", "@2017-JAN-2"),
            ("37,   @2017-JAN-1 )", "37, , @2017-JAN-1 )"),
            ("37,   @2017-JAN-1 )", "37,   @2017-JAN-1"),
            ("37,   @2017-JAN-1 )", "37,   @2017-JAN-1 ) trailing")
        ];
        foreach (var (from, to) in malformed)
        {
            string changed = original.Replace(from, to, StringComparison.Ordinal);
            Check(changed != original, $"test mutation {from}");
            status = LoadSynthetic(changed, out invalid);
            Check(status == LskStatus.InvalidKernel && invalid is null, $"reject {to}");
        }

        string negative = original.Replace("37,   @2017-JAN-1", "35,   @2017-JAN-1", StringComparison.Ordinal);
        Check(LoadSynthetic(negative, out var synthetic) == LskStatus.Success &&
            synthetic!.TryGetDeltaAtEndOfDay(shortEnd, out int deletion) && deletion == -1, "synthetic negative leap");
        Console.WriteLine($"PASS  NAIF naif0012.tls: {bytes.Length} bytes, {lsk.Entries.Length} rows, 27 positive transitions, SHA-256 {Digest}");
    }

    private static LskStatus LoadSynthetic(string text, out LeapSecondsKernel? lsk)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        return LeapSecondsKernel.Load("test", "synthetic", new Uri("urn:spice:test-lsk"),
            Convert.ToHexString(SHA256.HashData(bytes)), Start, End, bytes, out lsk);
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException($"LSK check failed: {name}");
    }
}
