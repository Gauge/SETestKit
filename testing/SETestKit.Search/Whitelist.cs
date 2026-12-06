using System.Reflection;
using System.Text.RegularExpressions;

namespace SETestKit.Search;

/// <summary>
/// Evaluates Space Engineers mod script whitelist rules from MDK2's embedded modwhitelist.dat
/// (the exact same whitelist used by <c>setk check</c>).
/// </summary>
internal sealed class ModWhitelist
{
    private readonly HashSet<(string Namespace, string Assembly)> namespaces = new();
    private readonly HashSet<(string Type, string Assembly)> allMembers = new();
    private readonly HashSet<(string Type, string Assembly)> typeOnly = new();
    private readonly HashSet<(string Type, string Member, string Assembly)> members = new();

    private ModWhitelist() { }

    internal static ModWhitelist Load()
    {
        string dllPath = Path.Combine(AppContext.BaseDirectory, "Mal.Mdk2.ModAnalyzers.dll");
        if (!File.Exists(dllPath))
            throw new SearchError($"whitelist assembly not found: {dllPath}");

        var assembly = Assembly.LoadFile(dllPath);
        using Stream stream = assembly.GetManifestResourceStream("modwhitelist.dat")
            ?? throw new SearchError("modwhitelist.dat resource not found in Mal.Mdk2.ModAnalyzers.dll");
        using var reader = new StreamReader(stream);

        var list = new ModWhitelist();
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            string entry = line.Trim();
            if (entry.Length == 0 || entry.StartsWith("//", StringComparison.Ordinal))
                continue;
            int comma = entry.LastIndexOf(", ", StringComparison.Ordinal);
            if (comma <= 0)
                continue;
            string key = entry[..comma].Trim();
            string asm = entry[(comma + 2)..].Trim();

            if (key.EndsWith(".*", StringComparison.Ordinal))
            {
                list.namespaces.Add((key[..^2], asm));
            }
            else if (key.EndsWith("+*", StringComparison.Ordinal))
            {
                list.allMembers.Add((NormalizeTypeKey(key[..^2]), asm));
            }
            else if (key.Contains('('))
            {
                // Method member: Full.Type.MethodName<T>(...)
                string beforeParen = key[..key.IndexOf('(')];
                string stripped = StripGenericArgs(beforeParen);
                int dot = stripped.LastIndexOf('.');
                if (dot > 0)
                    list.members.Add((NormalizeTypeKey(stripped[..dot]), stripped[(dot + 1)..], asm));
            }
            else
            {
                // Either a type-only entry (e.g. Sandbox.Game.Gui.MyHud) or a property/field/event
                // (e.g. Sandbox.Game.Gui.MyHud.BlockInfo). Add as typeOnly AND as (parent, member)
                // so both type lookup and member lookup match cleanly.
                string norm = NormalizeTypeKey(key);
                list.typeOnly.Add((norm, asm));
                int dot = norm.LastIndexOf('.');
                if (dot > 0)
                    list.members.Add((norm[..dot], norm[(dot + 1)..], asm));
            }
        }
        return list;
    }

    internal bool IsAllowed(Symbol symbol, IEnumerable<string> definingAssemblies)
    {
        string metaType = symbol.Type;
        string ns = NamespaceOf(metaType);
        string dottedType = metaType.Replace('+', '.');

        foreach (string asm in definingAssemblies)
        {
            if (namespaces.Contains((ns, asm)))
                return true;
            if (allMembers.Contains((dottedType, asm)))
                return true;
            if (symbol.Member == null)
            {
                if (typeOnly.Contains((dottedType, asm)))
                    return true;
            }
            else
            {
                string memberName = symbol.Member;
                int dot = memberName.LastIndexOf('.');
                string shortMember = dot >= 0 ? memberName[(dot + 1)..] : memberName;
                if (members.Contains((dottedType, memberName, asm)) ||
                    (shortMember != memberName && members.Contains((dottedType, shortMember, asm))))
                    return true;
            }
        }
        return false;
    }

    private static string NamespaceOf(string metadataTypeName)
    {
        int plus = metadataTypeName.IndexOf('+');
        string outer = plus >= 0 ? metadataTypeName[..plus] : metadataTypeName;
        int dot = outer.LastIndexOf('.');
        return dot > 0 ? outer[..dot] : "";
    }

    // Convert Roslyn generic syntax like MyTuple<T1, T2> into metadata arity form MyTuple`2.
    private static string NormalizeTypeKey(string key) =>
        Regex.Replace(key, @"<([^<>]+)>", m => "`" + (m.Groups[1].Value.Count(c => c == ',') + 1));

    private static string StripGenericArgs(string text) =>
        Regex.Replace(text, @"<[^<>]*>$", "");
}
