using System.Text;
using SpiceNet.Core;

namespace SpiceNet.Data;

public sealed record TextKernelSelection(string[]? Roles = null, string? MetaKernelRole = null);
public sealed record ResolvedTextKernel(string Role, KernelPin Pin);

internal static class TextKernelResolver
{
    internal static int[] Resolve(DbSetReplay db, TextKernelSelection selection, long orderedBytes, int perAssetBytes, int schema)
    {
        var members = db.Registration.Manifest.Members;
        int Role(string role)
        {
            int index = Array.FindIndex(members, m => m.Role == role);
            return index >= 0 ? index : throw Invalid(role);
        }
        byte[] SelectedAsset(int index)
        {
            var bytes = db.Payloads[index];
            if (bytes.Length > perAssetBytes)
                throw new TextKernelException(TextKernelError.ResourceLimit, members[index].Role);
            return bytes;
        }
        if (selection.MetaKernelRole == null)
        {
            if (selection.Roles is not [{ } role]) throw Invalid("single role or meta-kernel required");
            int index = Role(role);
            var bytes = SelectedAsset(index);
            if (TextKernelPool.IsMetaKernel(bytes, schema < 3)) throw Invalid("select an MK by metaKernelRole");
            if (bytes.Length > orderedBytes)
                throw new TextKernelException(TextKernelError.ResourceLimit, "ordered kernels");
            return [index];
        }
        if (selection.Roles != null) throw Invalid("conflicting selections");
        byte[] meta = SelectedAsset(Role(selection.MetaKernelRole));
        if (!TextKernelPool.IsMetaKernel(meta, schema < 3)) throw Invalid("expected KPL/MK");
        var pool = TextKernelPool.ReadOrdered([meta], schema == 1);
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        if (pool.Contains("PATH_SYMBOLS") || pool.Contains("PATH_VALUES"))
        {
            var keys = pool.Strings("PATH_SYMBOLS");
            var values = Continued(pool.Strings("PATH_VALUES")).ToArray();
            if (keys.Length != values.Length) throw Invalid("PATH_SYMBOLS / PATH_VALUES");
            for (int i = 0; i < keys.Length; i++)
                if (keys[i].Length == 0 || keys[i].Any(char.IsWhiteSpace) || values[i].Length == 0 ||
                    !symbols.TryAdd(keys[i], values[i])) throw Invalid("invalid path symbol");
        }
        var indices = new List<int>();
        long total = 0;
        foreach (string entry in Continued(pool.Strings("KERNELS_TO_LOAD")))
        {
            string name = Expand(entry, symbols);
            if (name.Length is 0 or > 255 || name.Any(char.IsWhiteSpace)) throw Invalid("invalid asset name");
            int index = Array.FindIndex(members, m => m.Pin.Id == name);
            if (index < 0 || Array.FindIndex(members, index + 1, m => m.Pin.Id == name) >= 0)
                throw Invalid("missing or ambiguous registered asset: " + name);
            var bytes = SelectedAsset(index);
            if (TextKernelPool.IsMetaKernel(bytes, schema < 3)) throw Invalid("nested meta-kernel");
            total += bytes.Length;
            if (total > orderedBytes || indices.Count >= DbSetManager.DefaultMaxMembers)
                throw new TextKernelException(TextKernelError.ResourceLimit, "ordered kernels");
            indices.Add(index);
        }
        if (indices.Count == 0) throw Invalid("empty kernel list");
        return [.. indices];
    }

    private static IEnumerable<string> Continued(IEnumerable<string> fragments)
    {
        var text = new StringBuilder();
        bool more = false;
        foreach (string fragment in fragments)
        {
            more = fragment.EndsWith('+');
            text.Append(more ? fragment[..^1] : fragment);
            if (text.Length > 255) throw Invalid("name too long");
            if (more) continue;
            yield return text.ToString();
            text.Clear();
        }
        if (more) throw Invalid("unfinished continuation");
    }

    private static string Expand(string entry, Dictionary<string, string> symbols)
    {
        var expanded = new StringBuilder();
        for (int i = 0; i < entry.Length; i++)
        {
            if (entry[i] != '$') expanded.Append(entry[i]);
            else
            {
                int length = Math.Min(80, entry.Length - i - 1);
                string? value = null;
                while (length > 0 && !symbols.TryGetValue(entry.Substring(i + 1, length), out value)) length--;
                if (length == 0) throw Invalid("unknown path symbol");
                expanded.Append(value);
                i += length;
            }
            if (expanded.Length > 255) throw Invalid("expanded name too long");
        }
        return expanded.ToString();
    }

    private static TextKernelException Invalid(string detail) => new(TextKernelError.InvalidSelection, detail);
}
