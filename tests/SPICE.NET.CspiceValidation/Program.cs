using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SpiceNet.Core;
using SpiceNet.Cspice;

if (args.Length != 4)
{
    Console.Error.WriteLine("Usage: LIBRARY DE440S OLD_VERSION_FIXTURE MISSING_EXPORT_FIXTURE");
    return 2;
}
string library = Path.GetFullPath(args[0]), asset = Path.GetFullPath(args[1]);
string oldVersion = Path.GetFullPath(args[2]), missingExport = Path.GetFullPath(args[3]);
byte[] data = File.ReadAllBytes(asset);
var kernel = SpkKernel.Open(data);
var options = new OrbitalEngineOptions(OrbitalEngine.Cspice, OrbitalDispatch.Direct, 1, 64);
ImmutableArray<SpkQuery> queries = [new(301, 399, 1, 0), new(399, 301, 1, 3600)];
var provider = new CspiceSpkProvider(library);
var baseline = kernel.EvaluateBatch(queries, options, provider, default);
using var nativeFile = File.OpenRead(library);
var expected = new CspiceIdentity(CspiceIdentity.SupportedToolkitVersion, Convert.ToHexString(SHA256.HashData(nativeFile)));
Check(baseline.IsSuccess && baseline.Provenance.Cspice == expected, "version and exact library SHA-256");

var temp = Directory.CreateTempSubdirectory("spicenet-abi-check-");
try
{
    string absent = Path.Combine(temp.FullName, "absent"), invalid = Path.Combine(temp.FullName, "invalid");
    File.WriteAllText(invalid, "not a native shared library");
    foreach (var (path, code) in new[] { (absent, "CspiceLibraryNotFound"), (invalid, "CspiceLibraryLoadFailed"),
        (oldVersion, "CspiceVersionMismatch"), (missingExport, "CspiceEntryPointMissing") })
        Reject(code, () => kernel.EvaluateBatch(queries, options, new CspiceSpkProvider(path), default));
    Reject("CspiceKernelHashMismatch", () => provider.Evaluate(data, new string('0', 64), queries, default));

    // Bind the original file, then replace only the test copy. The worker must check
    // the bytes it actually opens before even querying the toolkit version.
    string selected = Path.Combine(temp.FullName, Path.GetFileName(library));
    File.Copy(library, selected);
    var configured = new CspiceSpkProvider(selected);
    var pinnedSpk = configured.BindSpkReplay(expected) ?? throw new InvalidOperationException("SPK pin not accepted");
    var pinnedOrbit = configured.BindOrbitReplay(expected) ?? throw new InvalidOperationException("Orbit pin not accepted");
    File.Copy(oldVersion, selected, overwrite: true);
    Check(configured.BindSpkReplay(expected) is null && configured.BindOrbitReplay(expected) is null,
        "changed DLL rejected at binding");
    Reject("ReplayEnvironmentMismatch", () => pinnedSpk.Evaluate(data, kernel.Sha256, queries, default));
    Reject("ReplayEnvironmentMismatch", () => pinnedOrbit.EvaluateOrbits([new(new(4, 0, 0, 0, 0, 0, 0), 0, 4)], default));
}
finally { temp.Delete(recursive: true); }

ImmutableArray<SpkQuery> outside = [new(301, 399, 1, 1e12)];
Reject("UnsupportedSpkFrame", () => kernel.EvaluateBatch([new(301, 399, 2, 0)], options, provider, default));
Reject("InvalidSpkEpoch", () => kernel.EvaluateBatch([new(301, 399, 1, double.NaN)], options, provider, default));
Reject("OutsideSpkCoverage", () => kernel.EvaluateBatch(outside, options, provider, default));

// Set a pending error and open an SPK in the *calling process*. A child must neither
// inherit that error nor reset the caller's status or unload its kernel.
IntPtr original = NativeLibrary.Load(library);
T Get<T>(string name) where T : Delegate =>
    Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(original, name));
var errorAction = Get<Setting>("erract_c");
var errorPrint = Get<Setting>("errprt_c");
var failed = Get<Failed>("failed_c");
var reset = Get<Reset>("reset_c");
var evaluate = Get<State>("spkgeo_c");
var unload = Get<Unload>("spkuef_c");
errorAction("SET", 0, "RETURN");
errorPrint("SET", 0, "NONE");
Get<Load>("spklef_c")(asset, out int handle);
Check(failed() == 0, "caller kernel loaded");
var callerState = new double[6];
evaluate(301, 1e12, "J2000", 399, callerState, out _);
Check(failed() != 0, "caller pending error established");
try
{
    var jobs = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
    {
        if (i == 0)
            Reject("OutsideSpkCoverage", () => kernel.EvaluateBatch(outside, options, provider, default));
        else
        {
            var result = kernel.EvaluateBatch(queries, options, provider, default);
            Check(result.Provenance.Cspice == expected && SameBits(result.Outputs, baseline.Outputs), "parallel worker");
        }
    })).ToArray();
    await Task.WhenAll(jobs);
    Check(failed() != 0, "caller error was preserved");
    reset();
    evaluate(301, 0, "J2000", 399, callerState, out _);
    var earthMoon = baseline.Outputs[0];
    var parentState = new SpkState(new(callerState[0], callerState[1], callerState[2]),
        new(callerState[3], callerState[4], callerState[5]));
    Check(failed() == 0 && SameBits([parentState], [earthMoon]), "caller kernel was preserved");
    Check(SameBits(kernel.EvaluateBatch(queries, options, provider, default).Outputs, baseline.Outputs), "recovered batch");
}
finally
{
    reset();
    unload(handle);
    NativeLibrary.Free(original);
}
Console.WriteLine($"PASS four concurrent batches and caller kernel/error isolation; version={expected.ToolkitVersion} SHA-256={expected.LibrarySha256}");
return 0;

static bool SameBits(ImmutableArray<SpkState> left, ImmutableArray<SpkState> right)
{
    static IEnumerable<long> Bits(SpkState s)
    {
        foreach (var v in new[] { s.PositionKm, s.VelocityKmPerSecond })
            foreach (var x in new[] { v.X, v.Y, v.Z }) yield return BitConverter.DoubleToInt64Bits(x);
    }
    return left.SelectMany(Bits).SequenceEqual(right.SelectMany(Bits));
}

static void Check(bool condition, string test)
{
    if (!condition) throw new InvalidOperationException(test);
}

static void Reject(string code, Action action)
{
    try { action(); }
    catch (SpkException ex) when (ex.Code == code)
    {
        Console.WriteLine($"PASS rejected {code}");
        return;
    }
    throw new InvalidOperationException($"Expected {code}.");
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
internal delegate void Setting(string op, int length, string value);
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Failed();
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Reset();
[UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
internal delegate void Load(string file, out int handle);
[UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Unload(int handle);
[UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
internal delegate void State(int target, double et, string frame, int observer,
    [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 6)] double[] state, out double lightTime);
