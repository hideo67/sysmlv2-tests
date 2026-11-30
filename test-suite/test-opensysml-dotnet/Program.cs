// Every matrix in data/cases/*.json against the OpenSysML .NET client (client/dotnet), over the
// locally built sysml-grpc.
//
// OPENSYSML_DOTNET_SUITE chooses the suite:
//   opensysml-dotnet (default)  the Symbol API, read as the Java and TypeScript adapters read it
//                               (SymbolReads.cs); when the Symbol API has no field for a read, the
//                               case is unsupported, and the detail says whether the standard
//                               query API offers the property (consulted for that note only)
//   opensysml-dotnet-props      the element properties API (GetElementProperties), read as the
//                               Python and Go props adapters read it (PropsReads.cs)
// Both read E10 (evaluation) and F10 (instances) through the same evaluation and instantiation
// API (Runtime.cs). Results: $RESULTS_DIR/<suite>.csv (default ../results), one row per case.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenMBEE.OpenSysML;
using Suite;

var suite = Environment.GetEnvironmentVariable("OPENSYSML_DOTNET_SUITE") is { Length: > 0 } s ? s : "opensysml-dotnet";
if (suite is not ("opensysml-dotnet" or "opensysml-dotnet-props"))
{
    Console.Error.WriteLine($"OPENSYSML_DOTNET_SUITE={suite}: expected opensysml-dotnet or opensysml-dotnet-props");
    return 2;
}

var here = Directory.GetCurrentDirectory();
var data = Path.GetFullPath(Path.Combine(here, "..", "data"));
var binary = Path.GetFullPath(Path.Combine(here, "..", "..", "OpenSysML", "bin", "sysml-grpc"));
var resultsDir = Environment.GetEnvironmentVariable("RESULTS_DIR") is { Length: > 0 } r ? r : Path.Combine(here, "..", "results");

// the service binary is the locally built one, never a downloaded release
await using var connection = await Connection.OpenAsync(new ConnectionOptions { BinaryPath = binary });
Console.WriteLine($"{suite}: {connection.ServerInfo}");

var specs = Directory.GetFiles(Path.Combine(data, "cases"), "*.json").Order(StringComparer.Ordinal)
    .Select(f => JsonNode.Parse(File.ReadAllText(f))!.AsObject()).ToList();
var models = new Dictionary<string, Model>();
var rejected = new Dictionary<string, string>();
foreach (var spec in specs)
{
    var files = new List<string> { (string)spec["model"]! };
    foreach (var c in spec["cases"]!.AsArray())
    {
        if (c!["model"] is JsonNode m && !files.Contains((string)m!)) files.Add((string)m!);
    }
    foreach (var file in files)
    {
        if (models.ContainsKey(file) || rejected.ContainsKey(file)) continue;
        try
        {
            var model = await connection.LoadAsync(Path.Combine(data, file));
            var errors = model.Errors.Take(2).Select(d => $"line {d.Span?.StartLine ?? 0}: {d.Message}").ToList();
            if (errors.Count > 0) rejected[file] = "model rejected: " + string.Join("; ", errors);
            else models[file] = model;
        }
        catch (OpenSysMLException e)
        {
            rejected[file] = "model not parsed: " + e.Message;
        }
    }
}

var rows = new List<string[]>();
var counts = new Dictionary<string, int>();
foreach (var spec in specs)
{
    var matrix = (string)spec["matrix"]!;
    foreach (var node in spec["cases"]!.AsArray())
    {
        var c = node!.AsObject();
        var id = (string)c["id"]!;
        var file = c["model"] is JsonNode cm ? (string)cm! : (string)spec["model"]!;
        string outcome, detail = "";
        if (rejected.TryGetValue(file, out var why))
        {
            (outcome, detail) = ("error", why);
        }
        else
        {
            try
            {
                object? actual;
                try
                {
                    actual = suite == "opensysml-dotnet-props"
                        ? await PropsReads.CheckAsync(models[file], c)
                        : await SymbolReads.CheckAsync(models[file], c);
                }
                catch (Answer a)
                {
                    actual = a.Value;
                }
                var got = Json.ToNode(actual);
                var ok = Json.Same(got, c["expect"]);
                if (!ok && c["accept"] is JsonArray accept) ok = accept.Any(a => Json.Same(got, a));
                if (ok) outcome = "pass";
                else (outcome, detail) = ("fail", $"{c["check"]} {c["element"]}: got {Json.Text(got)}, want {Json.Text(c["expect"])}");
            }
            catch (UnsupportedException e)
            {
                (outcome, detail) = ("unsupported", e.Message);
            }
            catch (Exception e)
            {
                (outcome, detail) = ("error", $"{e.GetType().Name}: {e.Message}");
            }
        }
        rows.Add([suite, matrix, id, outcome, detail]);
        counts[outcome] = counts.GetValueOrDefault(outcome) + 1;
        if (outcome is "fail" or "error") Console.WriteLine($"{outcome.ToUpperInvariant()} {id}: {detail}");
    }
}

Directory.CreateDirectory(resultsDir);
var csv = new System.Text.StringBuilder("suite,matrix,id,outcome,detail\n");
foreach (var row in rows)
{
    csv.AppendJoin(',', row.Select(f => "\"" + Regex.Replace(f, @"\s+", " ").Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")).Append('\n');
}
File.WriteAllText(Path.Combine(resultsDir, suite + ".csv"), csv.ToString());
Console.WriteLine($"{suite}: {rows.Count} cases, " + string.Join(", ", counts.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Value} {k.Key}")));
return counts.GetValueOrDefault("fail") + counts.GetValueOrDefault("error") > 0 ? 1 : 0;

namespace Suite
{
    /// <summary>The API offers no way to obtain this information.</summary>
    public sealed class UnsupportedException(string message) : Exception(message);

    /// <summary>An early answer of a check: the value the case compares.</summary>
    public sealed class Answer(object? value) : Exception
    {
        public object? Value { get; } = value;
    }

    public static class Json
    {
        static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

        public static JsonNode? ToNode(object? value) => value switch
        {
            null => null,
            JsonNode n => n,
            _ => JsonSerializer.SerializeToNode(value, value.GetType(), Options),
        };

        public static string Text(JsonNode? n) => n is null ? "null" : n.ToJsonString();

        /// <summary>Equal as JSON, numbers compared by value (1 equals 1.0).</summary>
        public static bool Same(JsonNode? got, JsonNode? want)
        {
            if (got is null || want is null) return got is null && want is null;
            if (got is JsonArray g && want is JsonArray w)
            {
                if (g.Count != w.Count) return false;
                for (var i = 0; i < g.Count; i++) if (!Same(g[i], w[i])) return false;
                return true;
            }
            if (got is JsonValue gv && want is JsonValue wv
                && gv.GetValueKind() == JsonValueKind.Number && wv.GetValueKind() == JsonValueKind.Number)
            {
                return gv.GetValue<double>() == wv.GetValue<double>();
            }
            return JsonNode.DeepEquals(got, want);
        }

        /// <summary>Python's json.dumps of a list of strings (the generators' sort key).</summary>
        public static string Dumps(IEnumerable<string?> items) =>
            "[" + string.Join(", ", items.Select(i => i is null ? "null" : JsonSerializer.Serialize(i))) + "]";
    }

    public static class Names
    {
        /// <summary>Qualified names compared without quoting: OpenSysML spells `CmdPort::~CmdPort`.</summary>
        public static string Norm(string qn) => qn.Replace("'", "", StringComparison.Ordinal);

        public static string Parent(string qn)
        {
            var i = qn.LastIndexOf("::", StringComparison.Ordinal);
            return i < 0 ? "" : qn[..i];
        }

        public static string Last(string qn)
        {
            var i = qn.LastIndexOf("::", StringComparison.Ordinal);
            return i < 0 ? qn : qn[(i + 2)..];
        }

        public static List<string> Through(JsonObject c) => c["through"] switch
        {
            null => [],
            JsonArray a => a.Select(x => (string)x!).ToList(),
            JsonNode n => [(string)n!],
        };

        public static List<string?> Sorted(IEnumerable<string?> items) => items.Order(StringComparer.Ordinal).ToList();

        /// <summary>Lists sorted by their JSON spelling, as the generators sort them.</summary>
        public static List<List<string?>> SortedPairs(IEnumerable<List<string?>> items) =>
            items.OrderBy(p => Json.Dumps(p), StringComparer.Ordinal).ToList();
    }
}
