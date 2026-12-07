using System.Text.Json;
using System.Text.Json.Serialization;
using SpiceNet.Core;
using SpiceNet.Data;

internal static class TextKernelArchiveChecks
{
    private sealed record Issued(string Name, TextKernelCalculationReplay Record, KernelVariable Output);
    private sealed record Rejected(string Name, string DatabaseFrom, TextKernelSelection Selection, TextKernelQuery Query, string Error);
    private sealed record Corpus(Issued[] Success, Rejected[] Rejected);

    internal static void Run()
    {
        using var stream = typeof(TextKernelArchiveChecks).Assembly.GetManifestResourceStream("fixtures.text-kernel-archives.json")!;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new JsonStringEnumConverter<TextKernelOperation>(allowIntegerValues: false), new DbUtcConverter() }
        };
        var fixtures = JsonSerializer.Deserialize<Corpus>(stream, options)!;
        var issued = fixtures.Success.ToDictionary(item => item.Name);
        string[] expectedNames = ["v1-tdt-forward", "v1-tdt-reverse", "v1-mk-pck", "v1-control",
            "v1-three-PoleRa", "v1-three-PrimeMeridian", "v2-header-direct", "v2-header-indirect"];
        if (!issued.Keys.ToHashSet().SetEquals(expectedNames)) throw new InvalidOperationException("archived success coverage");
        foreach (var item in fixtures.Success)
        {
            var result = item.Record.Reproduce();
            if (result.Replay?.ExpectedSha256 != item.Record.ExpectedSha256 || result.Value is not { } value ||
                !value.Numbers.Select(BitConverter.DoubleToInt64Bits).SequenceEqual(item.Output.Numbers.Select(BitConverter.DoubleToInt64Bits)) ||
                !value.Strings.SequenceEqual(item.Output.Strings))
                throw new InvalidOperationException($"{item.Name}: output or digest differs ({result.Error})");
        }
        if (!fixtures.Rejected.Select(item => (item.Query.Body, item.Query.Operation)).ToHashSet().SetEquals(
            [(2, TextKernelOperation.PoleRa), (2, TextKernelOperation.PrimeMeridian),
             (4, TextKernelOperation.PoleRa), (4, TextKernelOperation.PrimeMeridian)]))
            throw new InvalidOperationException("archived refusal coverage");
        foreach (var item in fixtures.Rejected)
        {
            // These original requests produced an error and never had an output digest.
            var database = issued[item.DatabaseFrom].Record.Database;
            var result = TextKernelCalculation.Calculate(database, item.Selection, item.Query, DbSetManager.DefaultMaxSetBytes, null, 1);
            if (item.Error != "InvalidValue" || result.Error != item.Error || result.Replay != null || result.Value != null)
                throw new InvalidOperationException($"{item.Name}: expected old CLI refusal, got {result.Error}");
        }
        var missingOperation = issued["v1-three-PoleRa"].Record with { Query = new() };
        if (missingOperation.Reproduce().Error != "InvalidReplay") throw new InvalidOperationException("schema 1 unspecified operation");
        Console.WriteLine("PASS  historical CLI fixtures: eight issued outputs and digests, four rejected PCK requests");
    }
}
