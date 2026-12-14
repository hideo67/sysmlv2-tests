using System.Text.Json.Nodes;
using OpenMBEE.OpenSysML;
using static Suite.Names;

namespace Suite;

/// <summary>
/// Suite opensysml-dotnet: the Symbol API, OpenSysML's element API, the counterpart of the Pilot's
/// EMF model and sysml-toolkit's ResolvedModel (DISCUSSIONS.md, Step 5 decision). A .NET Symbol has
/// the shape of the Java client's (child ids, attribute facts, members with library content), so the
/// reads follow the Java adapter (test-opensysml-java). An element is found through the Symbol API's own
/// lookups and listings. What a declaration writes of itself is read from the Symbol's written facts,
/// and a derived property from the properties GetSymbol derives when the request names them
/// (SymbolOptions.Properties, OpenSysML #2913; DISCUSSIONS.md, Step 76): those reads take the same route
/// through the abstract syntax as suite opensysml-dotnet-props (PropsReads.ReadCheckAsync).
/// </summary>
public static class SymbolReads
{
    /// <summary>Symbol kinds that are not features (internal/semantic/symbols/symbol.go).</summary>
    static readonly HashSet<string> NonFeatureKinds = ["documentation", "comment", "textualRepresentation", "alias",
        "dependency", "relationship", "namespace", "package", "kermlType", "metaclass"];

    static bool IsFeatureKind(string kind) => !NonFeatureKinds.Contains(kind) && !kind.EndsWith("Def", StringComparison.Ordinal);

    /// <summary>The lookup the Java, Python and TypeScript clients make by default: the string read as a
    /// qualified name from the root namespace, through visible memberships and to an alias's element
    /// (ResolveName). The .NET client's default is a reported id (ResolveName false), so it is stated.</summary>
    static readonly SymbolOptions ByName = new() { ResolveName = true };

    /// <summary>The client's name lookup, FindSymbolAsync(qualified name), as written or unquoted.</summary>
    static async Task<Symbol?> LookupAsync(Model m, string qn)
    {
        foreach (var name in new[] { qn, Norm(qn) }.Distinct())
        {
            if (await m.FindSymbolAsync(name, ByName) is Symbol s) return s;
        }
        return null;
    }

    static async Task<Symbol> SymAsync(Model m, string qn) => await LookupAsync(m, qn) ?? throw new Answer($"<no symbol {qn}>");

    /// <summary>The client's name lookup of a member, read as a member of the type typeId
    /// (SymbolOptions.MemberOf, OpenSysML #3061), as written or unquoted.</summary>
    static async Task<Symbol> SymAsMemberOfAsync(Model m, string qn, string typeId)
    {
        foreach (var name in new[] { qn, Norm(qn) }.Distinct())
        {
            if (await m.FindSymbolAsync(name, new SymbolOptions { ResolveName = true, MemberOf = typeId }) is Symbol s) return s;
        }
        throw new Answer($"<no symbol {qn}>");
    }

    /// <summary>The members a Symbol enumerates, own and inherited, library-inherited ones included.</summary>
    static async Task<IReadOnlyList<SymbolMember>> MembersAsync(Model m, Symbol s) =>
        (await m.SymbolAsync(s.Id, new SymbolOptions { IncludeLibraryMembers = true, ResolveName = true })).Members;

    static async Task<List<string>> MemberIdsAsync(Model m, Symbol s) => (await MembersAsync(m, s)).Select(mb => Norm(mb.Id)).ToList();

    /// <summary>The symbols of a Symbol's child ids, each looked up by its id; one not found is left out.</summary>
    static async Task<List<Symbol>> ChildrenAsync(Model m, Symbol s)
    {
        var out_ = new List<Symbol>();
        foreach (var id in s.ChildIds) if (await LookupAsync(m, id) is Symbol x) out_.Add(x);
        return out_;
    }

    /// <summary>Where a member declared in an element is looked for: its children, or, read through a usage,
    /// the usage's children and members (what a usage gets from its definition are inherited memberships).</summary>
    static async Task<List<Symbol>> ScopeSymbolsAsync(Model m, Symbol o, bool through)
    {
        var out_ = await ChildrenAsync(m, o);
        if (!through) return out_;
        foreach (var id in await MemberIdsAsync(m, o))
        {
            if (out_.All(x => Norm(x.Id) != id) && await LookupAsync(m, id) is Symbol x) out_.Add(x);
        }
        return out_;
    }

    static string Resolved(Symbol s) => s.TypeFacts?.ResolvedId ?? "";

    static AttributeInfo? Attribute(Symbol s, string name) => s.Attributes.FirstOrDefault(a => a.Name == name);

    static string? Meta(Symbol s, string key) => s.Metadata.TryGetValue(key, out var v) ? v : null;

    /// <summary>Symbol kinds spelled as the spec metaclass (`calcDef` -> `CalculationDefinition`).</summary>
    static string MetaclassOf(string kind)
    {
        if (kind.Length == 0) return "";
        if (kind == "bindingUsage") return "BindingConnectorAsUsage";
        foreach (var (shortWord, full) in new[] { ("calc", "calculation"), ("enum", "enumeration") })
        {
            if (kind.StartsWith(shortWord, StringComparison.Ordinal) && kind.Length > shortWord.Length && char.IsUpper(kind[shortWord.Length]))
            {
                kind = full + kind[shortWord.Length..];
            }
        }
        if (kind.EndsWith("Def", StringComparison.Ordinal)) kind += "inition";
        return char.ToUpperInvariant(kind[0]) + kind[1..];
    }

    /// <summary>Checks read from the properties GetSymbol derives on request (PropsReads.ReadCheckAsync).</summary>
    static readonly HashSet<string> DerivedChecks = ["entryKind", "doKind", "exitKind", "isParallel", "source", "target",
        "triggerPayload", "guardKind", "effectKind", "payloadTypes", "sourceOutput", "targetInput", "sourceFeature",
        "targetFeature", "relatedFeature", "result", "subject", "inputCount", "loopVariable", "payloadArgument",
        "senderArgument", "receiverArgument", "assignedFeature", "exprKind", "instantiatedType", "argumentCount",
        "argumentReferences", "hasResult", "resultType", "exprFunction", "valueKind", "valueOperator",
        "valueReferences", "endReferences"];

    static readonly Dictionary<(string, string), List<Symbol>> Trees = [];

    /// <summary>Every symbol a root package owns, directly or not, through its child ids.</summary>
    static async Task<List<Symbol>> TreeAsync(Model m, string root)
    {
        if (!Trees.TryGetValue((m.Hash, root), out var out_))
        {
            out_ = [];
            var seen = new HashSet<string>();
            var todo = new Stack<Symbol>([await SymAsync(m, root)]);
            while (todo.Count > 0)
            {
                var cur = todo.Pop();
                if (!seen.Add(cur.Id)) continue;
                out_.Add(cur);
                foreach (var ch in await ChildrenAsync(m, cur)) todo.Push(ch);
            }
            Trees[(m.Hash, root)] = out_;
        }
        return out_;
    }

    public static async Task<object?> CheckAsync(Model m, JsonObject c)
    {
        try
        {
            return await DoCheckAsync(m, c);
        }
        catch (Exception e) when (PropsReads.Reported(e) is string reported)
        {
            return reported;
        }
    }

    static List<string?> Pair(string a, string? b) => [a, b];

    static async Task<object?> DoCheckAsync(Model m, JsonObject c)
    {
        var check = (string)c["check"]!;
        var element = (string)c["element"]!;
        var through = Through(c);
        var unnamed = c["unnamed"] as JsonObject;

        switch (check)
        {
            case "instanceType" or "instanceValue" or "instanceCount" or "endIdentity" or "ownerPath":
                return await Runtime.InstanceCheckAsync(m, c, check, element);
            case "evaluatedValue" or "evaluatedUnit":
                return await Runtime.EvaluateAsync(m, c, check, element);
            case "resolve":
                // the client's name lookup: FindSymbolAsync(qualified name)
                return (await LookupAsync(m, element))?.Id;
            case "valueText":
                throw new UnsupportedException("no Symbol field nor derived property holds an expression's source text");
            case "unnamedPartCount":
            {
                // unnamed part usages declared in the element, among the children the Symbol lists
                var o = await SymAsync(m, Norm(through.Count == 0 ? element : through[^1]));
                var prefix = Norm(element) + "::";
                return (await ScopeSymbolsAsync(m, o, through.Count > 0))
                    .Count(ch => ch.Name.Length == 0 && ch.Kind == "partUsage" && Norm(ch.Id).StartsWith(prefix, StringComparison.Ordinal));
            }
        }

        var owner = Parent(element);
        var id = Norm(element);
        // the Symbol the element is read through, when it is: its member is then looked up as a member of
        // it (SymbolOptions.MemberOf), so that relative facts such as direction are stated relative to it
        // (OpenSysML #2251, bound in this client by #3061), as the Go and Python suites do
        var memberOf = "";
        if (through.Count > 0)
        {
            // each step is read as a member the previous Symbol lists: as a child, in its members
            // (own and inherited), or (for attributes, own and inherited) in its attribute facts
            var cur = await SymAsync(m, Norm(through[0]));
            var steps = through.Skip(1).ToList();
            if (unnamed is null) steps.Add(element);
            foreach (var raw in steps)
            {
                var step = Norm(raw);
                var visible = cur.ChildIds.Contains(step) || Attribute(cur, Last(step)) is not null
                    || (await MemberIdsAsync(m, cur)).Contains(step);
                if (!visible) return $"<{step} not visible through {cur.Id}>";
                owner = cur.Id;
                cur = await SymAsMemberOfAsync(m, step, cur.Id);
                memberOf = owner;
            }
        }
        if (unnamed is not null)
        {
            // the index-th unnamed member of the metaclass declared in the element
            var o = await SymAsync(m, Norm(through.Count == 0 ? element : through[^1]));
            var meta = (string)unnamed["metaclass"]!;
            var index = (int)unnamed["index"]!;
            var prefix = Norm(element) + "::";
            // matched on the written metaclass (the Symbol kind of an unnamed transition is actionUsage), and
            // declared in the element: its owner as written (an unnamed element's id need not start with its
            // owner's name, as a transition's succession's does not)
            var found = (await ScopeSymbolsAsync(m, o, through.Count > 0))
                .Where(ch => ch.Name.Length == 0 && ch.WrittenFacts.Metaclass.Contains(meta, StringComparison.Ordinal)
                    && (through.Count == 0 || ch.WrittenFacts.OwnerId == Norm(element) || Norm(ch.Id).StartsWith(prefix, StringComparison.Ordinal))).ToList();
            if (found.Count <= index) return $"<unnamed {unnamed["metaclass"]} #{index} of {element} not listed>";
            id = found[index].Id;
        }
        var s = memberOf.Length > 0 && unnamed is null ? await SymAsMemberOfAsync(m, id, memberOf) : await SymAsync(m, id);
        var w = s.WrittenFacts;
        var isDef = s.Kind.ToLowerInvariant().EndsWith("def", StringComparison.Ordinal);
        if (DerivedChecks.Contains(check) || (check is "endCount" or "endNames" && isDef))
        {
            // a definition's end features include inherited ones (Type::endFeature); an end's reference is
            // its ownedReferenceSubsetting (with implied relationships, #2068)
            PropsReads.Ref? ownerRef = through.Count > 0 || unnamed is not null
                ? (await LookupAsync(m, owner) is Symbol os ? PropsReads.Ref.Of(os) : null) : null;
            return await PropsReads.ReadCheckAsync(PropsReads.SymbolApiOf(m), PropsReads.Ref.Of(s), ownerRef, c);
        }

        switch (check)
        {
            // written facts (Symbol fields every GetSymbol answer carries)
            case "shortName":
                return w.ShortName.Length > 0 ? w.ShortName : null;
            case "owner":
                return w.OwnerId.Length > 0 ? w.OwnerId : null;
            case "isIndividual":
                return w.IsIndividual;
            case "isComposite":
                return w.IsComposite;
            case "isReference":
                return w.IsReference;
            case "isDefault":
                return w.Value?.IsDefault;
            case "documentation":
                return Sorted(w.Documentation.Select(d => d.Body.Trim()));
            case "textualRepresentation":
                return SortedPairs(w.TextualRepresentations.Select(r => Pair(r.Language, r.Body.Trim())));
            case "comments":
            {
                // the comments it owns, and the ones written elsewhere `about` it: an about comment is a member of
                // the namespace it is written in, so its annotated element ids are read. A Comment's Symbol carries
                // no body field: its `body` is read as a derived property.
                var bodies = w.Comments.ToDictionary(x => x.Id, x => x.Body.Trim());
                var api = PropsReads.SymbolApiOf(m);
                foreach (var x in await TreeAsync(m, s.Id.Split("::")[0]))
                {
                    if (x.Kind == "comment" && x.WrittenFacts.AnnotatedElementIds.Contains(s.Id)) bodies[x.Id] = await api.BodyAsync(PropsReads.Ref.Of(x));
                }
                return Sorted(bodies.Values);
            }
            case "annotatedElement":
            {
                if (s.AnnotatingMetadataIds.Count == 0) return $"<no annotation of {s.Id} readable as a Symbol>";
                var a = await m.SymbolAsync(s.AnnotatingMetadataIds[0], new SymbolOptions { Lookup = Lookup.ElementId });
                return a.WrittenFacts.AnnotatedElementIds.ToList();
            }
            case "allSupertypes":
                return Sorted((await m.SymbolAsync(s.Id, new SymbolOptions { Lookup = Lookup.ElementId, AllSupertypes = true })).AllSupertypes.Select(t => t.Id));
            case "name":
                return s.Name;
            case "type":
                if (s.TypeFacts is null) throw new UnsupportedException("no type info");
                // the derived Feature::type, most specific first (ResolvedId is the typing as written)
                return s.TypeFacts.Types.Count > 0 ? s.TypeFacts.Types[0].Id : "";
            case "specializations" or "subsettedFeatures":
            {
                // OpenSysML's Specialization kind spelled as the spec metaclass
                var kinds = new Dictionary<string, string>
                {
                    ["typing"] = "FeatureTyping", ["subsets"] = "Subsetting", ["redefines"] = "Redefinition",
                    ["references"] = "ReferenceSubsetting", ["specializes"] = "Subclassification",
                };
                var specs = s.Specializations.Select(sp => Pair(kinds.GetValueOrDefault(sp.Kind, sp.Kind), sp.TargetId)).ToList();
                if (check == "specializations") return SortedPairs(specs);
                return Sorted(specs.Where(p => p[0] is "Subsetting" or "Redefinition" or "ReferenceSubsetting").Select(p => p[1]));
            }
            case "types":
                if (s.TypeFacts is null) throw new UnsupportedException("no type info");
                return Sorted(s.TypeFacts.Types.Select(t => t.Id));
            case "idRoundTrip":
                return await LookupAsync(m, s.Id) is Symbol again && again.Id == s.Id;
            case "substates":
                return Sorted((await ChildrenAsync(m, s)).Where(ch => ch.Kind == "stateUsage").Select(ch => ch.Name));
            case "directGenerals":
                return Sorted(s.Specializations.Where(sp => sp.Kind == "specializes").Select(sp => sp.TargetId));
            case "ownedFeatureNames" or "inheritedFeatureNames" or "redefinitions":
            {
                var kids = (await ChildrenAsync(m, s)).Where(ch => !ch.Kind.ToLowerInvariant().EndsWith("def", StringComparison.Ordinal)).ToList();
                var owned = kids.Select(ch => ch.Name).ToList();
                if (check == "ownedFeatureNames") return Sorted(owned);
                if (check == "redefinitions")
                {
                    return SortedPairs(kids.SelectMany(ch => ch.Specializations.Where(sp => sp.Kind == "redefines")
                        .Select(sp => Pair(ch.Id, sp.TargetId))));
                }
                // members the Symbol lists that it does not own: inherited members (features only, one
                // entry per member id), and attribute facts (own and inherited) not among the children
                var byId = new Dictionary<string, string>();
                var order = new List<string>();
                foreach (var mb in (await MembersAsync(m, s)).Where(mb => mb.IsInherited && IsFeatureKind(mb.Kind)))
                {
                    if (byId.TryAdd(mb.Id, mb.Name)) order.Add(mb.Id);
                }
                var inherited = order.Select(k => byId[k]).ToList();
                foreach (var a in s.Attributes)
                {
                    if (!owned.Contains(a.Name) && !inherited.Contains(a.Name)) inherited.Add(a.Name);
                }
                return Sorted(inherited);
            }
            case "metadataDefs" or "metadataValue":
            {
                // the metadata usages annotating the element, the inverse of AnnotatingElement::annotatedElement
                var annotations = new List<Symbol>();
                foreach (var aid in s.AnnotatingMetadataIds) if (await LookupAsync(m, aid) is Symbol a) annotations.Add(a);
                if (check == "metadataValue")
                {
                    if (annotations.Count == 0) return $"<no annotation of {s.Id} readable as a Symbol>";
                    return Attribute(annotations[0], "severity") is AttributeInfo sev ? Runtime.ToJson(sev.Value) : null;
                }
                return Sorted(annotations.Select(Resolved).Where(t => t.Length > 0).Distinct());
            }
            case "kind":
                return MetaclassOf(s.Kind);
            // SysML derives both as the reference subsetting's feature, or else the usage itself
            case "performedAction" or "exhibitedState":
                // the written metaclass tells an exhibited state from a state usage
                if (w.Metaclass is not ("PerformActionUsage" or "ExhibitStateUsage" or "IncludeUseCaseUsage")
                    || (check == "exhibitedState" && w.Metaclass != "ExhibitStateUsage")) return null;
                return s.Specializations.Where(sp => sp.Kind == "references").Select(sp => sp.TargetId).FirstOrDefault() ?? s.Id;
            // Symbol metadata carries `abstract` / `variation: true` when they hold, nothing otherwise
            case "isAbstract":
                return Meta(s, "abstract") == "true";
            case "isVariation":
                return Meta(s, "variation") == "true";
            case "referenceTarget":
                if ((string?)c["via"] == "type") return Resolved(s).Length == 0 ? null : Resolved(s);
                return s.Specializations.Where(sp => sp.Kind == "subsets").Select(sp => sp.TargetId).FirstOrDefault();
            case "parameters":
            {
                // members the Symbol lists (children and members, own and inherited) that carry a direction
                var ids = new List<string>(s.ChildIds);
                foreach (var x in await MemberIdsAsync(m, s)) if (!ids.Contains(x)) ids.Add(x);
                var pairs = new List<List<string?>>();
                foreach (var x in ids)
                {
                    if (await LookupAsync(m, x) is Symbol ch && Meta(ch, "direction") is { Length: > 0 } d) pairs.Add(Pair(d, ch.Name));
                }
                return SortedPairs(pairs);
            }
            case "variants":
                return Sorted((await ChildrenAsync(m, s)).Where(ch => Meta(ch, "variant") == "true").Select(ch => ch.Name));
            case "typeIsConjugated":
                if (Resolved(s).Length == 0) return null;
                // a conjugated port definition is named "~" + its original's name (SysML spec)
                return (await SymAsync(m, Resolved(s))).Name.StartsWith('~');
            case "direction":
                // the member's direction as the Symbol reports it when listed through the port
                return Meta(s, "direction");
            case "endCount" or "endNames":
            {
                // an end is marked by IsEnd whatever its kind (an end declared in a connection body keeps its written kind)
                var ends = (await ChildrenAsync(m, s)).Where(ch => string.Equals(ch.Kind, "connectorEnd", StringComparison.OrdinalIgnoreCase)
                    || ch.WrittenFacts.IsEnd == true).ToList();
                if (check == "endCount") return ends.Count;
                return ends.Select(e => e.Name).ToList();
            }
            case "multiplicity":
            {
                if (s.Multiplicity is null) return null;
                var lower = s.Multiplicity.Lower;
                var upper = s.Multiplicity.Upper;
                return (lower.Length > 0 ? lower : upper == "*" ? "0" : upper) + ".." + upper;
            }
            case "value":
            {
                // a feature's value is reported in its owner's attribute facts
                var o = await SymAsync(m, owner);
                if (Attribute(o, s.Name) is not AttributeInfo fact) return $"<{s.Name} not in attributes of {owner}>";
                return Runtime.ToJson(fact.Value);
            }
            default:
                throw new InvalidOperationException("unknown check " + check);
        }
    }
}
