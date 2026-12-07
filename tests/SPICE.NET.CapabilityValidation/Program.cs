using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIKernel.Dtos.Capabilities;
using SpiceNet.Capability;
using SpiceNet.Data;

internal static class Program
{
    private static readonly string CallerHash = new('a', 64);
    private const string TimeQuery = """
        {"id":"test","version":"1","setSha256":"0000000000000000000000000000000000000000000000000000000000000000","targetUtc":"2000-01-01T12:00:00Z","query":{"target":"Tdb","maxIterations":8}}
        """;
    private static CapabilityInvocationRequest Call(string operation, string input) => new("test", "spice.net", operation,
        new Dictionary<string, string> { ["request"] = input }, null, CallerHash, new Dictionary<string, string>());

    private static async Task Fail(SpiceInvoker module, CapabilityInvocationRequest request, string expected)
    {
        var r = await module.InvokeAsync(request);
        if (r.Succeeded || r.ErrorCode != expected || r.ErrorMessage != null || r.OutputHash != null ||
            r.ReplayLogHash != null || r.Metadata.Count != 0 || r.InvocationId != request.InvocationId ||
            r.CapabilityId != request.CapabilityId) throw new Exception($"Expected {expected}, got {r.ErrorCode}.");
        Console.WriteLine($"PASS direct {request.Operation} -> {expected}");
    }

    private static async Task Main()
    {
        var module = new SpiceInvoker();
        var time = Call("spice.time", TimeQuery);
        var point = Call("spice.coordinates", """{"point":{"system":"Rectangular","x":3,"y":4,"z":-0},"target":"Latitudinal"}""");
        var positive = await module.InvokeAsync(point);
        string response = positive.Metadata["response"];
        using var json = JsonDocument.Parse(response);
        string raw = json.RootElement.GetProperty("replay").GetRawText();
        static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        if (!positive.Succeeded || Hash(raw) != positive.ReplayLogHash || positive.ReplayLogHash == CallerHash ||
            Hash(response) != positive.OutputHash) throw new Exception("Incorrect directly returned content hashes.");
        Console.WriteLine("PASS direct response and Replay digests");

        await Fail(module, point with { CapabilityId = "other" }, "InvalidArguments");
        await Fail(module, point with { Arguments = new Dictionary<string, string> { ["request"] = "{}", ["extra"] = "1" } }, "InvalidArguments");
        await Fail(module, Call("spice.window", "{"), "InvalidArguments");
        await Fail(module, Call("spice.window", new string('界', 22000)), "RequestTooLarge");
        await Fail(module, point with { Operation = "unknown" }, "UnsupportedOperation");
        var variable = Call("spice.pck", """
            {"id":"test","version":"1","setSha256":"0","targetUtc":"2000-01-01T12:00:00Z","selection":{"roles":["pck"]},"query":{"operation":"Variable","name":"X"}}
            """);
        await Fail(module, variable, "InvalidQuery");

        string? savedRoot = Environment.GetEnvironmentVariable("SPICENET_DB_ROOT");
        var directory = Directory.CreateTempSubdirectory("spice-capability-");
        try
        {
            Environment.SetEnvironmentVariable("SPICENET_DB_ROOT", null);
            await Fail(module, time, "DatabaseNotConfigured");
            Environment.SetEnvironmentVariable("SPICENET_DB_ROOT", Path.Combine(directory.FullName, "absent"));
            await Fail(module, time, "DatabaseUnavailable");
            Environment.SetEnvironmentVariable("SPICENET_DB_ROOT", directory.FullName);
            await Fail(module, time, "DatabaseUnavailable");
            Directory.CreateDirectory(Path.Combine(directory.FullName, "sets"));
            await Fail(module, time, "Missing");

            // Fault only the DB read. Exercise the public entry point, dispatcher and result builder for each case.
            string privateDetail = Path.Combine(directory.FullName, "private-member");
            foreach (var (error, code) in new (Exception, string)[] {
                (new DirectoryNotFoundException(privateDetail), "DatabaseUnavailable"),
                (new IOException(privateDetail), "DatabaseUnavailable"),
                (new UnauthorizedAccessException(privateDetail), "DatabaseUnavailable"),
                (new FormatException(privateDetail), "InternalError"),
                (new ArgumentException(privateDetail), "InternalError"),
                (new OverflowException(privateDetail), "InternalError") })
            {
                var faulty = new SpiceInvoker((_, _, _, _, _, _) => Task.FromException<DbSetResult>(error));
                await Fail(faulty, time, code);
                Console.WriteLine($"PASS {error.GetType().Name} -> {code}");
            }
            var registryFailure = new SpiceInvoker((_, _, _, _, _, _) => Task.FromResult(new DbSetResult("StorageUnavailable")));
            await Fail(registryFailure, time, "DatabaseUnavailable");
            var memberFailure = new SpiceInvoker((_, _, _, _, _, _) => Task.FromResult(new DbSetResult("StorageUnavailable", privateDetail)));
            await Fail(memberFailure, time, "StorageUnavailable");
            var stopped = new OperationCanceledException();
            var cancel = new SpiceInvoker((_, _, _, _, _, _) => Task.FromException<DbSetResult>(stopped));
            try { await cancel.InvokeAsync(time); throw new Exception("Cancellation was converted to a result."); }
            catch (OperationCanceledException e) when (ReferenceEquals(e, stopped)) { Console.WriteLine("PASS cancellation propagated"); }
        }
        finally
        {
            Environment.SetEnvironmentVariable("SPICENET_DB_ROOT", savedRoot);
            directory.Delete(recursive: true);
        }
    }
}
