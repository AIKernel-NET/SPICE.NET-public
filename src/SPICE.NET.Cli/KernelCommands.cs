using System.Globalization;
using SpiceNet.Data;

internal static class KernelCommands
{
    internal static async Task<int> RunAsync(string[] args)
    {
        string command = args[0];
        if (args.Length != (command == "asset-register" ? 9 : 7) || !TryOpenStore(args, out var store, out var pin))
            return CliOutput.Fail(command, "InvalidArguments");
        KernelStoreResult response;
        if (command == "asset-fetch")
        {
            using var client = new HttpClient();
            response = await store.FetchAsync(pin, client);
        }
        else if (command == "asset-register")
        {
            string[] formats = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"];
            if (!DateTimeOffset.TryParseExact(args[8], formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var acquired))
                return CliOutput.Fail(command, "InvalidArguments");
            try
            {
                using var source = File.OpenRead(args[7]);
                response = await store.RegisterAsync(pin, source, acquired);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { response = new(KernelStoreStatus.SourceUnavailable, Cause: ex); }
        }
        else
        {
            var loaded = await store.LoadAsync(pin);
            response = loaded.Result;
        }
        if (response.Status != KernelStoreStatus.Success)
            return Failure(command, response);
        return CliOutput.Success(new { schemaVersion = 1, ok = true, command, registration = response.Registration });
    }

    internal static int Failure(string command, KernelStoreResult response)
    {
        return CliOutput.Failure(new { schemaVersion = 1, ok = false, command, error = response.Status.ToString(),
            category = response.Category?.ToString().ToLowerInvariant(), causes = Causes(response.Cause) });
    }

    internal static IEnumerable<object> Causes(Exception? cause)
    {
        for (; cause != null; cause = cause.InnerException)
        {
            int? httpStatus = cause is HttpRequestException { StatusCode: { } status } ? (int)status : null;
            string message = cause switch
            {
                FileNotFoundException => "Source or stored file is missing.",
                DirectoryNotFoundException => "Directory is missing.",
                UnauthorizedAccessException => "Access denied.",
                EndOfStreamException => "Stream ended unexpectedly.",
                HttpRequestException => "HTTP request failed.",
                OperationCanceledException => "Operation cancelled or timed out.",
                IOException => "I/O operation failed.",
                _ => "Operation failed."
            };
            yield return new { type = cause.GetType().Name, message, cause.HResult, httpStatus };
        }
    }

    internal static bool TryOpenStore(string[] args, out KernelAssetStore store, out KernelPin pin)
    {
        store = null!;
        pin = null!;
        if (args.Length < 7 || string.IsNullOrWhiteSpace(args[1]) ||
            !Uri.TryCreate(args[4], UriKind.Absolute, out var uri) ||
            !int.TryParse(args[6], NumberStyles.None, CultureInfo.InvariantCulture, out int maxBytes) ||
            maxBytes <= 0 || maxBytes > Array.MaxLength)
            return false;
        try { store = new KernelAssetStore(args[1], maxBytes); }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
        pin = new KernelPin(args[2], args[3], uri, args[5]);
        return true;
    }
}
