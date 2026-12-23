using System.Globalization;
using System.Text.Json;

namespace Moav.Application.Catalog;

/// <summary>
/// Bounds the complexity of a report schema before it is prepared (contracts.md "Value semantics": bound nesting and
/// complexity). Rejected, with a "schema too complex" reason:
/// <list type="bullet">
/// <item>a cycle of in-place applications (<c>$ref</c>, <c>allOf</c>/<c>anyOf</c>/<c>oneOf</c>, <c>not</c>,
/// <c>if</c>/<c>then</c>/<c>else</c>, <c>dependentSchemas</c>) that never consumes the instance;</item>
/// <item>more than <see cref="MaxInPlaceExpansion"/> subschemas applied at one instance location;</item>
/// <item>more than <see cref="MaxExpansion"/> applications across the acyclic component graph;</item>
/// <item>recursive fan-out: a recursion through structural keywords (<c>properties</c>, <c>items</c>, ...) that applies
/// the recursive part more than once at the same nested location, for example
/// <c>{"properties":{"child":{"allOf":[{"$ref":"#"},{"$ref":"#"}]}}}</c>. Such a schema doubles validation work at
/// every nesting level of the instance.</item>
/// </list>
/// Plain structural recursion (a tree whose children each apply the root once) is allowed.
/// Unsupported <c>patternProperties</c> patterns (see <see cref="SchemaPatterns"/>) are rejected as well.
/// </summary>
internal static class SchemaComplexity
{
    /// <summary>Maximum number of subschema applications at one instance location.</summary>
    public const long MaxInPlaceExpansion = 1_000;

    private const long MaxExpansion = 10_000;

    /// <summary>Maximum depth of nested in-place applications.</summary>
    public const int MaxChainLength = 128;

    private static readonly HashSet<string> SupportedKeywords = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$defs", "$ref", "$comment", "title", "description", "default", "examples",
        "deprecated", "readOnly", "writeOnly", "type", "enum", "const", "multipleOf", "maximum", "exclusiveMaximum",
        "minimum", "exclusiveMinimum", "maxLength", "minLength", "pattern", "format", "maxItems", "minItems",
        "uniqueItems", "maxContains", "minContains", "maxProperties", "minProperties", "required", "dependentRequired",
        "allOf", "anyOf", "oneOf", "not", "if", "then", "else", "prefixItems", "items", "contains", "properties",
        "patternProperties", "additionalProperties", "propertyNames",
    };

    private static readonly string[] InPlaceSingle = ["not", "if", "then", "else"];
    private static readonly string[] InPlaceArrays = ["allOf", "anyOf", "oneOf"];

    /// <summary>Returns null when the schema is within bounds, otherwise the reason.</summary>
    public static string? Check(JsonElement root)
    {
        var graph = new Graph(root);
        graph.Collect(string.Empty, root);
        if (graph.Unsupported is { } unsupported)
        {
            return unsupported;
        }

        var expansion = new Dictionary<string, long>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in graph.Nodes)
        {
            var result = Expand(path, graph, expansion, active, out var error);
            if (error is not null)
            {
                return error;
            }

            if (result > MaxInPlaceExpansion)
            {
                return $"{SchemaPathChecker.TooComplex}: '#{path}' applies more than {MaxInPlaceExpansion} subschemas at one location";
            }
        }

        return CheckExpansion(graph);
    }

    private static long Expand(string path, Graph graph, Dictionary<string, long> expansion, HashSet<string> active, out string? error)
    {
        error = null;
        if (expansion.TryGetValue(path, out var known))
        {
            return known;
        }

        if (active.Count >= MaxChainLength)
        {
            error = $"{SchemaPathChecker.TooComplex}: '#{path}' is reached through more than {MaxChainLength} nested $ref or combinator applications";
            return 0;
        }

        if (!active.Add(path))
        {
            error = $"{SchemaPathChecker.TooComplex}: '#{path}' refers back to itself through $ref or combinators without consuming the instance";
            return 0;
        }

        long total = 1;
        foreach (var edge in graph.EdgesOf(path))
        {
            if (edge.Slot is not null)
            {
                continue;
            }

            total += Expand(edge.Target, graph, expansion, active, out error);
            if (error is not null)
            {
                return 0;
            }

            total = Math.Min(total, MaxInPlaceExpansion + 1); // Saturate: only "too many" matters.
        }

        active.Remove(path);
        expansion[path] = total;
        return total;
    }

    /// <summary>
    /// Within every strongly connected part of the application graph (in-place and structural edges), starting from each
    /// of its subschemas, counts how many times the part re-enters itself at each nested instance location. Two or more
    /// at one location (counting slots that can address the same location together) means exponential work.
    /// </summary>
    private static string? CheckExpansion(Graph graph)
    {
        // Tarjan emits dependencies first. Charge each outgoing edge its full downstream
        // cost, even when multiple branches share a target. Internal recursion is checked below.
        var costs = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var component in StronglyConnected(graph))
        {
            long cost = component.Count;
            foreach (var node in component)
            {
                foreach (var edge in graph.EdgesOf(node))
                {
                    if (!component.Contains(edge.Target))
                    {
                        cost += costs[edge.Target];
                    }
                }

                if (cost > MaxExpansion)
                {
                    return $"{SchemaPathChecker.TooComplex}: '#{node}' exceeds {MaxExpansion} cumulative subschema applications";
                }
            }

            foreach (var node in component)
            {
                costs[node] = cost;
            }

            if (component.Count == 1 && !graph.EdgesOf(component.First()).Any(e => e.Target == component.First()))
            {
                continue;
            }

            // In-place cycles were rejected already, so the in-place edges inside the component form a DAG.
            var order = TopologicalInPlace(graph, component);
            foreach (var start in component)
            {
                var paths = new Dictionary<string, long>(StringComparer.Ordinal) { [start] = 1 };
                foreach (var node in order)
                {
                    if (!paths.TryGetValue(node, out var count))
                    {
                        continue;
                    }

                    foreach (var edge in graph.EdgesOf(node))
                    {
                        if (edge.Slot is null && component.Contains(edge.Target))
                        {
                            paths[edge.Target] = Math.Min(2, paths.GetValueOrDefault(edge.Target) + count);
                        }
                    }
                }

                var slots = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var (node, count) in paths)
                {
                    foreach (var edge in graph.EdgesOf(node))
                    {
                        if (edge.Slot is { } slot && component.Contains(edge.Target))
                        {
                            slots[slot] = Math.Min(2, slots.GetValueOrDefault(slot) + count);
                        }
                    }
                }

                if (MaxAtOneLocation(slots) >= 2)
                {
                    return $"{SchemaPathChecker.TooComplex}: '#{start}' is a recursion that applies itself more than once at the same nested location (recursive fan-out)";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Largest number of re-entries that can apply to one child location. Slots: <c>p:name</c> (properties),
    /// <c>x:pattern</c> (patternProperties), <c>a</c> (additionalProperties), <c>i</c> (items), <c>e:n</c> (prefixItems),
    /// <c>c</c> (contains, any element), <c>n</c> (propertyNames). Patterns overlap a named property they match and are
    /// assumed to overlap each other. Exclusions for additionalProperties and items are local to their own
    /// subschema, so conservatively count them alongside named properties, patterns and prefix items across branches.
    /// </summary>
    private static long MaxAtOneLocation(Dictionary<string, long> slots)
    {
        long Get(string slot) => slots.GetValueOrDefault(slot);
        var patterns = slots.Where(s => s.Key.StartsWith("x:", StringComparison.Ordinal)).ToList();
        var additional = Get("a");
        var arrayApplications = Get("c") + Get("i");
        var max = Math.Max(Get("n"), Math.Max(additional + patterns.Sum(s => s.Value), arrayApplications));
        foreach (var (slot, count) in slots)
        {
            if (slot.StartsWith("p:", StringComparison.Ordinal))
            {
                var name = slot[2..];
                var overlapping = patterns
                    .Where(p => !SchemaPatterns.TryCompile(p.Key[2..], out var regex, out _) || SchemaPatterns.IsMatch(regex!, name) != false)
                    .Sum(p => p.Value);
                max = Math.Max(max, count + overlapping + additional);
            }
            else if (slot.StartsWith("e:", StringComparison.Ordinal))
            {
                max = Math.Max(max, count + arrayApplications);
            }
        }

        return max;
    }

    private static List<string> TopologicalInPlace(Graph graph, HashSet<string> component)
    {
        var indegree = component.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
        foreach (var node in component)
        {
            foreach (var edge in graph.EdgesOf(node))
            {
                if (edge.Slot is null && component.Contains(edge.Target))
                {
                    indegree[edge.Target]++;
                }
            }
        }

        var ready = new Queue<string>(indegree.Where(p => p.Value == 0).Select(p => p.Key));
        var order = new List<string>(component.Count);
        while (ready.TryDequeue(out var node))
        {
            order.Add(node);
            foreach (var edge in graph.EdgesOf(node))
            {
                if (edge.Slot is null && component.Contains(edge.Target) && --indegree[edge.Target] == 0)
                {
                    ready.Enqueue(edge.Target);
                }
            }
        }

        return order;
    }

    /// <summary>Tarjan's algorithm, iterative so deep schemas cannot exhaust the stack.</summary>
    private static List<HashSet<string>> StronglyConnected(Graph graph)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var result = new List<HashSet<string>>();
        var next = 0;

        foreach (var root in graph.Nodes)
        {
            if (index.ContainsKey(root))
            {
                continue;
            }

            var work = new Stack<(string Node, int Edge)>();
            work.Push((root, 0));
            index[root] = low[root] = next++;
            stack.Push(root);
            onStack.Add(root);
            while (work.TryPop(out var frame))
            {
                var edges = graph.EdgesOf(frame.Node);
                if (frame.Edge < edges.Count)
                {
                    work.Push((frame.Node, frame.Edge + 1));
                    var target = edges[frame.Edge].Target;
                    if (!index.TryGetValue(target, out var targetIndex))
                    {
                        index[target] = low[target] = next++;
                        stack.Push(target);
                        onStack.Add(target);
                        work.Push((target, 0));
                    }
                    else if (onStack.Contains(target))
                    {
                        low[frame.Node] = Math.Min(low[frame.Node], targetIndex);
                    }

                    continue;
                }

                if (work.TryPeek(out var parent))
                {
                    low[parent.Node] = Math.Min(low[parent.Node], low[frame.Node]);
                }

                if (low[frame.Node] == index[frame.Node])
                {
                    var component = new HashSet<string>(StringComparer.Ordinal);
                    string member;
                    do
                    {
                        member = stack.Pop();
                        onStack.Remove(member);
                        component.Add(member);
                    }
                    while (member != frame.Node);
                    result.Add(component);
                }
            }
        }

        return result;
    }

    private static string Child(string path, string token) =>
        path + "/" + token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string Index(int i) => i.ToString(CultureInfo.InvariantCulture);

    /// <summary>An application edge: <see cref="Slot"/> is null for in-place, otherwise the child location it addresses.</summary>
    private readonly record struct Edge(string Target, string? Slot);

    private sealed class Graph(JsonElement root)
    {
        private static readonly List<Edge> None = [];
        private readonly Dictionary<string, List<Edge>> edges = new(StringComparer.Ordinal);
        private readonly Stack<(string Path, JsonElement Node)> pending = new();

        public string? Unsupported { get; private set; }

        public IEnumerable<string> Nodes => edges.Keys.ToList();

        public List<Edge> EdgesOf(string path) => edges.GetValueOrDefault(path) ?? None;

        /// <summary>Collects every subschema reachable from <paramref name="start"/>; iterative, so depth is not a stack risk.</summary>
        public void Collect(string start, JsonElement startNode)
        {
            pending.Push((start, startNode));
            while (pending.TryPop(out var item))
            {
                Visit(item.Path, item.Node);
            }
        }

        private void Visit(string path, JsonElement node)
        {
            if (node.ValueKind != JsonValueKind.Object || edges.ContainsKey(path))
            {
                return;
            }

            var list = new List<Edge>();
            edges.Add(path, list);

            // Only graph nodes are schemas. Property names and enum/const data are not keywords.
            if (node.TryGetProperty("$ref", out var reference))
            {
                var text = reference.ValueKind == JsonValueKind.String ? reference.GetString() : null;
                if (text is null || !text.StartsWith('#'))
                {
                    Unsupported = $"non-local $ref at '#{path}'";
                    return;
                }

                if (text != "#" && !text.StartsWith("#/", StringComparison.Ordinal))
                {
                    Unsupported = $"unsupported $ref at '#{path}'; only '#' and '#/...' are allowed";
                    return;
                }

                if (!SchemaPathChecker.TryResolveLocal(root, text, out var target) ||
                    target.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
                {
                    Unsupported = $"unresolved $ref '{text}' at '#{path}'";
                    return;
                }

                var targetPath = Uri.UnescapeDataString(text[1..]);
                list.Add(new Edge(targetPath, null));
                pending.Push((targetPath, target));
            }

            foreach (var property in node.EnumerateObject())
            {
                if (!SupportedKeywords.Contains(property.Name) || (property.Name == "$id" && path.Length != 0))
                {
                    Unsupported ??= $"unsupported keyword '{property.Name}' at '#{path}'";
                }
                else if (property.Name == "$schema" && (property.Value.ValueKind != JsonValueKind.String ||
                    !property.Value.ValueEquals("https://json-schema.org/draft/2020-12/schema")))
                {
                    Unsupported ??= $"unsupported dialect at '#{path}'";
                }
            }

            foreach (var keyword in InPlaceSingle)
            {
                if (node.TryGetProperty(keyword, out var child))
                {
                    Link(list, Child(path, keyword), child, null);
                }
            }

            foreach (var keyword in InPlaceArrays)
            {
                if (node.TryGetProperty(keyword, out var children) && children.ValueKind == JsonValueKind.Array)
                {
                    var i = 0;
                    foreach (var child in children.EnumerateArray())
                    {
                        Link(list, Child(Child(path, keyword), Index(i++)), child, null);
                    }
                }
            }

            Map(list, path, node, "dependentSchemas", _ => null);
            Map(list, path, node, "properties", name => "p:" + name);
            Map(list, path, node, "patternProperties", pattern =>
            {
                if (!SchemaPatterns.TryCompile(pattern, out _, out var error))
                {
                    Unsupported ??= error;
                }

                return "x:" + pattern;
            });

            foreach (var (keyword, slot) in (ReadOnlySpan<(string, string)>)[("additionalProperties", "a"), ("items", "i"), ("contains", "c"), ("propertyNames", "n")])
            {
                if (node.TryGetProperty(keyword, out var child))
                {
                    Link(list, Child(path, keyword), child, slot);
                }
            }

            if (node.TryGetProperty("prefixItems", out var prefix) && prefix.ValueKind == JsonValueKind.Array)
            {
                var i = 0;
                foreach (var child in prefix.EnumerateArray())
                {
                    Link(list, Child(Child(path, "prefixItems"), Index(i)), child, "e:" + Index(i));
                    i++;
                }
            }

            // Definitions are containers, not applications: collected so references into them resolve to known nodes.
            foreach (var keyword in (ReadOnlySpan<string>)["$defs", "definitions"])
            {
                if (node.TryGetProperty(keyword, out var map) && map.ValueKind == JsonValueKind.Object)
                {
                    foreach (var entry in map.EnumerateObject())
                    {
                        pending.Push((Child(Child(path, keyword), entry.Name), entry.Value));
                    }
                }
            }
        }

        private void Map(List<Edge> list, string path, JsonElement node, string keyword, Func<string, string?> slot)
        {
            if (node.TryGetProperty(keyword, out var map) && map.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in map.EnumerateObject())
                {
                    Link(list, Child(Child(path, keyword), entry.Name), entry.Value, slot(entry.Name));
                }
            }
        }

        private void Link(List<Edge> list, string childPath, JsonElement child, string? slot)
        {
            if (child.ValueKind == JsonValueKind.Object)
            {
                list.Add(new Edge(childPath, slot));
                pending.Push((childPath, child));
            }
        }
    }
}
