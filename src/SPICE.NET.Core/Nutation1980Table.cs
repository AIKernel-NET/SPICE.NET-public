using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SpiceNet.Core;

public enum NutationTableStatus { Success, UnexpectedSize, HashMismatch, InvalidTable }

/// <summary>The complete, version-pinned IERS 1996 table 5.1 (IAU 1980, all 106 harmonics).</summary>
public sealed class Nutation1980Table
{
    public const string Id = "IERS-1996-table-5.1";
    public const string Version = "Orekit-13.0-51ff8007";
    public const string Source = "https://raw.githubusercontent.com/CS-SI/Orekit/51ff800771e25879c30e65d19af05c88f0f90fc4/src/main/resources/assets/org/orekit/IERS-conventions/1996/tab5.1.txt";
    public const string Sha256 = "584C2FD400A65495C49C396B62D6C80199564219E11A72F94B2DB41B1199632C";
    public const int Length = 8386;
    public const int TermCount = 106;

    internal readonly record struct Term(int Moon, int Sun, int Latitude, int Elongation, int Node,
        double Longitude, double LongitudeRate, double Obliquity, double ObliquityRate);
    internal ImmutableArray<Term> Terms { get; }
    private Nutation1980Table(ImmutableArray<Term> terms) => Terms = terms;

    public static NutationTableStatus Load(ReadOnlySpan<byte> content, out Nutation1980Table? table)
    {
        table = null;
        if (content.Length != Length) return NutationTableStatus.UnexpectedSize;
        byte[] bytes = content.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != Sha256) return NutationTableStatus.HashMismatch;
        var terms = ImmutableArray.CreateBuilder<Term>(TermCount);
        using var reader = new StringReader(Encoding.UTF8.GetString(bytes));
        var culture = CultureInfo.InvariantCulture;
        while (reader.ReadLine() is string line)
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 10 || !int.TryParse(fields[0], culture, out int moon)) continue;
            terms.Add(new Term(moon, int.Parse(fields[1], culture), int.Parse(fields[2], culture),
                int.Parse(fields[3], culture), int.Parse(fields[4], culture), double.Parse(fields[6], culture),
                double.Parse(fields[7], culture), double.Parse(fields[8], culture), double.Parse(fields[9], culture)));
        }
        if (terms.Count != TermCount) return NutationTableStatus.InvalidTable;
        table = new Nutation1980Table(terms.MoveToImmutable());
        return NutationTableStatus.Success;
    }
}
