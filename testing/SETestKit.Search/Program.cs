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

            var game = new GameCode(images, ModWhitelist.Load());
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

internal sealed class GameCode
{
    private readonly List<Image> images;
    private readonly TypeLocation[] types;
    private readonly ILookup<string, string> typeAssemblies;
    private readonly ModWhitelist whitelist;

    internal GameCode(List<Image> images, ModWhitelist whitelist)
    {
        this.images = images;
        this.whitelist = whitelist;
        types = images.SelectMany(image => image.Reader.TypeDefinitions
            .Select(handle => new TypeLocation(image, handle))
            .Where(type => type.Name != "<Module>")).ToArray();
        typeAssemblies = types.ToLookup(t => t.Name, t => t.Image.AssemblyName, StringComparer.Ordinal);
    }

    internal int Names(string query, int limit)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var symbols = types.SelectMany(t => t.Symbols()).Distinct().ToArray();
        string Text(Symbol symbol, string word) =>
            word.Contains('.') || word.Contains("::") || word.Contains('+') ? symbol.Qualified : symbol.Name;
        var matches = symbols.Where(s => words.All(w => Text(s, w).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(s => words.Length == 1 && Program.IgnoreCase.Equals(Text(s, words[0]), words[0]))
            .ThenBy(s => s.Member != null)
            .ThenByDescending(s => Text(s, words[0]).StartsWith(words[0], StringComparison.OrdinalIgnoreCase))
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
        var roots = MatchingTypes(query).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        if (roots.Count == 0)
            throw MissingType(query);
        var children = types.SelectMany(type => type.Parents().Select(parent => (parent, type.Name)))
            .ToLookup(link => link.parent, link => link.Name, StringComparer.Ordinal);
        var descendants = Reachable(roots, parent => children[parent]);
        descendants.ExceptWith(roots);
        return PrintSorted(descendants.Select(name => new Symbol("type", name)), limit, TargetList(roots));
    }

    internal int Uses(string query, int limit)
    {
        string[] parts = query.Split("::", 2, StringSplitOptions.None);
        var targets = MatchingTypes(parts[0]);
        if (parts.Length == 1 && targets.Length == 0)
        {
            int dot = query.LastIndexOf('.');
            if (dot > 0)
            {
                targets = MatchingTypes(query[..dot]);
                if (targets.Length != 0)
                    parts = new[] { query[..dot], query[(dot + 1)..] };
            }
        }
        string? member = parts.Length == 2 ? parts[1] : targets.Length == 0 ? query : null;
        IEnumerable<TypeLocation> owners = targets;
        if (parts.Length == 2)
        {
            if (targets.Length == 0)
                throw MissingType(parts[0]);
            var definitions = types.ToLookup(t => t.Name, StringComparer.Ordinal);
            owners = Reachable(targets.Select(t => t.Name), name => definitions[name].SelectMany(t => t.Parents()))
                .SelectMany(name => definitions[name]);
        }
        else if (member != null)
        {
            owners = types;
        }

        var targetTypes = targets.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var targetMembers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var labels = new HashSet<string>(targetTypes, StringComparer.Ordinal);
        if (member != null)
        {
            labels.Clear();
            foreach (var owner in owners)
            {
                var names = owner.Members(includeAccessors: true).Where(s => Program.IgnoreCase.Equals(s.Member, member))
                    .Select(s => s.Member!).ToHashSet(StringComparer.Ordinal);
                if (names.Count == 0)
                    continue;
                if (!targetMembers.TryGetValue(owner.Name, out var references))
                    targetMembers.Add(owner.Name, references = new HashSet<string>(StringComparer.Ordinal));
                foreach (string name in names)
                    labels.Add(owner.Name + "::" + name);
                references.UnionWith(names);
                owner.AddAccessors(names, references);
            }
            if (targetMembers.Count == 0)
            {
                string kind = parts.Length == 2 ? "member" : "type or member";
                string scope = parts.Length == 2 ? $" in {TargetList(targetTypes)} or its ancestors" : "";
                var candidates = parts.Length == 2 ? owners.SelectMany(t => t.Members()) : types.SelectMany(t => t.Symbols());
                throw new SearchError($"no {kind} '{member}'{scope}{Suggestions(member, candidates)}");
            }
        }
        var matches = new HashSet<Symbol>();
        foreach (Image image in images)
        {
            var references = new References(image, targetTypes, targetMembers);
            references.Find(matches);
        }
        string description = TargetList(labels);
        if (parts.Length == 2 && !targetTypes.SetEquals(targetMembers.Keys))
        {
            var scopes = targetTypes.Select(name => name + "::" + member).ToArray();
            description = $"{TargetList(scopes)} (declared in {TargetList(targetMembers.Keys)})";
        }
        return PrintSorted(matches, limit, description);
    }

    private SearchError MissingType(string name) =>
        new($"no type '{name}'{Suggestions(name, types.Select(t => new Symbol("type", t.Name)))}");

    private static HashSet<string> Reachable(IEnumerable<string> roots, Func<string, IEnumerable<string>> neighbors)
    {
        var seen = roots.ToHashSet(StringComparer.Ordinal);
        var pending = new Queue<string>(seen);
        while (pending.TryDequeue(out string? current))
            foreach (string neighbor in neighbors(current))
                if (seen.Add(neighbor))
                    pending.Enqueue(neighbor);
        return seen;
    }

    private TypeLocation[] MatchingTypes(string name)
    {
        if (name.Contains('.'))
        {
            var exact = types.Where(t => Program.IgnoreCase.Equals(t.Name, name)).ToArray();
            if (exact.Length != 0)
                return exact;
        }
        string topLevel = "." + name, nested = "+" + name;
        return types.Where(t => Program.IgnoreCase.Equals(t.Name, name) ||
            t.Name.EndsWith(topLevel, StringComparison.OrdinalIgnoreCase) ||
            t.Name.EndsWith(nested, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private int PrintSorted(IEnumerable<Symbol> matches, int limit, string description) =>
        Print(matches.OrderBy(s => s.Qualified, StringComparer.Ordinal).ThenBy(s => s.Kind, StringComparer.Ordinal).ToArray(), limit, description);

    private static string TargetList(IReadOnlyCollection<string> targets) =>
        string.Join(", ", targets.Order(StringComparer.Ordinal).Take(3)) + (targets.Count > 3 ? $", +{targets.Count - 3} more" : "");

    private int Print(Symbol[] matches, int limit, string? description = null)
    {
        foreach (Symbol match in matches.Take(limit))
        {
            string status = whitelist.IsAllowed(match, typeAssemblies[match.Type]) ? "allowed" : "forbidden";
            Console.WriteLine($"{match} [{status}]");
        }
        Console.WriteLine($"{matches.Length} matches" + (description == null ? "" : $" for {description}") +
            (matches.Length > limit ? $" (showing {limit}, see more with --limit or --all)" : ""));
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
        yield return new Symbol("type", Name);
        foreach (var member in Members())
            yield return member;
    }

    internal IEnumerable<Symbol> Members(bool includeAccessors = false)
    {
        string type = Name;
        TypeDefinition definition = Reader.GetTypeDefinition(Handle);
        var accessors = includeAccessors ? null : Accessors().Select(a => a.Method).ToHashSet();
        foreach (var h in definition.GetMethods())
            if (accessors == null || !accessors.Contains(h))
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
        foreach (var (propertyOrEvent, method) in Accessors())
            if (!method.IsNil && requested.Contains(Reader.GetString(propertyOrEvent)))
                names.Add(Reader.GetString(Reader.GetMethodDefinition(method).Name));
    }

    private IEnumerable<(StringHandle Name, MethodDefinitionHandle Method)> Accessors()
    {
        TypeDefinition definition = Reader.GetTypeDefinition(Handle);
        foreach (var h in definition.GetProperties())
        {
            var property = Reader.GetPropertyDefinition(h);
            var accessors = property.GetAccessors();
            yield return (property.Name, accessors.Getter);
            yield return (property.Name, accessors.Setter);
            foreach (var other in accessors.Others)
                yield return (property.Name, other);
        }
        foreach (var h in definition.GetEvents())
        {
            var evt = Reader.GetEventDefinition(h);
            var accessors = evt.GetAccessors();
            yield return (evt.Name, accessors.Adder);
            yield return (evt.Name, accessors.Remover);
            yield return (evt.Name, accessors.Raiser);
            foreach (var other in accessors.Others)
                yield return (evt.Name, other);
        }
    }
}
