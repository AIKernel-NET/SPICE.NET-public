using System.Runtime.InteropServices;
using System.Text;
using SpiceNet.Core;

namespace SpiceNet.Cspice;

/// <summary>C ABI of the NAIF Toolkit. Instances live exclusively in a one-batch child process.</summary>
internal sealed class NativeToolkit : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate IntPtr ToolkitVersion(string item);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate void ErrorSetting(string op, int length, string setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Failed();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate void GetMessage(string option, int length, [Out] StringBuilder message);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Reset();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate void Load(string file, out int handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Unload(int handle);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate void GeometricState(int target, double et, string frame, int observer,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 6)] double[] state, out double lightTime);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ConicState([In, MarshalAs(UnmanagedType.LPArray, SizeConst = 8)] double[] elements,
        double et, [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 6)] double[] state);

    private readonly IntPtr library;
    private readonly Failed failed;
    private readonly GetMessage getMessage;
    private readonly Reset reset;
    private readonly Load load;
    private readonly Unload unload;
    private readonly GeometricState geometricState;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private delegate void ApparentState(int target, double et, string frame, string correction, int observer,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 6)] double[] state, out double lightTime);
    private ApparentState? apparentState;
    private readonly ConicState conicState;
    internal string Version { get; }

    internal static NativeToolkit Open(string fullPath)
    {
        IntPtr library;
        try { library = NativeLibrary.Load(fullPath); }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or FileLoadException)
        {
            throw new SpkException("CspiceLibraryLoadFailed", $"Could not load the CSPICE shared library ({ex.GetType().Name}).");
        }
        try { return new NativeToolkit(library); }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    private NativeToolkit(IntPtr library)
    {
        this.library = library;
        T Export<T>(string name) where T : Delegate
        {
            if (!NativeLibrary.TryGetExport(library, name, out var address))
                throw new SpkException("CspiceEntryPointMissing", $"The shared library does not export {name}.");
            return Marshal.GetDelegateForFunctionPointer<T>(address);
        }
        Version = Marshal.PtrToStringAnsi(Export<ToolkitVersion>("tkvrsn_c")("TOOLKIT")) ?? "";
        if (Version != CspiceSpkProvider.SupportedVersion)
            throw new SpkException("CspiceVersionMismatch", $"Expected {CspiceSpkProvider.SupportedVersion}; obtained '{Version}'.");
        failed = Export<Failed>("failed_c");
        reset = Export<Reset>("reset_c");
        getMessage = Export<GetMessage>("getmsg_c");
        load = Export<Load>("spklef_c");
        unload = Export<Unload>("spkuef_c");
        geometricState = Export<GeometricState>("spkgeo_c");
        conicState = Export<ConicState>("conics_c");
        Export<ErrorSetting>("erract_c")("SET", 0, "RETURN");
        Check();
        Export<ErrorSetting>("errprt_c")("SET", 0, "NONE");
        Check();
    }

    internal int LoadSpk(string file)
    {
        load(file, out int handle);
        Check();
        return handle;
    }

    internal void UnloadSpk(int handle)
    {
        unload(handle);
        Check();
    }

    internal void Evaluate(int target, int observer, double et, SpkCorrection correction, double[] state)
    {
        if (correction == SpkCorrection.NONE) geometricState(target, et, "J2000", observer, state, out _);
        else
        {
            if (apparentState is null)
            {
                if (!NativeLibrary.TryGetExport(library, "spkez_c", out var address))
                    throw new SpkException("CspiceEntryPointMissing", "The shared library does not export spkez_c.");
                apparentState = Marshal.GetDelegateForFunctionPointer<ApparentState>(address);
            }
            string mode = SpkKernel.CorrectionName(correction);
            apparentState(target, et, "J2000", mode, observer, state, out _);
        }
        Check();
    }

    internal void Propagate(double[] elements, double et, double[] state)
    {
        conicState(elements, et, state);
        Check();
    }

    private void Check()
    {
        if (failed() == 0) return;
        var message = new StringBuilder(256);
        getMessage("SHORT", message.Capacity, message);
        reset();
        var detail = message.ToString();
        throw new SpkException(detail == "SPICE(SPKINSUFFDATA)" ? "OutsideSpkCoverage" : "CspiceEvaluationFailed", detail);
    }

    public void Dispose() => NativeLibrary.Free(library);
}
