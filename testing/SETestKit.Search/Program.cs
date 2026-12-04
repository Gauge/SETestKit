using System.Reflection.Metadata;
using System.Text;

namespace SETestKit.Search;

internal static class Program
{
    internal static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string mode = args[0], query = args[2], directory = args[3];
        int limit = int.Parse(args[1]);
        var images = new List<Image>();
        try
        {
            foreach (string file in args.Skip(4))
            {
                Image? image = Image.Open(Path.Combine(directory, file));
                if (image != null)
                    images.Add(image);
            }

            var game = new GameCode(images);
            return mode switch
            {
                "names" => game.Names(query, limit),
                "uses" => game.Uses(query, limit),
                "derives" => game.Derives(query, limit),
                _ => throw new ArgumentException(mode)
            };
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or SearchError)
        {
            Console.Error.WriteLine($"setk: {ex.Message}");
            return 2;
        }
        finally
        {
            foreach (Image image in images)
                image.Dispose();
        }
    }
}

internal sealed class SearchError(string message) : Exception(message);

internal readonly record struct Symbol(string Kind, string Type, string? Member = null)
{
    internal string Qualified => Member == null ? Type : Type + "::" + Member;
    internal string Name => Member ?? Short(Type);
    internal static string Short(string name) => name[(Math.Max(name.LastIndexOf('.'), name.LastIndexOf('+')) + 1)..];
    public override string ToString() => $"{Kind} {Qualified}";
}

internal sealed class GameCode(List<Image> images)
{
    private readonly TypeLocation[] types = images.SelectMany(image => image.Reader.TypeDefinitions
        .Select(handle => new TypeLocation(image, handle))
        .Where(type => type.Name != "<Module>")).ToArray();

    internal int Names(string query, int limit)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var symbols = types.SelectMany(t => t.Symbols()).Distinct().ToArray();
        string Text(Symbol symbol, string word) =>
            word.Contains('.') || word.Contains("::") || word.Contains('+') ? symbol.Qualified : symbol.Name;
        var matches = symbols.Where(s => words.All(w => Text(s, w).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => words.Length == 1 && Program.IgnoreCase.Equals(Text(s, words[0]), words[0]) ? 0 :
                          Text(s, words[0]).StartsWith(words[0], StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(s => s.Qualified.Contains('<'))
            .ThenBy(s => s.Name.Length).ThenBy(s => s.Qualified, StringComparer.Ordinal).ThenBy(s => s.Kind, StringComparer.Ordinal)
            .ToArray();
        if (matches.Length == 0)
        {
            string[] parts = query.Split("::", 2, StringSplitOptions.TrimEntries);
            var scoped = parts.Length == 2 ? symbols.Where(s => s.Member != null &&
                (Program.IgnoreCase.Equals(s.Type, parts[0]) || Program.IgnoreCase.Equals(Symbol.Short(s.Type), parts[0]))).ToArray()
                : Array.Empty<Symbol>();
            Console.WriteLine($"0 matches for '{query}'" + (scoped.Length != 0
                ? Suggestions(parts[1], scoped)
                : Suggestions(string.Concat(words), symbols)));
            return 1;
        }
        return Print(matches, limit);
    }

    internal int Derives(string query, int limit)
    {
        string root = FindTypes(query)[0].Name;
        var children = types.SelectMany(type => type.Parents().Select(parent => (parent, type.Name)))
            .ToLookup(link => link.parent, link => link.Name, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal) { root };
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out string? parent))
            foreach (string child in children[parent])
                if (seen.Add(child))
                    pending.Enqueue(child);
        seen.Remove(root);
        return PrintSorted(seen.Select(name => new Symbol("type", name)), limit);
    }

    internal int Uses(string query, int limit)
    {
        string[] parts = query.Split("::", 2, StringSplitOptions.None);
        if (parts.Length == 1 && MatchingTypes(query).Length == 0)
        {
            int dot = query.LastIndexOf('.');
            if (dot > 0 && MatchingTypes(query[..dot]).Length != 0)
                parts = new[] { query[..dot], query[(dot + 1)..] };
        }
        var targets = FindTypes(parts[0]);
        string targetName = targets[0].Name;
        var memberNames = new HashSet<string>(StringComparer.Ordinal);
        if (parts.Length == 2)
        {
            var members = targets.SelectMany(t => t.Symbols()).Where(s => s.Member != null).ToArray();
            foreach (var symbol in members.Where(s => Program.IgnoreCase.Equals(s.Member, parts[1])))
                memberNames.Add(symbol.Member!);
            if (memberNames.Count == 0)
                throw new SearchError($"no member '{parts[1]}' in {targetName}{Suggestions(parts[1], members)}");
            var requested = new HashSet<string>(memberNames, StringComparer.Ordinal);
            foreach (var target in targets)
                target.AddAccessors(requested, memberNames);
        }
        var matches = new HashSet<Symbol>();
        foreach (Image image in images)
        {
            var references = new References(image, targetName, memberNames);
            references.Find(matches);
        }
        return PrintSorted(matches, limit);
    }

    private TypeLocation[] FindTypes(string name)
    {
        var matches = MatchingTypes(name);
        var names = matches.Select(t => t.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (names.Length == 1)
            return matches;
        if (names.Length == 0)
            throw new SearchError($"no type '{name}'{Suggestions(name, types.Select(t => new Symbol("type", t.Name)))}");
        throw new SearchError($"'{name}' matches {names.Length} types. Use a full name such as " + string.Join(", ", names.Take(5)));
    }

    private TypeLocation[] MatchingTypes(string name)
    {
        var exact = types.Where(t => Program.IgnoreCase.Equals(t.Name, name)).ToArray();
        return exact.Length != 0 ? exact : types.Where(t =>
            t.Name.EndsWith("." + name, StringComparison.OrdinalIgnoreCase) ||
            t.Name.EndsWith("+" + name, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static int PrintSorted(IEnumerable<Symbol> matches, int limit) =>
        Print(matches.OrderBy(s => s.Qualified, StringComparer.Ordinal).ThenBy(s => s.Kind, StringComparer.Ordinal).ToArray(), limit);

    private static int Print(Symbol[] matches, int limit)
    {
        foreach (Symbol match in matches.Take(limit))
            Console.WriteLine(match);
        Console.WriteLine($"{matches.Length} matches" + (matches.Length > limit ? $" (showing {limit}, see more with --limit or --all)" : ""));
        return matches.Length == 0 ? 1 : 0;
    }

    private static string Suggestions(string query, IEnumerable<Symbol> candidates)
    {
        string shortQuery = Symbol.Short(query).ToUpperInvariant();
        var names = candidates.Select(s => (s.Name, s.Qualified)).Distinct()
            .GroupBy(s => s.Name, Program.IgnoreCase)
            .Select(group => (Qualified: group.Select(s => s.Qualified).Min(StringComparer.Ordinal)!,
                Distance: Distance(shortQuery, group.Key.ToUpperInvariant())))
            .OrderBy(s => s.Distance).ThenBy(s => s.Qualified, StringComparer.Ordinal)
            .Select(s => s.Qualified).Distinct().Take(5).ToArray();
        return names.Length == 0 ? "" : $". Try {string.Join(", ", names)}";
    }

    private static int Distance(string wanted, string candidate)
    {
        // One row of the edit-distance matrix, updated from left to right.
        Span<int> row = candidate.Length < 256 ? stackalloc int[candidate.Length + 1] : new int[candidate.Length + 1];
        for (int j = 0; j < row.Length; j++)
            row[j] = j;
        for (int i = 0; i < wanted.Length; i++)
        {
            int diagonal = row[0]++;
            for (int j = 0; j < candidate.Length; j++)
            {
                int above = row[j + 1];
                row[j + 1] = Math.Min(diagonal + (wanted[i] == candidate[j] ? 0 : 1), Math.Min(above, row[j]) + 1);
                diagonal = above;
            }
        }
        return row[^1];
    }
}

internal readonly record struct TypeLocation(Image Image, TypeDefinitionHandle Handle)
{
    private MetadataReader Reader => Image.Reader;
    internal string Name => Image.Name(Handle);

    internal IEnumerable<Symbol> Symbols()
    {
        string type = Name;
        yield return new Symbol("type", type);
        TypeDefinition definition = Reader.GetTypeDefinition(Handle);
        foreach (var h in definition.GetMethods())
            yield return new Symbol("method", type, Reader.GetString(Reader.GetMethodDefinition(h).Name));
        foreach (var h in definition.GetFields())
            yield return new Symbol("field", type, Reader.GetString(Reader.GetFieldDefinition(h).Name));
        foreach (var h in definition.GetProperties())
            yield return new Symbol("property", type, Reader.GetString(Reader.GetPropertyDefinition(h).Name));
        foreach (var h in definition.GetEvents())
            yield return new Symbol("event", type, Reader.GetString(Reader.GetEventDefinition(h).Name));
    }

    internal IEnumerable<string> Parents()
    {
        TypeDefinition definition = Reader.GetTypeDefinition(Handle);
        if (!definition.BaseType.IsNil)
            yield return Image.Name(definition.BaseType);
        foreach (var h in definition.GetInterfaceImplementations())
            yield return Image.Name(Reader.GetInterfaceImplementation(h).Interface);
    }

    internal void AddAccessors(HashSet<string> requested, HashSet<string> names)
    {
        TypeDefinition definition = Reader.GetTypeDefinition(Handle);
        foreach (var h in definition.GetProperties())
        {
            var property = Reader.GetPropertyDefinition(h);
            if (!requested.Contains(Reader.GetString(property.Name)))
                continue;
            var accessors = property.GetAccessors();
            AddAccessor(accessors.Getter, names);
            AddAccessor(accessors.Setter, names);
            foreach (var other in accessors.Others)
                AddAccessor(other, names);
        }
        foreach (var h in definition.GetEvents())
        {
            var evt = Reader.GetEventDefinition(h);
            if (!requested.Contains(Reader.GetString(evt.Name)))
                continue;
            var accessors = evt.GetAccessors();
            AddAccessor(accessors.Adder, names);
            AddAccessor(accessors.Remover, names);
            AddAccessor(accessors.Raiser, names);
            foreach (var other in accessors.Others)
                AddAccessor(other, names);
        }
    }

    private void AddAccessor(MethodDefinitionHandle h, HashSet<string> names)
    {
        if (!h.IsNil)
            names.Add(Reader.GetString(Reader.GetMethodDefinition(h).Name));
    }
}
