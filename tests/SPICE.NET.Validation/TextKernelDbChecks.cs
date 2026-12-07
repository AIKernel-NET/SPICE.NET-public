using System.Security.Cryptography;
using System.Text;
using SpiceNet.Data;

internal static class TextKernelDbChecks
{
    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync()
    {
        TextKernelArchiveChecks.Run();
        var work = Directory.CreateTempSubdirectory("spice-text-db-");
        try
        {
            var store = new KernelAssetStore(work.FullName, 4096);
            var manager = new DbSetManager(work.FullName, 4096);
            var epoch = DateTimeOffset.UnixEpoch;
            var members = new List<DbSetMember>();
            async Task Add(string role, string id, string kernel, string version = "1")
            {
                var pin = await DbSetChecks.Register(store, id, version, kernel);
                members.Add(new(role, pin, epoch, epoch));
            }
            async Task<DbSetReplay> Load(string version)
            {
                var registration = await manager.RegisterAsync(new("text", version, [.. members]));
                Check(registration.Error == null, $"register: {registration.Error}");
                var result = await manager.LoadAsync("text", version, registration.Registration!.SetSha256, epoch);
                return result.Replay ?? throw new InvalidOperationException(result.Error);
            }
            const string meta = "KPL/MK\n\\begindata\n";
            const string control = "KERNELS_TO_LOAD=('p/first')\n";
            string first = "KPL/FK\n" + new string('a', 500) + "\n\\begindata\nX += 'a'\n";
            await Add("z-first", "p/first", first);
            await Add("a-last", "p/last", "KPL/FK\n\\begindata\nX += 'b'\n");
            await Add("plan", "plan", meta + "PATH_SYMBOLS=('P')\nPATH_VALUES=('p+' '/')\n" +
                "KERNELS_TO_LOAD=('$Pfi+' 'rst' '$Plast' '$Pfirst' '$Pfirst' '$Pfirst' '$Pfirst')\n");
            await Add("missing", "missing", meta + "KERNELS_TO_LOAD=('absent')\n");
            await Add("nested", "nested", meta + "KERNELS_TO_LOAD=('plan')\n");
            await Add("hidden", "hidden", "\\begindata\n" + control);
            await Add("indirect", "indirect", meta + "KERNELS_TO_LOAD=('hidden')\n");
            await Add("general", "general", meta + "X=1\n" + control);
            await Add("increment", "increment", meta + "X+=1\n" + control);
            var db = await Load("1");
            var query = new TextKernelQuery(TextKernelOperation.Variable, Name: "X");
            var plan = new TextKernelSelection(MetaKernelRole: "plan");
            int maxAsset = db.Payloads.Max(p => p.Length);
            int physical = db.Payloads.Sum(p => p.Length);
            int ordered = 5 * first.Length + db.Payloads[0].Length; // a-last precedes all other roles.
            var limits = new TextKernelLimits(maxAsset, ordered);
            var calculation = TextKernelCalculation.Evaluate(db, plan, query, limits: limits);
            var record = calculation.Replay ?? throw new InvalidOperationException(calculation.Error);
            Check(record.SchemaVersion == 3 && record.Limits == limits &&
                calculation.Value!.Strings.SequenceEqual(["a", "b", "a", "a", "a", "a"]) &&
                record.ResolvedMembers.Select(x => x.Role).SequenceEqual(["z-first", "a-last", "z-first", "z-first", "z-first", "z-first"]),
                "MK expanded names, continuation, declared order and repeats");
            Check(physical < ordered && record.Reproduce(physical).Error == null, "archive budget independent of repeated reads");
            Check(TextKernelCalculation.Evaluate(db, plan, query, limits: limits with { OrderedBytes = ordered - 1 }).Error == "ResourceLimit" &&
                TextKernelCalculation.Evaluate(db, plan, query, limits: limits with { PerAssetBytes = maxAsset - 1 }).Error == "ResourceLimit",
                "independent exact byte limits");
            var direct = new TextKernelSelection(["z-first"]);
            Check(TextKernelCalculation.Evaluate(db, direct, query, limits: null).Error == "ResourceLimit" &&
                TextKernelCalculation.Evaluate(db, direct, new(), limits: null).Error == "InvalidQuery", "null limit error order");
            Check(TextKernelCalculation.Evaluate(db, direct, query, limits: limits with { OrderedBytes = first.Length - 1 }).Error == "ResourceLimit",
                "single selection also consumes ordered bytes");
            foreach (string role in new[] { "missing", "nested", "indirect", "general", "increment" })
                Check(TextKernelCalculation.Evaluate(db, new(MetaKernelRole: role), query).Error == "InvalidSelection", role);
            Check(TextKernelCalculation.Evaluate(db, new(["hidden"]), query).Error == "InvalidSelection", "disguised MK selected directly");
            const string oddHeader = "KPL/MK\u00a0\n\\begindata\n";
            var oddPin = await DbSetChecks.Register(store, "p/odd", "1", Encoding.Latin1.GetBytes(oddHeader + control));
            members.Add(new("odd", oddPin, epoch, epoch));
            await Add("via-odd", "via-odd", meta + "KERNELS_TO_LOAD=('p/odd')\n");
            var bounded = await Load("boundary");
            Check(TextKernelCalculation.Evaluate(bounded, new(["odd"]), query).Error == "InvalidSelection" &&
                TextKernelCalculation.Evaluate(bounded, new(MetaKernelRole: "via-odd"), query).Error == "InvalidSelection" &&
                TextKernelCalculation.Evaluate(bounded, new(MetaKernelRole: "odd"), query).Value!.Strings.SequenceEqual(["a"]),
                "Latin-1 MK header in direct, nested and explicit selections");
            var invalidMk = Encoding.Latin1.GetBytes(oddHeader + "X=1\n");
            foreach (Action parse in new Action[] { () => SpiceNet.Core.TextKernelPool.Parse(invalidMk),
                () => SpiceNet.Core.TextKernelPool.ReadOrdered([Encoding.ASCII.GetBytes(first), invalidMk]) })
            {
                try { parse(); throw new InvalidOperationException("Core accepted invalid MK assignment"); }
                catch (SpiceNet.Core.TextKernelException ex) when (ex.Code == SpiceNet.Core.TextKernelError.InvalidSelection) { }
            }
            var smallRole = new TextKernelSelection(["a-last"]);
            var smallLimits = new TextKernelLimits(db.Payloads[0].Length, ordered);
            var small = TextKernelCalculation.Evaluate(bounded, smallRole, query, smallLimits);
            Check(small.Replay?.Reproduce().Value?.Strings.SequenceEqual(["b"]) == true, "unselected large member");
            Check(TextKernelCalculation.Evaluate(bounded, direct, query, smallLimits).Error == "ResourceLimit" &&
                TextKernelCalculation.Evaluate(bounded, plan, query, smallLimits).Error == "ResourceLimit" &&
                TextKernelCalculation.Evaluate(bounded, new(MetaKernelRole: "odd"), query,
                    limits with { PerAssetBytes = oddHeader.Length + control.Length }).Error == "ResourceLimit",
                "selected single member, MK itself and MK target are capped");
            Check(small.Replay!.Reproduce(bounded.Payloads.Sum(bytes => bytes.Length) - 1).Error == "SetSizeLimitExceeded",
                "unselected members still consume physical budget");
            await Add("other-version", "p/first", first, "2");
            Check(TextKernelCalculation.Evaluate(await Load("2"), plan, query).Error == "InvalidSelection", "ambiguous MK ID");
            var swapped = record.ResolvedMembers.ToArray();
            (swapped[0], swapped[1]) = (swapped[1], swapped[0]);
            var repinned = record.ResolvedMembers.ToArray();
            repinned[0] = repinned[0] with { Pin = repinned[0].Pin with { Version = "2" } };
            foreach (var forged in new[] { record with { ResolvedMembers = swapped }, record with { ResolvedMembers = repinned },
                record with { Limits = limits with { OrderedBytes = ordered + 1 } },
                record with { Limits = limits with { PerAssetBytes = maxAsset + 1 } } })
                Check(forged.Reproduce().Error == "ReplayMismatch", "forged record");
            Check((record with { Limits = null }).Reproduce().Error == "InvalidReplay", "missing limits");
            Check((record with { Limits = limits with { OrderedBytes = int.MaxValue } }).Reproduce().Error == "InvalidReplay",
                "out-of-range recorded policy");
            Check(TextKernelCalculation.Evaluate(db with { Payloads = [] }, plan, new(TextKernelOperation.Radii, Spacecraft: -42)).Error ==
                "InvalidQuery", "invalid query precedes DB verification");
            Check(ExpectedVariableDigest(record, calculation.Value!, false) == record.ExpectedSha256, "stable operation name in digest");
            var legacy = record with { SchemaVersion = 1, AlgorithmVersion = "meridian-text-pool/1", Limits = null,
                ExpectedSha256 = ExpectedVariableDigest(record, calculation.Value!, true) };
            Check(legacy.Reproduce().Replay?.ExpectedSha256 == legacy.ExpectedSha256, "original numeric operation digest");
            Console.WriteLine("PASS  synthetic MK resolution, query precedence, independent byte budgets and named Replay digest");
        }
        finally { work.Delete(recursive: true); }
    }

    private static string ExpectedVariableDigest(TextKernelCalculationReplay record, SpiceNet.Core.KernelVariable value, bool legacy)
    {
        // Encode a fixed query independently of the production enum converter.
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(legacy ? "meridian-text-pool/1" : "meridian-text-pool/3");
        writer.Write(record.Database.OutputSha256);
        writer.Write("plan");
        writer.Write(record.ResolvedMembers.Length);
        foreach (var member in record.ResolvedMembers) writer.Write(member.Role);
        if (!legacy)
        {
            writer.Write(record.Limits!.PerAssetBytes);
            writer.Write(record.Limits.OrderedBytes);
        }
        writer.Write(legacy
            ? """{"Operation":0,"Name":"X","Body":null,"Spacecraft":null,"Number":null,"Reading":null}"""
            : """{"Operation":"Variable","Name":"X","Body":null,"Spacecraft":null,"Number":null,"Reading":null}""");
        writer.Write(false);
        writer.Write(value.Strings.Length);
        foreach (string item in value.Strings) writer.Write(item);
        writer.Flush();
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }
}
