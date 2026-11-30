using System.Text.Json.Nodes;
using OpenMBEE.OpenSysML;

namespace Suite;

/// <summary>The runtime reads both suites share: E10 (evaluation) and F10 (instances).</summary>
public static class Runtime
{
    static readonly Dictionary<string, object> Instantiations = [];

    /// <summary>A value as JSON; anything else as a text no expectation matches.</summary>
    public static object? ToJson(Value? v) => v switch
    {
        null or Value.NullValue or Value.UnsetValue => null,
        Value.IntegerValue i => i.Value,
        Value.BigIntegerValue b => (double)b.Value,
        Value.RationalValue q => q.Value.ToDouble(),
        Value.RealValue d => d.Value,
        Value.BooleanValue b => b.Value,
        Value.TextValue t => t.Value,
        _ => $"<{v.GetType().Name}>",
    };

    /// <summary>E10: the feature's value from the evaluation API, in its part def's scope or with the usage as subject.</summary>
    public static async Task<object?> EvaluateAsync(Model m, JsonObject c, string check, string element)
    {
        Value v;
        try
        {
            var options = c["subject"] is JsonNode subject
                ? new EvalOptions { SubjectSymbolId = (string)subject! }
                : new EvalOptions { ContextSymbolId = Names.Parent(element) };
            v = await m.EvalAsync(Names.Last(element), options);
        }
        catch (OpenSysMLException e)
        {
            return $"<evaluation failed: {e.Message}>";
        }
        if (check == "evaluatedUnit") return v is Value.QuantityValue q && q.Quantity.Unit.Length > 0 ? q.Quantity.Unit : null;
        return v is Value.QuantityValue qv ? ToJson(qv.Quantity.Magnitude) : ToJson(v);
    }

    // what a path of feature names reaches in an instantiated object tree
    abstract record Node;
    sealed record Obj(Instance Instance) : Node;
    sealed record Scalar(Value Value) : Node;
    sealed record ListNode(List<Node> Items) : Node;
    sealed record Missing(string Why) : Node;

    static Node Walk(Instantiation tree, string path)
    {
        Node Resolve(Value v) => v is Value.InstanceRefValue r && tree.Resolve(r) is Instance o ? new Obj(o) : new Scalar(v);
        Node cur = new Obj(tree.Root);
        foreach (var name in path.Split('.'))
        {
            if (cur is not Obj o) return new Missing($"<{name}: not an object>");
            if (!o.Instance.FeatureValues.TryGetValue(name, out var fv)) return new Missing($"<no feature {name}>");
            if (fv.Error.Length > 0) return new Missing($"<feature {name}: {fv.Error}>");
            cur = fv.Value is Value single ? Resolve(single) : new ListNode(fv.Values.Select(Resolve).ToList());
        }
        return cur;
    }

    static string Describe(Node n) => n switch
    {
        Obj o => $"<object {o.Instance.TypeSymbolId}>",
        Scalar s => $"<{s.Value.GetType().Name}>",
        ListNode l => $"<list of {l.Items.Count}>",
        Missing x => x.Why,
        _ => "<?>",
    };

    /// <summary>F10: walk `path` from the object InstantiateAsync(root) builds.</summary>
    public static async Task<object?> InstanceCheckAsync(Model m, JsonObject c, string check, string element)
    {
        var key = m.Hash + " " + element;
        if (!Instantiations.TryGetValue(key, out var built))
        {
            try
            {
                built = await m.InstantiateAsync(element);
            }
            catch (OpenSysMLException e)
            {
                built = $"<instantiation failed: {e.Message}>";
            }
            Instantiations[key] = built;
        }
        if (built is string failed) return failed;
        var tree = (Instantiation)built;
        var path = (string?)c["path"] ?? "";
        var target = Walk(tree, path);
        switch (check)
        {
            case "ownerPath":
            {
                // the object's path through its owners: of every path InstancePaths lists, the first
                // that steps through no connector end (an end reaches the object it references, not one it owns)
                if (target is not Obj o) return Describe(target);
                InstancePaths paths;
                try
                {
                    paths = await m.InstancePathsAsync(o.Instance.Id);
                }
                catch (OpenSysMLException e)
                {
                    return $"<InstancePaths failed: {e.Message}>";
                }
                foreach (var p in paths.Paths)
                {
                    var throughEnd = false;
                    foreach (var step in p.Steps)
                    {
                        var f = await m.FindSymbolAsync(step.FeatureSymbolId);
                        if (f?.Kind == "connectorEnd") throughEnd = true;
                    }
                    if (!throughEnd) return p.Path;
                }
                return $"<no path to {path} through owners only>";
            }
            case "instanceType":
                return target is Obj ot ? ot.Instance.TypeSymbolId : Describe(target);
            case "instanceValue":
                return target is Scalar s ? ToJson(s.Value) : Describe(target);
            case "instanceCount":
                return target is ListNode l ? l.Items.Count : target is Obj ? 1 : 0;
            default:
                var other = Walk(tree, (string?)c["path2"] ?? "");
                return target is Obj a && other is Obj b && a.Instance.Id == b.Instance.Id;
        }
    }
}
