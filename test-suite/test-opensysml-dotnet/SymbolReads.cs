using System.Text.Json.Nodes;
using OpenMBEE.OpenSysML;
using static Suite.Names;

namespace Suite;

/// <summary>
/// Suite opensysml-dotnet: the Symbol API, OpenSysML's element API, the counterpart of the Pilot's
/// EMF model and sysml-toolkit's ResolvedModel (DISCUSSIONS.md, Step 5 decision). A .NET Symbol has
/// the shape of the Java client's (child ids, attribute facts, members with library content), so the
/// reads follow the Java adapter (test-opensysml-java). When the Symbol API has no field for a read,
/// the case is unsupported, and the detail says whether the standard SysML v2 API and Services query
/// API offers the property; the query API is consulted for that note only, never for a value.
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

    /// <summary>Unsupported: the Symbol API has no field for `what`; notes whether the query API offers `prop`.</summary>
    static async Task<Exception> NoSymbolFieldAsync(Model m, string element, string prop, string what)
    {
        var note = "the standard query API does not offer it either";
        try
        {
            var rows = await m.QueryAsync(new Query { Scope = [element], Select = [prop] });
            if (rows.Elements.Any(r => r.Properties.ContainsKey(prop))) note = $"available through the standard query API ({prop})";
        }
        catch (OpenSysMLException)
        {
            // not offered
        }
        return new UnsupportedException($"no Symbol field for {what}; {note}");
    }

    static List<string?> Pair(string a, string? b) => [a, b];

    public static async Task<object?> CheckAsync(Model m, JsonObject c)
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
            case "entryKind" or "doKind" or "exitKind" or "isParallel" or "source" or "target" or "triggerPayload"
                or "guardKind" or "effectKind":
            {
                var prop = check switch
                {
                    "entryKind" => "entryAction", "doKind" => "doAction", "exitKind" => "exitAction",
                    "triggerPayload" => "triggerAction", "guardKind" => "guardExpression", "effectKind" => "effectAction",
                    _ => check,
                };
                throw await NoSymbolFieldAsync(m, element, prop, prop);
            }
            case "payloadTypes" or "sourceOutput" or "targetInput":
            {
                var prop = check switch { "payloadTypes" => "payloadType", "sourceOutput" => "sourceOutputFeature", _ => "targetInputFeature" };
                throw await NoSymbolFieldAsync(m, element, prop, "the flow's " + prop);
            }
            // reads the Symbol API has no field for: unsupported, before the element is even looked up
            case "shortName": throw await NoSymbolFieldAsync(m, Norm(element), "shortName", "the short name");
            case "owner": throw await NoSymbolFieldAsync(m, Norm(element), "owner", "the owner");
            case "isIndividual": throw await NoSymbolFieldAsync(m, Norm(element), "isIndividual", "isIndividual");
            case "result": throw await NoSymbolFieldAsync(m, Norm(element), "result", "the result parameter");
            case "subject": throw await NoSymbolFieldAsync(m, Norm(element), "subjectParameter", "the subject parameter");
            case "documentation" or "comments" or "textualRepresentation":
                throw await NoSymbolFieldAsync(m, Norm(element), check == "comments" ? "comment" : check, check);
            case "isComposite" or "isReference":
                throw await NoSymbolFieldAsync(m, element, check, check);
            case "sourceFeature" or "targetFeature" or "relatedFeature":
                if (unnamed is not null)
                {
                    throw new UnsupportedException($"no Symbol field for {check}; the query API cannot address an unnamed element");
                }
                throw await NoSymbolFieldAsync(m, element, check, check);
            case "allSupertypes":
                throw new UnsupportedException("neither the Symbol nor the query API gives the closure of supertypes");
            case "annotatedElement":
                throw new UnsupportedException("neither the Symbol nor the query API reports what a metadata usage annotates");
            case "payloadArgument" or "senderArgument" or "receiverArgument" or "assignedFeature":
                throw new UnsupportedException("the Symbol API reports no arguments of an action");
            case "valueKind" or "valueOperator" or "valueReferences" or "valueText":
                throw new UnsupportedException("the Symbol API reports a value only as a folded constant, with no expression structure or text");
            case "exprKind" or "instantiatedType" or "argumentCount" or "argumentReferences" or "hasResult" or "resultType" or "exprFunction":
                throw new UnsupportedException("the Symbol API reports neither the arguments of an action nor expression structure, "
                    + "so no constructor expression is reachable");
            case "loopVariable":
                throw new UnsupportedException("the Symbol API has no ForLoopActionUsage::loopVariable, nor the loop's owned features in order");
            case "inputCount":
                throw new UnsupportedException("the Symbol API has no Type::input (the owned and inherited features with direction in or inout)");
            case "isDefault":
                throw new UnsupportedException("neither Symbol nor its attribute facts tell a default from a bound value");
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
                cur = await SymAsync(m, step);
            }
        }
        if (unnamed is not null)
        {
            // the index-th unnamed member of the metaclass declared in the element
            var o = await SymAsync(m, Norm(through.Count == 0 ? element : through[^1]));
            var meta = ((string)unnamed["metaclass"]!).ToLowerInvariant();
            var index = (int)unnamed["index"]!;
            var prefix = Norm(element) + "::";
            var found = (await ScopeSymbolsAsync(m, o, through.Count > 0))
                .Where(ch => ch.Name.Length == 0 && ch.Kind.ToLowerInvariant().Contains(meta, StringComparison.Ordinal)
                    && (through.Count == 0 || Norm(ch.Id).StartsWith(prefix, StringComparison.Ordinal))).ToList();
            if (found.Count <= index) return $"<unnamed {unnamed["metaclass"]} #{index} of {element} not listed>";
            id = found[index].Id;
        }
        var s = await SymAsync(m, id);

        switch (check)
        {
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
                if (s.Kind == "stateUsage")
                {
                    throw new UnsupportedException("the Symbol API kinds an ExhibitStateUsage as stateUsage, so an exhibited state cannot be told from a state usage");
                }
                if (s.Kind != "performActionUsage" || check == "exhibitedState") return null;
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
            case "endCount" or "endNames" or "endReferences":
            {
                if (s.Kind.ToLowerInvariant().EndsWith("def", StringComparison.Ordinal) || s.Kind.EndsWith("Definition", StringComparison.Ordinal))
                {
                    throw new UnsupportedException("the Symbol API does not mark the end features of a definition");
                }
                var ends = (await ChildrenAsync(m, s)).Where(ch => string.Equals(ch.Kind, "connectorEnd", StringComparison.OrdinalIgnoreCase)).ToList();
                if (check == "endCount") return ends.Count;
                if (check == "endNames") return ends.Select(e => e.Name).ToList();
                // an end's reference is reported, if at all, as a subsets/references specialization
                return ends.Select(e => e.Specializations.Where(sp => sp.Kind is "subsets" or "references").Select(sp => sp.TargetId).ToList()).ToList();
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
