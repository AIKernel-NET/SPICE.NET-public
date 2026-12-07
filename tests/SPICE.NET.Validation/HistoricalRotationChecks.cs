using System.Text.Json;
using System.Text.Json.Nodes;
using SpiceNet.Core;

internal static class HistoricalRotationChecks
{
    public static void Run()
    {
        const string oldVersion = "naif-lsk-nanoseconds/1";
        var tt = TimeValue.Uniform(TimeScale.Tt, 134509952570000000);
        var input = new Vector3d(5102.5096, 6123.01152, 6378.1363);
        var precession = Precession1976.Transform(input, tt, PrecessionDirection.J2000ToMod).Replay!;
        var legacy = JsonSerializer.SerializeToNode(precession)!.AsObject();
        legacy.Remove("SchemaVersion");
        legacy.Remove("ExpectedPositionBits");
        legacy.Remove("ExpectedOutputSha256");
        legacy.Remove("TtPicosecondRemainder");
        legacy["Epoch"]!.AsObject().Remove("PicosecondRemainder");
        legacy["TimeAlgorithmVersion"] = oldVersion;
        var record = legacy.Deserialize<PrecessionReplay>()!;
        // Obtained by building the original direct-TT implementation and running the two public transforms on .NET 10 x64.
        Require(Encoding(record.Reproduce().Position) == "40B3E6076DA3CCB4 40B7EFDEF5AE98C7 40B8EC3F759E4E67", "precession bits");
        Require(record.SchemaVersion == 1 && record.ExpectedPositionBits == null, "legacy record has no output witness");
        Require((record with { TimeAlgorithmVersion = "unknown" }).Reproduce().Error == PrecessionError.ReplayMismatch &&
            (record with { Epoch = tt with { PicosecondRemainder = 1 } }).Reproduce().Error == PrecessionError.ReplayMismatch &&
            (precession with { TimeAlgorithmVersion = oldVersion }).Reproduce().Error == PrecessionError.ReplayMismatch,
            "unknown time algorithm, fractional TT and changed current-schema stamp");

        var table = NutationChecks.Fixture();
        var nutation = Nutation1980.Transform(input, tt, NutationDirection.ModToTod, table).Replay!;
        legacy = JsonSerializer.SerializeToNode(nutation)!.AsObject();
        legacy.Remove("SchemaVersion");
        legacy.Remove("ExpectedOutputSha256");
        legacy.Remove("TtPicosecondRemainder");
        legacy["Epoch"]!.AsObject().Remove("PicosecondRemainder");
        legacy["TimeAlgorithm"] = oldVersion;
        var nutationRecord = legacy.Deserialize<NutationReplay>()!;
        Require(Encoding(nutationRecord.Reproduce(table).Position) == "40B3EEFEBB7B3676 40B7EA81B43E3808 40B8EA3B89C89494", "nutation bits");
        var lsk = LskChecks.Fixture();
        var utc = TimeValue.FromUtc(new UtcLabel(new DateOnly(2004, 4, 6), 7, 51, 28, 386000000));
        var converted = Nutation1980.Transform(input, utc, NutationDirection.ModToTod, table, lsk).Replay!;
        Require((converted with { TimeAlgorithm = oldVersion }).Reproduce(table, lsk).Error == NutationError.ReplayMismatch,
            "historical records that invoked the old time conversion are refused");
        Console.WriteLine("PASS  historical direct TT: precession and nutation match all 6 original output component encodings; old conversion, unknown version and fractional TT refused");
    }

    private static string Encoding(Vector3d? result) => result is not { } v ? "" :
        $"{BitConverter.DoubleToUInt64Bits(v.X):X16} {BitConverter.DoubleToUInt64Bits(v.Y):X16} {BitConverter.DoubleToUInt64Bits(v.Z):X16}";

    private static void Require(bool check, string name)
    {
        if (!check) throw new InvalidOperationException("Historical rotation check failed: " + name);
    }
}
