using System.Text.Json.Nodes;
using OpenMBEE.OpenSysML;
using static Suite.Names;

namespace Suite;

/// <summary>
/// Suite opensysml-dotnet-props: every model value comes from Model.ElementPropertiesAsync(element,
/// names), the GetElementProperties RPC: an element's KerML / SysML metamodel properties read by their
/// specification names (DISCUSSIONS.md, Step 11). Each read takes the same route through the abstract
/// syntax as the Python and Go props adapters (test-opensysml-py/test_props.py). The Symbol API is not
/// used; the runtime reads (E10, F10) use the evaluation and instantiation API (Runtime.cs).
///
/// A property the service reports as not derived is unsupported, with the service's reason. A property
/// the element's metaclass does not declare reads as empty. KerML operations are not properties:
/// allSupertypes() is unsupported, and the direction of a feature in an owner (directionOf()) is read
/// from the owner's input and output (DISCUSSIONS.md, Step 19).
/// </summary>
public static class PropsReads
{
    // PerformActionUsage and its specializations
    static readonly string[] Performs = ["PerformActionUsage", "ExhibitStateUsage", "IncludeUseCaseUsage"];
    const string NoOperation = "GetElementProperties reads properties only; KerML operation {0} is not served";

    /// <summary>The service answered an element reference that carries no id: it cannot be read back.</summary>
    sealed class NoIdException(string message) : Exception(message);

    /// <summary>An element reference: the client's ElementRef, or a Symbol as one (SymbolReads).</summary>
    public sealed record Ref(string Id, string QualifiedName, string Metaclass)
    {
        public static Ref Of(ElementRef e) => new(e.Id, e.QualifiedName, e.Metaclass);

        public static Ref Of(Symbol s) => new(s.Id, s.Name.Length > 0 ? s.Id : "", s.WrittenFacts.Metaclass);
    }

    /// <summary>GetSymbol answered no symbol for an id a derived read reported.</summary>
    public sealed class NoSymbolException(string message) : Exception(message);

    static string NeedId(Ref e) =>
        e.Id.Length > 0 ? e.Id : throw new NoIdException($"{e.Metaclass} {(e.QualifiedName.Length > 0 ? e.QualifiedName : "(unnamed)")}");

    /// <summary>Property reads of one model, each (element id, property) read once. With `implied`,
    /// the model is read with its implied relationships included (includeImplied, KerML 8.3.2.1).</summary>
    public sealed class Api(Model model, bool implied = false, bool viaSymbol = false)
    {
        public Model Model { get; } = model;
        Api? withImplied;
        readonly Dictionary<(string, string), ElementProperty> props = [];
        readonly Dictionary<string, Ref?> found = [];
        readonly Dictionary<string, List<Ref>> trees = [];

        /// <summary>The same model read with its implied relationships included: a view of its own with its
        /// own cache, created when first asked.</summary>
        public Api ImpliedView => implied ? this : withImplied ??= new Api(Model, true, viaSymbol);

        /// <summary>The element a qualified name (or positional or form id) names, or null.</summary>
        public async Task<Ref?> FindAsync(string qn)
        {
            if (!found.TryGetValue(qn, out var e))
            {
                e = null;
                foreach (var name in new[] { qn, Norm(qn) }.Distinct())
                {
                    if (viaSymbol)
                    {
                        if (await Model.FindSymbolAsync(name, new SymbolOptions { Lookup = Lookup.QualifiedName }) is Symbol s)
                        {
                            e = Ref.Of(s);
                            break;
                        }
                        continue;
                    }
                    try
                    {
                        e = Ref.Of((await Model.ElementPropertiesAsync(name, ["name"], includeImplied: implied)).Element);
                        break;
                    }
                    catch (SymbolNotFoundException)
                    {
                    }
                }
                found[qn] = e;
            }
            return e;
        }

        /// <summary>The ElementProperty entries of `names` for element `e`, fetched together.</summary>
        public async Task<List<ElementProperty>> ReadAsync(Ref e, params string[] names)
        {
            var id = NeedId(e);
            var missing = names.Where(n => !props.ContainsKey((id, n))).ToList();
            if (missing.Count > 0 && viaSymbol)
            {
                // one GetSymbol naming the properties (SymbolOptions.Properties, OpenSysML #2913)
                var s = await Model.FindSymbolAsync(id, new SymbolOptions { Lookup = Lookup.ElementId, Properties = missing, IncludeImplied = implied })
                    ?? throw new NoSymbolException($"GetSymbol answers no symbol for {e.Metaclass} {id}");
                foreach (var p in s.Properties) props[(id, p.Name)] = p;
            }
            else if (missing.Count > 0)
            {
                foreach (var p in (await Model.ElementPropertiesAsync(id, missing, includeImplied: implied)).Properties) props[(id, p.Name)] = p;
            }
            var out_ = new List<ElementProperty>();
            foreach (var n in names)
            {
                var p = props[(id, n)];
                if (!p.IsSupported && p.DefiningClass.Length > 0) throw new UnsupportedException($"{n} of {e.Metaclass}: {p.Unsupported}");
                out_.Add(p);
            }
            return out_;
        }

        public async Task<List<Ref>> ElementsAsync(Ref e, string name) => [.. (await ReadAsync(e, name))[0].Elements.Select(Ref.Of)];

        public async Task<Ref?> ElementAsync(Ref? e, string name) =>
            e is null ? null : (await ElementsAsync(e, name)).FirstOrDefault();

        public async Task<object?> ScalarAsync(Ref e, string name)
        {
            var p = (await ReadAsync(e, name))[0];
            return p.Value switch
            {
                null => null,
                ElementPropertyValue.TextValue t => t.Text,
                ElementPropertyValue.BooleanValue b => b.Value,
                ElementPropertyValue.IntegerValue i => i.Value,
                ElementPropertyValue.RealValue r => r.Value,
                ElementPropertyValue.NumberValue n => double.TryParse(n.Digits, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : n.Digits,
                ElementPropertyValue.ElementValue v => v.Element.QualifiedName,
                var other => other.ToString(),
            };
        }

        public static string? Qn(Ref? e) => e is not null && e.QualifiedName.Length > 0 ? e.QualifiedName : null;

        public async Task<string?> NameAsync(Ref e) => await ScalarAsync(e, "name") as string;

        /// <summary>Everything visible in a type: the union of feature, ownedFeature, inheritedFeature and
        /// member, and the members of its inherited memberships.</summary>
        public async Task<List<Ref>> VisibleFeaturesAsync(Ref t)
        {
            var out_ = new Dictionary<string, Ref>();
            var order = new List<string>();
            void Add(Ref f)
            {
                if (out_.TryAdd(NeedId(f), f)) order.Add(f.Id);
            }
            foreach (var p in await ReadAsync(t, "feature", "ownedFeature", "inheritedFeature", "member"))
            {
                foreach (var f in p.Elements) Add(Ref.Of(f));
            }
            foreach (var ms in await ElementsAsync(t, "inheritedMembership"))
            {
                List<Ref> members;
                try
                {
                    members = await ElementsAsync(ms, "memberElement");
                }
                catch (OpenSysMLException)
                {
                    // a library membership the service lists but cannot read back (DISCUSSIONS.md,
                    // Step 11); its member is usually also an inheritedFeature
                    continue;
                }
                foreach (var f in members) Add(f);
            }
            return order.Select(k => out_[k]).ToList();
        }

        /// <summary>A referenced feature as its chainingFeatures' qualified names (one if not a chain).</summary>
        public async Task<List<string?>> ChainFormAsync(Ref f)
        {
            var chain = await ElementsAsync(f, "chainingFeature");
            return (chain.Count > 0 ? chain : [f]).Select(Qn).ToList();
        }

        /// <summary>The value expression of the feature's owned FeatureValue.</summary>
        public async Task<Ref?> ValueExprAsync(Ref e)
        {
            var fv = (await ElementsAsync(e, "ownedMembership")).FirstOrDefault(m => m.Metaclass == "FeatureValue");
            return fv is null ? null : await ElementAsync(fv, "value");
        }

        /// <summary>Referenced features of an expression, left to right, each in chain form.</summary>
        public async Task<List<List<string?>>> ReferencesAsync(Ref x)
        {
            if (x.Metaclass == "FeatureReferenceExpression")
            {
                var f = await ElementAsync(x, "referent");
                return f is null ? [] : [await ChainFormAsync(f)];
            }
            if (x.Metaclass == "FeatureChainExpression")
            {
                var args = await ElementsAsync(x, "argument");
                var chain = new List<string?>();
                if (args.Count > 0)
                {
                    var refs = await ReferencesAsync(args[0]);
                    if (refs.Count > 0) chain.AddRange(refs[^1]);
                }
                if (await ElementAsync(x, "targetFeature") is Ref t) chain.AddRange(await ChainFormAsync(t));
                return [chain];
            }
            var out_ = new List<List<string?>>();
            foreach (var a in await ElementsAsync(x, "argument")) out_.AddRange(await ReferencesAsync(a));
            return out_;
        }

        /// <summary>Every element owned, directly or not, by the root package `root`.</summary>
        public async Task<List<Ref>> TreeAsync(string root)
        {
            if (!trees.TryGetValue(root, out var out_))
            {
                out_ = [];
                var todo = new Stack<Ref?>([await FindAsync(root)]);
                var seen = new HashSet<string>();
                while (todo.Count > 0)
                {
                    var cur = todo.Pop();
                    if (cur is null || !seen.Add(NeedId(cur))) continue;
                    out_.Add(cur);
                    var owned = await ElementsAsync(cur, "ownedElement");
                    for (var i = owned.Count - 1; i >= 0; i--) todo.Push(owned[i]);
                }
                trees[root] = out_;
            }
            return out_;
        }

        /// <summary>Elements of `metaclass` in e's root package whose annotatedElement includes e.</summary>
        public async Task<List<Ref>> AnnotatingAsync(Ref e, string metaclass)
        {
            var root = e.QualifiedName.Split("::")[0];
            var out_ = new List<Ref>();
            foreach (var x in await TreeAsync(root))
            {
                if (x.Metaclass == metaclass && (await ElementsAsync(x, "annotatedElement")).Any(a => a.Id == e.Id)) out_.Add(x);
            }
            return out_;
        }

        public async Task<string> BodyAsync(Ref c) => ((await ScalarAsync(c, "body") as string) ?? "").Trim();

        public async Task<object?> LiteralAsync(Ref x) => x.Metaclass == "LiteralInfinity" ? "*" : await ScalarAsync(x, "value");

        public async Task<bool> ImpliedAsync(Ref r) => await ScalarAsync(r, "isImplied") is true;
    }

    static readonly Dictionary<string, Api> Apis = [];

    static readonly Dictionary<string, Api> SymbolApis = [];

    /// <summary>The props reader of suite opensysml-dotnet: every property read through GetSymbol.</summary>
    public static Api SymbolApiOf(Model m)
    {
        if (!SymbolApis.TryGetValue(m.Hash, out var api)) SymbolApis[m.Hash] = api = new Api(m, viaSymbol: true);
        return api;
    }

    static Api ApiOf(Model m)
    {
        if (!Apis.TryGetValue(m.Hash, out var api)) Apis[m.Hash] = api = new Api(m);
        return api;
    }

    public static async Task<object?> CheckAsync(Model m, JsonObject c)
    {
        try
        {
            return await DoCheckAsync(m, c);
        }
        catch (SymbolNotFoundException e)
        {
            // the service named an element in an answer and cannot read it back
            return $"<unreadable element: {e.Message}>";
        }
        catch (NoIdException e)
        {
            return $"<element without id: {e.Message}>";
        }
    }

    /// <summary>The failures of a read as the props reader reports them: a value, or rethrown.</summary>
    public static string? Reported(Exception e) => e switch
    {
        SymbolNotFoundException => $"<unreadable element: {e.Message}>",
        NoSymbolException => $"<{e.Message}>",
        NoIdException => $"<element without id: {e.Message}>",
        _ => null,
    };

    static async Task<object?> DoCheckAsync(Model model, JsonObject c)
    {
        var check = (string)c["check"]!;
        var element = (string)c["element"]!;
        var path = Through(c);
        if (check is "instanceType" or "instanceValue" or "instanceCount" or "endIdentity" or "ownerPath")
        {
            return await Runtime.InstanceCheckAsync(model, c, check, element);
        }
        if (check is "evaluatedValue" or "evaluatedUnit") return await Runtime.EvaluateAsync(model, c, check, element);
        var api = ApiOf(model);
        if (check == "resolve")
        {
            // the element id of GetElementProperties is resolved as a qualified name; a name that
            // resolves to a Membership (an alias) stands for its memberElement
            var f = await api.FindAsync(element);
            if (f is not null && f.Metaclass.EndsWith("Membership", StringComparison.Ordinal)) f = await api.ElementAsync(f, "memberElement");
            return Api.Qn(f);
        }
        if (check == "allSupertypes") throw new UnsupportedException(string.Format(System.Globalization.CultureInfo.InvariantCulture, NoOperation, "Type::allSupertypes()"));
        if (check == "valueText") throw new UnsupportedException("no property holds an expression's source text");
        if (check == "unnamedPartCount")
        {
            var scope = await api.FindAsync(path.Count > 0 ? path[0] : element);
            if (scope is null) return $"<no element {(path.Count > 0 ? path[0] : element)}>";
            var members = path.Count > 0 ? await api.VisibleFeaturesAsync(scope) : await api.ElementsAsync(scope, "ownedMember");
            var n = 0;
            foreach (var mb in members)
            {
                if (mb.Metaclass == "PartUsage" && await api.NameAsync(mb) is null
                    && Api.Qn(await api.ElementAsync(mb, "owningNamespace")) == element) n++;
            }
            return n;
        }

        // the element, read through each step of the path as a member visible in the previous one
        Ref? owner = null;
        Ref e;
        if (c["unnamed"] is JsonObject unnamed)
        {
            List<Ref> members;
            Ref? scope;
            if (path.Count == 0)
            {
                scope = await api.FindAsync(element);
                if (scope is null) return $"<no element {element}>";
                members = await api.ElementsAsync(scope, "ownedMember");
            }
            else
            {
                scope = await api.FindAsync(path[0]);
                foreach (var step in path.Skip(1))
                {
                    scope = await FindVisibleAsync(api, scope!, step);
                    if (scope is null) return $"<{step} not visible>";
                }
                members = await api.VisibleFeaturesAsync(scope!);
            }
            var meta = (string)unnamed["metaclass"]!;
            var index = (int)unnamed["index"]!;
            var hits = new List<Ref>();
            foreach (var mb in members)
            {
                if (await api.NameAsync(mb) is null && mb.Metaclass.Contains(meta, StringComparison.Ordinal)
                    && Api.Qn(await api.ElementAsync(mb, "owningNamespace")) == element) hits.Add(mb);
            }
            owner = scope;
            if (hits.Count <= index) return $"<unnamed {meta} #{index} of {element} not listed>";
            e = hits[index];
        }
        else if (path.Count == 0)
        {
            e = await api.FindAsync(element) ?? throw new UnsupportedException($"no element {element}");
        }
        else
        {
            var cur = await api.FindAsync(path[0]) ?? throw new InvalidOperationException($"no element {path[0]}");
            foreach (var step in path.Skip(1).Append(element))
            {
                var next = await FindVisibleAsync(api, cur, step);
                if (next is null) return $"<{step} not visible through {Api.Qn(cur)}>";
                (owner, cur) = (cur, next);
            }
            e = cur;
        }
        return await ReadCheckAsync(api, e, owner, c);
    }

    /// <summary>The value of the case's check for the resolved element e (its owner along the path in
    /// owner), every value read through api. Shared with the Symbol suite, which resolves the element through
    /// the Symbol API and reads the properties GetSymbol derives on request (SymbolReads).</summary>
    public static async Task<object?> ReadCheckAsync(Api api, Ref e, Ref? owner, JsonObject c)
    {
        var check = (string)c["check"]!;
        var element = (string)c["element"]!;
        var model = api.Model;

        async Task<string?> QnOf(string prop, Ref? x = null) => Api.Qn(await api.ElementAsync(x ?? e, prop));

        switch (check)
        {
            case "name":
                return await api.NameAsync(e);
            case "kind":
                return e.Metaclass;
            case "type":
                return await QnOf("type");
            case "isComposite" or "isReference" or "shortName" or "isAbstract" or "isVariation" or "isIndividual" or "isParallel":
                return await api.ScalarAsync(e, check);
            case "documentation":
            {
                var out_ = new List<string?>();
                foreach (var d in await api.ElementsAsync(e, "documentation")) out_.Add(await api.BodyAsync(d));
                return Sorted(out_);
            }
            case "comments":
            {
                var out_ = new List<string?>();
                foreach (var x in await api.AnnotatingAsync(e, "Comment")) out_.Add(await api.BodyAsync(x));
                return Sorted(out_);
            }
            case "textualRepresentation":
            {
                var out_ = new List<List<string?>>();
                foreach (var r in await api.ElementsAsync(e, "textualRepresentation"))
                {
                    out_.Add([await api.ScalarAsync(r, "language") as string, await api.BodyAsync(r)]);
                }
                return SortedPairs(out_);
            }
            case "entryKind" or "doKind" or "exitKind" or "guardKind" or "effectKind":
            {
                var prop = check switch
                {
                    "entryKind" => "entryAction", "doKind" => "doAction", "exitKind" => "exitAction",
                    "guardKind" => "guardExpression", _ => "effectAction",
                };
                return (await api.ElementAsync(e, prop))?.Metaclass;
            }
            case "substates":
            {
                var out_ = new List<string?>();
                foreach (var f in await api.ElementsAsync(e, "ownedFeature"))
                {
                    if (f.Metaclass == "StateUsage") out_.Add(await api.NameAsync(f) ?? "");
                }
                return Sorted(out_);
            }
            case "source" or "target":
                return await QnOf(check);
            case "triggerPayload":
            {
                var acc = await api.ElementAsync(e, "triggerAction");
                var p = await api.ElementAsync(acc, "payloadParameter");
                return p is null ? null : await QnOf("type", p);
            }
            case "payloadTypes":
                return Sorted((await api.ElementsAsync(e, "payloadType")).Select(Api.Qn));
            case "sourceOutput" or "targetInput":
            {
                var f = await api.ElementAsync(e, check == "sourceOutput" ? "sourceOutputFeature" : "targetInputFeature");
                string? target = null;
                foreach (var r in f is null ? [] : await api.ElementsAsync(f, "ownedRedefinition")) target = await QnOf("redefinedFeature", r) ?? target;
                return target;
            }
            case "referenceTarget":
                if ((string?)c["via"] == "type") return await QnOf("type");
                foreach (var r in await api.ElementsAsync(e, "ownedSubsetting"))
                {
                    if (!await api.ImpliedAsync(r) && await api.ElementAsync(r, "subsettedFeature") is not null) return await QnOf("subsettedFeature", r);
                }
                return null;
            case "specializations" or "subsettedFeatures":
            {
                var pairs = new List<List<string?>>();
                var generals = new List<string?>();
                foreach (var r in await api.ElementsAsync(e, check == "specializations" ? "ownedSpecialization" : "ownedSubsetting"))
                {
                    if (await api.ImpliedAsync(r)) continue;
                    var prop = r.Metaclass switch
                    {
                        "FeatureTyping" or "ConjugatedPortTyping" => "type",
                        "Subsetting" => "subsettedFeature",
                        "Redefinition" => "redefinedFeature",
                        "ReferenceSubsetting" => "referencedFeature",
                        "Subclassification" => "superclassifier",
                        _ => "general",
                    };
                    var general = await QnOf(prop, r) ?? await QnOf("general", r);
                    if (check == "specializations") pairs.Add([r.Metaclass, general]);
                    else if (general is not null) generals.Add(general);
                }
                return check == "specializations" ? SortedPairs(pairs) : generals.OrderBy(g => Json.Dumps([g]), StringComparer.Ordinal).ToList();
            }
            case "types":
                return Sorted((await api.ElementsAsync(e, "type")).Select(Api.Qn));
            case "owner":
                return await QnOf("owningNamespace");
            case "idRoundTrip":
                return (await model.ElementPropertiesAsync(NeedId(e), ["name"])).Element.Id == e.Id;
            case "directGenerals":
            {
                var out_ = new List<string?>();
                foreach (var r in await api.ElementsAsync(e, "ownedSubclassification"))
                {
                    if (!await api.ImpliedAsync(r)) out_.Add(await QnOf("superclassifier", r));
                }
                return Sorted(out_);
            }
            case "ownedFeatureNames" or "inheritedFeatureNames":
            {
                var out_ = new List<string?>();
                foreach (var f in await api.ElementsAsync(e, check == "ownedFeatureNames" ? "ownedFeature" : "inheritedFeature")) out_.Add(await api.NameAsync(f) ?? "");
                return Sorted(out_);
            }
            case "redefinitions":
            {
                var out_ = new List<List<string?>>();
                foreach (var f in await api.ElementsAsync(e, "ownedFeature"))
                {
                    foreach (var r in await api.ElementsAsync(f, "ownedRedefinition")) out_.Add([Api.Qn(f), await QnOf("redefinedFeature", r)]);
                }
                return SortedPairs(out_);
            }
            case "parameters":
            {
                // each directed feature's own direction (directionOf is an operation)
                var out_ = new List<List<string?>>();
                foreach (var f in await api.ElementsAsync(e, "directedFeature"))
                {
                    out_.Add([await api.ScalarAsync(f, "direction") as string, await api.NameAsync(f) ?? ""]);
                }
                return SortedPairs(out_);
            }
            case "result" or "subject":
            {
                var p = await api.ElementAsync(e, check == "result" ? "result" : "subjectParameter");
                return p is null ? null : await api.NameAsync(p);
            }
            case "variants":
            {
                var out_ = new List<string?>();
                foreach (var v in await api.ElementsAsync(e, "variant")) out_.Add(await api.NameAsync(v) ?? "");
                return Sorted(out_);
            }
            case "metadataDefs" or "metadataValue" or "annotatedElement":
            {
                var mus = await api.AnnotatingAsync(e, "MetadataUsage");
                if (check == "metadataDefs")
                {
                    var defs = new List<string?>();
                    foreach (var mu in mus) defs.Add(await QnOf("metadataDefinition", mu));
                    return Sorted(defs);
                }
                if (mus.Count == 0) return $"<no annotation of {element} found>";
                if (check == "annotatedElement") return (await api.ElementsAsync(mus[0], "annotatedElement")).Select(Api.Qn).ToList();
                object? v = null;
                foreach (var f in await api.ElementsAsync(mus[0], "ownedFeature"))
                {
                    if (await api.NameAsync(f) == "severity" && await api.ValueExprAsync(f) is Ref x) v = await api.LiteralAsync(x);
                }
                return v;
            }
            case "payloadArgument" or "senderArgument" or "receiverArgument":
            {
                var x = await api.ElementAsync(e, check);
                return x is null ? null : await api.ReferencesAsync(x);
            }
            case "assignedFeature":
            {
                var f = await api.ElementAsync(e, "referent");
                return f is null ? null : await api.ChainFormAsync(f);
            }
            case "inputCount":
                return (await api.ElementsAsync(e, "input")).Count;
            case "performedAction" or "exhibitedState":
            {
                // SysML derives both as the referenced feature of the ownedReferenceSubsetting, or else
                // the usage itself (exhibitedState redefines performedAction)
                if (!Performs.Contains(e.Metaclass) || (check == "exhibitedState" && e.Metaclass != "ExhibitStateUsage")) return null;
                var rs = await api.ElementAsync(e, "ownedReferenceSubsetting");
                return rs is not null ? Api.Qn(await api.ElementAsync(rs, "referencedFeature")) : Api.Qn(e);
            }
            case "loopVariable":
            {
                // SysML derives ForLoopActionUsage::loopVariable as the first ownedFeature, if a ReferenceUsage
                if (e.Metaclass != "ForLoopActionUsage") return null;
                var f = await api.ElementAsync(e, "ownedFeature");
                return f is not null && f.Metaclass == "ReferenceUsage" ? Api.Qn(f) : null;
            }
            case "exprKind" or "instantiatedType" or "argumentCount" or "argumentReferences" or "hasResult" or "resultType" or "exprFunction":
            {
                var x = e.Metaclass == "SendActionUsage" ? await api.ElementAsync(e, "payloadArgument") : await api.ValueExprAsync(e);
                if (x is null) return null;
                switch (check)
                {
                    case "exprKind": return x.Metaclass;
                    case "instantiatedType": return await QnOf("instantiatedType", x);
                    case "exprFunction": return await QnOf("function", x);
                    case "argumentCount": return (await api.ElementsAsync(x, "argument")).Count;
                    case "argumentReferences":
                    {
                        var refs = new List<List<string?>>();
                        foreach (var a in await api.ElementsAsync(x, "argument")) refs.AddRange(await api.ReferencesAsync(a));
                        return refs;
                    }
                }
                var r = await api.ElementAsync(x, "result");
                if (check == "hasResult") return r is not null;
                return r is null ? null : await QnOf("type", r);
            }
            case "valueKind" or "valueOperator" or "valueReferences":
            {
                var x = await api.ValueExprAsync(e);
                if (x is null) return null;
                if (check == "valueKind") return x.Metaclass;
                if (check == "valueOperator") return await api.ScalarAsync(x, "operator");   // empty when the metaclass declares no operator
                return await api.ReferencesAsync(x);
            }
            case "endCount" or "endNames":
            {
                var ends = await api.ElementsAsync(e, e.Metaclass.EndsWith("Definition", StringComparison.Ordinal) ? "endFeature" : "connectorEnd");
                if (check == "endCount") return ends.Count;
                var names = new List<string?>();
                foreach (var x in ends) names.Add(await api.NameAsync(x));
                return names;
            }
            case "endReferences":
            {
                // an unwritten end's ReferenceSubsetting is an implied relationship (#2068, #2848):
                // only the end's own reference is read with implied relationships included
                var ia = api.ImpliedView;
                var out_ = new List<List<string?>?>();
                foreach (var end in await api.ElementsAsync(e, "connectorEnd"))
                {
                    var rs = await ia.ElementAsync(end, "ownedReferenceSubsetting");
                    var f = await ia.ElementAsync(rs, "referencedFeature");
                    out_.Add(f is null ? null : await api.ChainFormAsync(f));
                }
                return out_;
            }
            case "sourceFeature":
            {
                var f = await api.ElementAsync(e, "sourceFeature");
                return f is null ? null : await api.ChainFormAsync(f);
            }
            case "targetFeature" or "relatedFeature":
            {
                var out_ = new List<List<string?>>();
                foreach (var f in await api.ElementsAsync(e, check)) out_.Add(await api.ChainFormAsync(f));
                return out_;
            }
            case "typeIsConjugated":
            {
                var t = await api.ElementAsync(e, "type");
                return t is null ? null : t.Metaclass == "ConjugatedPortDefinition";
            }
            case "direction":
                if (owner is not null)
                {
                    // Type::directionOf(feature) is an operation; the properties defined by it are
                    // Type::input and Type::output (KerML 8.3.3.1): in, out or both is inout
                    var ins = (await api.ElementsAsync(owner, "input")).Any(f => f.Id == e.Id);
                    var outs = (await api.ElementsAsync(owner, "output")).Any(f => f.Id == e.Id);
                    return (ins, outs) switch { (true, false) => "in", (false, true) => "out", (true, true) => "inout", _ => null };
                }
                return await api.ScalarAsync(e, "direction");
            case "multiplicity":
            {
                var mult = await api.ElementAsync(e, "multiplicity");
                if (mult is null) return null;
                var u = await api.ElementAsync(mult, "upperBound");
                var upper = u is null ? null : await api.LiteralAsync(u);
                var lo = await api.ElementAsync(mult, "lowerBound");
                var lower = lo is not null ? await api.LiteralAsync(lo) : (upper as string == "*" ? 0L : upper);
                return $"{Text(lower)}..{Text(upper)}";
            }
            case "value" or "isDefault":
            {
                var fv = (await api.ElementsAsync(e, "ownedMembership")).FirstOrDefault(x => x.Metaclass == "FeatureValue");
                if (fv is null) return null;
                if (check == "isDefault") return await api.ScalarAsync(fv, "isDefault");
                var x = await api.ElementAsync(fv, "value");
                return x is null ? null : await api.LiteralAsync(x);
            }
            default:
                throw new InvalidOperationException("unknown check " + check);
        }
    }

    /// <summary>A literal as Python's f-string writes it (None for null, a whole number without a fraction).</summary>
    static string Text(object? v) => v switch
    {
        null => "None",
        double d when d == Math.Floor(d) && Math.Abs(d) < 1e15 => ((long)d).ToString(System.Globalization.CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    static async Task<Ref?> FindVisibleAsync(Api api, Ref scope, string step)
    {
        foreach (var f in await api.VisibleFeaturesAsync(scope))
        {
            if (Norm(Api.Qn(f) ?? "") == Norm(step)) return f;
        }
        return null;
    }
}
