using System.Text;
using SpiceNet.Core;

internal static class TextKernelChecks
{
    internal static void Run()
    {
        static TextKernelPool Parse(string text) => TextKernelPool.Parse(Encoding.ASCII.GetBytes("KPL/FK\n\\begindata\n" + text));
        var pool = Parse("A = (1 -2.5D1)\nA += 3\n" +
            "a = 'lower'\nQ = ('can''t', 'two')\nQ += 'three'\n" +
            "E = @2000-JAN-1/12:00:00\nA = ( 9\n 8 )\n\\begintext\nignored = (\n");
        if (!pool.Numbers("A").SequenceEqual(new double[] { 9, 8 }) || pool.Strings("a")[0] != "lower" ||
            !pool.Strings("Q").SequenceEqual(new[] { "can't", "two", "three" }) || pool.Numbers("E")[0] != 0)
            throw new InvalidOperationException("Kernel pool values");
        foreach (string invalid in new[] { "A = (1 'x')", "A = ('open", "A = (1", "A = NaN", "A = 1\nA += 'x'",
            "A = @not-a-date", "A = ()", "A = 1junk", "A = (1\n\\begintext", "A = (1) extra" })
        {
            try { Parse(invalid); }
            catch (TextKernelException) { continue; }
            throw new InvalidOperationException("Accepted bad kernel: " + invalid);
        }
        Console.WriteLine("PASS  text kernel assignments, dates, quotes, case, atomic parse failures");
        var dates = TextKernelPool.Parse(Encoding.ASCII.GetBytes(
            "\\begindata\nD = ( @JD2451545 @2000-001T12 @2000-01-01T12:00:00Z @2000-JAN-01/12:00:00.125 )"));
        if (!dates.Numbers("D").SequenceEqual(new[] { 0d, 0d, 0d, .125 }))
            throw new InvalidOperationException("Headerless text kernel, ordinal date, Julian date and fractional time");
        foreach (var (content, error) in new[] { ("BODY399_RADII=(1 2)", TextKernelError.InvalidValue),
            ("BODY399_RADII='x'", TextKernelError.WrongType), ("body399_radii=(1 2 3)", TextKernelError.MissingVariable) })
        {
            try { TextPck.Read(Parse(content), 399, PckQuantity.Radii); }
            catch (TextKernelException ex) when (ex.Code == error) { continue; }
            throw new InvalidOperationException("Incorrect PCK accepted");
        }
        const string clockData = """
            SCLK_DATA_TYPE_42 = 1
            SCLK01_N_FIELDS_42 = 2
            SCLK01_MODULI_42 = (1000 10)
            SCLK01_OFFSETS_42 = (0 1)
            SCLK01_OUTPUT_DELIM_42 = 2
            SCLK_PARTITION_START_42 = (10 20)
            SCLK_PARTITION_END_42 = (29 49)
            SCLK01_COEFFICIENTS_42 = (0 100 2 20 104 2)
            """;
        CheckClock(Parse(clockData));
        string[] deltet = ["DELTET/DELTA_T_A=32.184", "DELTET/K=1.657D-3", "DELTET/EB=1.671D-2",
            "DELTET/M=(6.239996 1.99096871D-7)"];
        foreach (string omitted in deltet)
        {
            var incomplete = new SpacecraftClock(Parse(clockData + "\nSCLK01_TIME_SYSTEM_42=2\n" +
                string.Join('\n', deltet.Where(s => s != omitted))), -42);
            foreach (Func<double> convert in new Func<double>[] { () => incomplete.FromEt(104), () => incomplete.ToEt(20) })
            {
                try { convert(); }
                catch (TextKernelException ex) when (ex.Code == TextKernelError.MissingVariable &&
                    ex.Message == omitted.Split('=')[0]) { continue; }
                throw new InvalidOperationException("Missing TDT coefficient: " + omitted);
            }
        }
        var longPck = Parse("BODY399_PM=(1 2 3 4)");
        if (!TextPck.Read(longPck, 399, PckQuantity.PrimeMeridian).SequenceEqual(new double[] { 1, 2, 3, 4 }))
            throw new InvalidOperationException("Raw PCK coefficients were lost");
        bool rejectedDegree = false;
        try { TextPck.EvaluatePolynomial(longPck, 399, PckQuantity.PrimeMeridian, 0); }
        catch (TextKernelException ex) when (ex.Code == TextKernelError.InvalidValue) { rejectedDegree = true; }
        if (!rejectedDegree) throw new InvalidOperationException("Unsupported PCK degree was accepted");
        foreach (var (change, expected) in new[] {
            ("SCLK_DATA_TYPE_42 = 2", TextKernelError.UnsupportedClock),
            ("SCLK01_COEFFICIENTS_42 = (0 100 5D-324)", TextKernelError.InvalidValue),
            ("SCLK01_COEFFICIENTS_42 = (1 100 2)", TextKernelError.MissingClockCorrelation),
            ("SCLK01_TIME_SYSTEM_42 = 2", TextKernelError.MissingVariable) })
        {
            try { new SpacecraftClock(Parse(clockData + "\n" + change), -42).ToEt(0); }
            catch (TextKernelException ex) when (ex.Code == expected) { continue; }
            throw new InvalidOperationException("Incorrect clock data accepted: " + change);
        }
    }

    private static void CheckClock(TextKernelPool pool)
    {
        var clock = new SpacecraftClock(pool, -42);
        if (clock.Encode("1/2:10") != 19 || clock.Encode("2/2:1") != 19 || clock.Encode("2:1") != 10 ||
            clock.Encode(" 1 / +1 : 1 ") != 0 || clock.Encode("1/1:") != 0 ||
            clock.Decode(18.5) != "2/002:01" || clock.Decode(0) != "1/001:01" ||
            clock.ToEt(20) != 104 || clock.FromEt(104) != 20 || clock.FromEt(101.5) != 7.5)
            throw new InvalidOperationException("Type 1 SCLK partitions, formatting and correlation knots");
        try { clock.ToEt(49); }
        catch (TextKernelException ex) when (ex.Code == TextKernelError.OutsideClockRange)
        { Console.WriteLine("PASS  SCLK two partitions, shared endpoint, correlation knots and bounds"); return; }
        throw new InvalidOperationException("Clock tick outside all partitions");
    }
}
