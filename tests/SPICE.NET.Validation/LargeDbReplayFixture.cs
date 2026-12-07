using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpiceNet.Core;
using SpiceNet.Data;

// Opt-in fixture generator for large_db_replay_smoke.py. All set and calculation witnesses come from the public APIs.
internal static class LargeDbReplayFixture
{
    private const int Size = (int)DbSetManager.DefaultMaxSetBytes + 1;
    private static readonly DateTimeOffset TargetUtc = new(1997, 11, 17, 0, 0, 0, TimeSpan.Zero);

    internal static async Task WriteAsync(string directory)
    {
        string storePath = Path.Combine(directory, "store");
        var store = new KernelAssetStore(storePath, Size);
        byte[] tle = Encoding.ASCII.GetBytes(TleChecks.First + "\n" + TleChecks.Second + "\n");
        using var tleStream = new MemoryStream(tle);
        var orbital = await RegisterAsync(store, "tle", tleStream);
        // A zero-filled file avoids allocating a second large source buffer for registration.
        using var filler = new FileStream(Path.Combine(directory, "padding"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose);
        filler.SetLength(Size - tle.Length);
        var padding = await RegisterAsync(store, "padding", filler);

        var manager = new DbSetManager(storePath, Size, maxSetBytes: Size);
        var manifest = new DbSetManifest("large-set", "v1", [orbital, padding]);
        var registered = await manager.RegisterAsync(manifest);
        var receipt = registered.Registration ?? throw new InvalidOperationException(registered.Error);
        var loaded = await manager.LoadAsync(manifest.Id, manifest.Version, receipt.SetSha256, TargetUtc);
        var set = loaded.Replay ?? throw new InvalidOperationException(loaded.Error);
        if (set.Payloads.Sum(bytes => bytes.Length) != Size) throw new InvalidOperationException("Wrong fixture size.");
        await WriteRecordAsync(directory, "load.json", set);
        var result = DbCalculator.Calculate(set, new(Sgp4: new(Sgp4GravityModel.Wgs72)), maxSetBytes: Size);
        await WriteRecordAsync(directory, "calculation.json", result.Replay ?? throw new InvalidOperationException(result.Error));
        Console.WriteLine($"Generated load and SGP4 calculation records with {Size} embedded asset bytes.");
    }

    private static async Task<DbSetMember> RegisterAsync(KernelAssetStore store, string role, Stream input)
    {
        string digest = Convert.ToHexString(await SHA256.HashDataAsync(input));
        input.Position = 0;
        var pin = new KernelPin(role, "v1", new Uri($"https://example.org/tests/{role}"), digest);
        var result = await store.RegisterAsync(pin, input, TargetUtc);
        if (result.Status != KernelStoreStatus.Success) throw new InvalidOperationException(result.Status.ToString());
        return new(role, pin, TargetUtc.AddDays(-2), TargetUtc.AddDays(2));
    }

    private static async Task WriteRecordAsync<T>(string directory, string name, T record)
    {
        using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write);
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() } };
        await JsonSerializer.SerializeAsync(stream, record, json);
    }
}
