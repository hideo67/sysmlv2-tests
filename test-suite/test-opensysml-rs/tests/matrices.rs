//! Every matrix in data/cases/*.json against the OpenSysML Rust client (client/rust),
//! over the locally built sysml-grpc.
//!
//! Only the Symbol API is used: it is OpenSysML's element API, the counterpart of the
//! Pilot's EMF model and sysml-toolkit's ResolvedModel (DISCUSSIONS.md, Step 5 decision).
//! An element is found through the Symbol API's own lookups and listings. What a
//! declaration writes of itself is read from the Symbol's written facts, and a derived
//! property from the properties GetSymbol derives when the request names them
//! (`SymbolOptions::properties`, OpenSysML #2913; DISCUSSIONS.md, Step 76), read as the
//! element-properties readers read them (`Derived`).
//!
//! The Rust client offers the same Symbol methods as the Python client (`Model::get`,
//! `Symbol::children`, `parts`, `attributes`, `attribute_facts`), so each read takes the
//! same route as in the Python suite; a different result is a difference of the client.
use opensysml::{
    Connection, ElementIdentity, ElementProperty, EvalOptions, Instance, Instantiation, Lookup,
    Magnitude, Model, ParseOptions, PropertyValue, Symbol, SymbolOptions, Value as OValue,
};
use serde_json::{json, Value};
use std::collections::HashMap;
use std::fs;
use std::path::PathBuf;

const SUITE: &str = "opensysml-rs";

/// Why a check stops before reaching its last line.
enum Stop {
    /// The API failed or the case could not be run.
    Error(String),
    /// The read is answered early (an element not visible, not listed, not found).
    Answer(Value),
    /// The API offers no way to obtain this information.
    Unsupported(String),
}
use Stop::*;

impl From<opensysml::Error> for Stop {
    fn from(e: opensysml::Error) -> Self {
        Error(e.to_string())
    }
}

type R<T> = Result<T, Stop>;

fn root() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
}

/// Qualified names compared without quoting: OpenSysML spells `CmdPort::~CmdPort`
/// where the textual notation quotes `CmdPort::'~CmdPort'`.
fn norm(qn: &str) -> String {
    qn.replace('\'', "")
}

fn parent(qn: &str) -> &str {
    qn.rfind("::").map_or("", |i| &qn[..i])
}

fn last(qn: &str) -> &str {
    qn.rfind("::").map_or(qn, |i| &qn[i + 2..])
}

fn answer(text: String) -> Stop {
    Answer(json!(text))
}

/// The Symbol API's name lookup, `Model::get(qualified name)`, as written or unquoted.
fn get(m: &Model, qn: &str) -> R<Option<Symbol>> {
    if let Some(s) = m.get(qn)? {
        return Ok(Some(s));
    }
    Ok(m.get(&norm(qn))?)
}

/// Symbol kinds that are not features (internal/semantic/symbols/symbol.go); every other
/// kind, the usages above all, is a feature.
const NON_FEATURE_KINDS: [&str; 10] = ["documentation", "comment", "textualRepresentation", "alias",
    "dependency", "relationship", "namespace", "package", "kermlType", "metaclass"];

fn is_feature_kind(kind: &str) -> bool {
    !NON_FEATURE_KINDS.contains(&kind) && !kind.ends_with("Def")
}

fn sym(m: &Model, qn: &str) -> R<Symbol> {
    get(m, qn)?.ok_or_else(|| answer(format!("<no symbol {qn}>")))
}

/// Members a Symbol lists: children, parts, attributes (own and inherited), and the
/// members its SymbolInfo enumerates (own and inherited, library-inherited ones
/// included), by unquoted id.
fn visible(m: &Model, s: &Symbol) -> R<Vec<(String, Symbol)>> {
    let mut out: Vec<(String, Symbol)> = vec![];
    // s.id() is an id the service reported, so it is looked up as an element id, never resolved
    // as a qualified name from the root (OpenSysML #2205, #2255)
    let listed = m.symbol_with(
        s.id(),
        &SymbolOptions { include_library_members: true, lookup: Lookup::ElementId, ..Default::default() },
    )?;
    // each read as a member of the symbol that lists it, so that relative facts such as
    // direction are stated relative to it (OpenSysML #2251, bound in this client by #3061)
    let members = listed.member_symbols()?;
    for listing in [s.children()?, s.parts()?, s.attributes()?, members] {
        for c in listing {
            let id = norm(c.id());
            match out.iter_mut().find(|(k, _)| *k == id) {
                Some(slot) => slot.1 = c,
                None => out.push((id, c)),
            }
        }
    }
    Ok(out)
}

/// The element's Symbol, read through a path of usages when `path` is not empty, and the
/// Symbol it was read through.
fn resolve(
    m: &Model,
    element: &str,
    path: &[String],
    unnamed: Option<&(String, usize)>,
) -> R<(Symbol, Option<Symbol>)> {
    if let Some((metaclass, index)) = unnamed {
        // the index-th unnamed member of the metaclass declared in `element`
        let (cur, listed) = if let Some((through, rest)) = path.split_last() {
            let (cur, _) = resolve(m, through, rest, None)?;
            let prefix = norm(element) + "::";
            // declared in `element`: its owner as written (an unnamed element's id need not
            // start with its owner's name, as a transition's succession's does not)
            let listed: Vec<Symbol> = visible(m, &cur)?
                .into_iter()
                .map(|(_, c)| c)
                .filter(|c| c.owner_id() == norm(element) || c.id().starts_with(&prefix))
                .collect();
            (cur, listed)
        } else {
            let cur = sym(m, element)?;
            let listed = cur.children()?;
            (cur, listed)
        };
        let found: Vec<Symbol> = listed
            .into_iter()
            // matched on the written metaclass: the Symbol kind of an unnamed transition is actionUsage
            .filter(|c| c.name().is_empty() && c.metaclass().contains(metaclass.as_str()))
            .collect();
        return match found.get(*index) {
            Some(s) => Ok((s.clone(), Some(cur))),
            None => Err(answer(format!(
                "<unnamed {metaclass} #{index} of {element} not listed>"
            ))),
        };
    }
    let Some((first, rest)) = path.split_first() else {
        return Ok((sym(m, element)?, None));
    };
    let mut cur = sym(m, first)?;
    let mut owner = None;
    for step in rest.iter().map(String::as_str).chain([element]) {
        let want = norm(step);
        match visible(m, &cur)?.into_iter().find(|(k, _)| *k == want) {
            Some((_, next)) => {
                owner = Some(cur);
                cur = next;
            }
            None => return Err(answer(format!("<{step} not visible through {}>", cur.id()))),
        }
    }
    Ok((cur, owner))
}

/// The Symbol kind spelled as the spec metaclass: lower camel case, with `Def` for
/// `Definition` and the abbreviated words expanded (`calcDef` -> `CalculationDefinition`).
/// Abbreviations (internal/semantic/symbols/symbol.go): `calc`, `enum`, and a binding,
/// which is a BindingConnectorAsUsage.
fn metaclass_of(kind: &str) -> String {
    if kind == "bindingUsage" {
        return "BindingConnectorAsUsage".into();
    }
    let mut kind = kind.to_string();
    for (short, full) in [("calc", "calculation"), ("enum", "enumeration")] {
        if let Some(rest) = kind.strip_prefix(short) {
            if rest.starts_with(|c: char| c.is_ascii_uppercase()) {
                kind = format!("{full}{rest}");
            }
        }
    }
    if kind.ends_with("Def") {
        kind.push_str("inition");
    }
    let mut chars = kind.chars();
    match chars.next() {
        Some(c) => c.to_uppercase().chain(chars).collect(),
        None => kind,
    }
}

fn magnitude(m: &Magnitude) -> Value {
    match m {
        Magnitude::Integer(n) => json!(n),
        Magnitude::BigInteger(n) => json!(n.to_f64()),
        Magnitude::Rational(q) => json!(q.to_f64()),
        Magnitude::Real(x) => json!(x),
    }
}

/// A scalar value as JSON; anything else as its debug form, which no expectation matches.
fn to_json(v: &OValue) -> Value {
    match v {
        OValue::Integer(n) => json!(n),
        OValue::BigInteger(n) => json!(n.to_f64()),
        OValue::Rational(q) => json!(q.to_f64()),
        OValue::Real(x) => json!(x),
        OValue::Boolean(b) => json!(b),
        OValue::Text(s) => json!(s),
        OValue::Null | OValue::Unset => Value::Null,
        other => json!(format!("<{other:?}>")),
    }
}

fn sorted<T: Ord>(mut v: Vec<T>) -> Vec<T> {
    v.sort();
    v
}

/// E10: the feature's value from the evaluation API (Evaluate), in its part def's scope
/// or with the usage as subject.
fn evaluate(m: &Model, check: &str, element: &str, subject: Option<&str>) -> Value {
    let options = match subject {
        Some(s) => EvalOptions { context: None, subject: Some(s.into()), ..Default::default() },
        None => EvalOptions { context: Some(parent(element).into()), subject: None, ..Default::default() },
    };
    match m.evaluate(last(element), &options) {
        Err(e) => json!(format!("<evaluation failed: {e}>")),
        Ok(ev) => match (&ev.result, check == "evaluatedUnit") {
            (OValue::Quantity(q), true) => json!(q.unit),
            (OValue::Quantity(q), false) => magnitude(&q.magnitude),
            (_, true) => Value::Null,
            (v, false) => to_json(v),
        },
    }
}

/// What a path of feature names reaches in an instantiated object tree.
enum Node<'a> {
    Object(&'a Instance),
    Scalar(OValue),
    List(Vec<Node<'a>>),
    Missing(String),
}

fn instance_by_id(inst: &Instantiation, id: i64) -> Option<&Instance> {
    std::iter::once(&inst.instance)
        .chain(inst.instances())
        .find(|i| i.id() == id)
}

fn walk<'a>(inst: &'a Instantiation, path: &str) -> Node<'a> {
    let resolve = |v: &OValue| match v {
        OValue::InstanceRef(id) => instance_by_id(inst, *id)
            .map(Node::Object)
            .unwrap_or_else(|| Node::Scalar(v.clone())),
        _ => Node::Scalar(v.clone()),
    };
    let mut cur = Node::Object(&inst.instance);
    for name in path.split('.') {
        let Node::Object(obj) = cur else {
            return Node::Missing(format!("<{name}: not an object>"));
        };
        let Some(fv) = obj.feature(name) else {
            return Node::Missing(format!("<no feature {name}>"));
        };
        cur = if !fv.values().is_empty() {
            Node::List(fv.values().iter().map(resolve).collect())
        } else {
            match fv.value() {
                Some(v) => resolve(v),
                None => Node::Scalar(OValue::Null),
            }
        };
    }
    cur
}

fn describe(n: &Node) -> String {
    match n {
        Node::Object(o) => format!("<object {}>", o.type_symbol_id()),
        Node::Scalar(v) => format!("{v:?}"),
        Node::List(l) => format!("<list of {}>", l.len()),
        Node::Missing(why) => why.clone(),
    }
}

/// F10: walk `path` from the object `instantiate(root)` builds.
fn instance_check(ctx: &mut Ctx, m: &Model, c: &Value) -> R<Value> {
    let check = c["check"].as_str().unwrap();
    if check == "ownerPath" {
        return Err(Unsupported(
            "the client does not expose InstancePaths, which lists the paths to an object (issue #1959)".into(),
        ));
    }
    let root = c["element"].as_str().unwrap();
    let key = (m.hash().to_string(), root.to_string());
    let inst = ctx
        .instantiations
        .entry(key)
        .or_insert_with(|| m.instantiate(root).map_err(|e| e.to_string()));
    let inst = match inst {
        Ok(inst) => &*inst,
        Err(e) => return Ok(json!(format!("<instantiation failed: {e}>"))),
    };
    let target = walk(inst, c["path"].as_str().unwrap_or(""));
    Ok(match check {
        "instanceType" => match &target {
            Node::Object(o) => json!(o.type_symbol_id()),
            other => json!(describe(other)),
        },
        "instanceValue" => match &target {
            Node::Scalar(v) => to_json(v),
            other => json!(describe(other)),
        },
        "instanceCount" => json!(match &target {
            Node::List(l) => l.len(),
            Node::Missing(_) => 0,
            _ => 1,
        }),
        _ => {
            let other = walk(inst, c["path2"].as_str().unwrap_or(""));
            json!(matches!((&target, &other), (Node::Object(a), Node::Object(b)) if a.id() == b.id()))
        }
    })
}

struct Ctx {
    instantiations: HashMap<(String, String), Result<Instantiation, String>>,
}

/// The case's `through`: absent, one qualified name, or a path.
fn through(c: &Value) -> Vec<String> {
    match &c["through"] {
        Value::String(s) => vec![s.clone()],
        Value::Array(a) => a.iter().filter_map(|v| v.as_str().map(String::from)).collect(),
        _ => vec![],
    }
}

fn check(ctx: &mut Ctx, m: &Model, c: &Value) -> R<Value> {
    let check = c["check"].as_str().unwrap();
    let element = c["element"].as_str().unwrap();
    let path = through(c);
    let unnamed = c["unnamed"].as_object().map(|u| {
        (
            u["metaclass"].as_str().unwrap().to_string(),
            u["index"].as_u64().unwrap() as usize,
        )
    });
    let via = c["via"].as_str();

    match check {
        "instanceType" | "instanceValue" | "instanceCount" | "endIdentity" | "ownerPath" => {
            return instance_check(ctx, m, c)
        }
        "evaluatedValue" | "evaluatedUnit" => {
            return Ok(evaluate(m, check, element, c["subject"].as_str()))
        }
        "resolve" => {
            // the client's name lookup: Model::symbol resolves a qualified name from the root
            // namespace (imports, aliases, visibility); get is a lookup by reported id
            return match m.symbol(element) {
                Ok(s) => Ok(json!(s.id())),
                Err(opensysml::Error::Model(_)) => Ok(Value::Null),
                Err(e) => Err(e.into()),
            };
        }
        "substates" => {
            let (s, _) = resolve(m, element, &path, None)?;
            let names = s
                .children()?
                .into_iter()
                .filter(|c| c.kind() == "stateUsage")
                .map(|c| c.name().to_string())
                .collect();
            return Ok(json!(sorted::<String>(names)));
        }
        "valueText" => {
            return Err(Unsupported(
                "no Symbol field nor derived property holds an expression's source text".into(),
            ))
        }
        "unnamedPartCount" => {
            // unnamed part usages declared in `element`, among the members the Symbol lists
            let listed: Vec<Symbol> = match path.split_last() {
                Some((through, rest)) => {
                    let (cur, _) = resolve(m, through, rest, None)?;
                    let prefix = norm(element) + "::";
                    visible(m, &cur)?
                        .into_iter()
                        .map(|(_, c)| c)
                        .filter(|c| norm(c.id()).starts_with(&prefix))
                        .collect()
                }
                None => sym(m, element)?.children()?,
            };
            let n = listed
                .iter()
                .filter(|c| c.kind() == "partUsage" && c.name().is_empty())
                .count();
            return Ok(json!(n));
        }
        _ => {}
    }

    let (s, owner) = resolve(m, element, &path, unnamed.as_ref())?;
    let meta = s.metadata();
    if DERIVED_CHECKS.contains(&check)
        || (matches!(check, "endCount" | "endNames") && s.kind().ends_with("Def"))
    {
        // a definition's end features include inherited ones (Type::endFeature); an end's
        // reference is its ownedReferenceSubsetting (with implied relationships, #2068)
        return Derived::new(m, false).check(check, &identity(&s));
    }
    let opt = |v: Option<bool>| v.map_or(Value::Null, |b| json!(b));
    let names = |v: Vec<Symbol>| -> Value {
        json!(sorted(v.iter().map(|c| c.name().to_string()).collect::<Vec<_>>()))
    };
    Ok(match check {
        // written facts (Symbol fields every GetSymbol answer carries)
        "shortName" => if s.short_name().is_empty() { Value::Null } else { json!(s.short_name()) },
        "owner" => if s.owner_id().is_empty() { Value::Null } else { json!(s.owner_id()) },
        "isIndividual" => opt(s.is_individual()),
        "isComposite" => opt(s.is_composite()),
        "isReference" => opt(s.is_reference()),
        "isDefault" => s.declared_value().map_or(Value::Null, |v| json!(v.is_default)),
        "documentation" => json!(sorted(
            s.documentation().into_iter().map(|d| d.body.trim().to_string()).collect::<Vec<_>>()
        )),
        "textualRepresentation" => json!(sorted(
            s.textual_representations()
                .into_iter()
                .map(|r| [r.language, r.body.trim().to_string()])
                .collect::<Vec<_>>()
        )),
        "comments" => {
            // the comments it owns, and the ones written elsewhere `about` it: an about comment
            // is a member of the namespace it is written in, so its annotated element ids are
            // read. A Comment's Symbol carries no body field: its `body` is read as a derived
            // property.
            let mut bodies: Vec<(String, String)> =
                s.comments().into_iter().map(|c| (c.id, c.body.trim().to_string())).collect();
            let root = s.id().split("::").next().unwrap_or("").to_string();
            let mut d = Derived::new(m, false);
            for x in tree(m, &root)? {
                if x.kind() == "comment"
                    && x.annotated_element_ids().iter().any(|a| a == s.id())
                    && !bodies.iter().any(|(id, _)| id == x.id())
                {
                    let b = d.scalar(&identity(&x), "body")?;
                    bodies.push((x.id().to_string(), b.as_str().unwrap_or("").trim().to_string()));
                }
            }
            json!(sorted(bodies.into_iter().map(|(_, b)| b).collect::<Vec<_>>()))
        }
        "annotatedElement" => match s.annotating_metadata()?.first() {
            None => json!(format!("<no annotation of {} readable as a Symbol>", s.id())),
            Some(a) => json!(a.annotated_element_ids()),
        },
        "allSupertypes" => {
            let opts = SymbolOptions { lookup: Lookup::ElementId, all_supertypes: true, ..Default::default() };
            json!(sorted(
                m.symbol_with(s.id(), &opts)?.all_supertypes().into_iter().map(|t| t.id).collect::<Vec<_>>()
            ))
        }
        "name" => json!(s.name()),
        "type" => match s.type_facts() {
            None => return Err(Unsupported("no type_facts".into())),
            // the derived Feature::type, most specific first (resolved_id is the typing as written)
            Some(t) => json!(t.types.first().map_or("", |r| r.id.as_str())),
        },
        "specializations" | "subsettedFeatures" => {
            // OpenSysML's Specialization.kind spelled as the spec metaclass
            let specs: Vec<[String; 2]> = s
                .specializations()
                .into_iter()
                .map(|sp| {
                    let k = match sp.kind.as_str() {
                        "typing" => "FeatureTyping",
                        "subsets" => "Subsetting",
                        "redefines" => "Redefinition",
                        "references" => "ReferenceSubsetting",
                        "specializes" => "Subclassification",
                        other => other,
                    };
                    [k.to_string(), sp.target_id]
                })
                .collect();
            if check == "specializations" {
                json!(sorted(specs))
            } else {
                let subsetted = specs
                    .into_iter()
                    .filter(|[k, _]| {
                        matches!(k.as_str(), "Subsetting" | "Redefinition" | "ReferenceSubsetting")
                    })
                    .map(|[_, t]| t)
                    .collect();
                json!(sorted::<String>(subsetted))
            }
        }
        "types" => match s.type_facts() {
            None => return Err(Unsupported("no type_facts".into())),
            // the derived Feature::type (resolved_id is the typing as written)
            Some(t) => json!(sorted(t.types.iter().map(|r| r.id.clone()).collect::<Vec<_>>())),
        },
        "idRoundTrip" => json!(m.get(s.id())?.is_some_and(|again| again.id() == s.id())),
        "directGenerals" => json!(sorted::<String>(
            s.specializations()
                .into_iter()
                .filter(|sp| sp.kind == "specializes")
                .map(|sp| sp.target_id)
                .collect()
        )),
        "ownedFeatureNames" => names(
            s.children()?
                .into_iter()
                .filter(|c| !c.kind().ends_with("Def"))
                .collect(),
        ),
        "inheritedFeatureNames" => {
            // members the Symbol lists (children, parts, attributes, members) that it does not
            // own, and that are features: Type::inheritedFeature, not inheritedMembership (a doc
            // or comment is not)
            let prefix = norm(s.id()) + "::";
            names(
                visible(m, &s)?
                    .into_iter()
                    .filter(|(id, c)| !id.starts_with(&prefix) && is_feature_kind(c.kind()))
                    .map(|(_, c)| c)
                    .collect(),
            )
        }
        "redefinitions" => {
            let mut out: Vec<[String; 2]> = vec![];
            for c in s.children()? {
                for sp in c.specializations() {
                    if sp.kind == "redefines" {
                        out.push([c.id().to_string(), sp.target_id]);
                    }
                }
            }
            json!(sorted(out))
        }
        "metadataDefs" | "metadataValue" => {
            // the metadata usages annotating the element (prefix, body and `about` forms), the
            // inverse of AnnotatingElement::annotatedElement (OpenSysML #2209)
            let symbols: Vec<Symbol> = s.annotating_metadata()?;
            if check == "metadataDefs" {
                let mut defs: Vec<String> = symbols
                    .iter()
                    .filter_map(|c| c.type_facts().map(|t| t.resolved_id))
                    .collect();
                defs.sort();
                defs.dedup();
                json!(defs)
            } else {
                let Some(first) = symbols.first() else {
                    return Ok(json!(format!("<no annotation of {} readable as a Symbol>", s.id())));
                };
                first
                    .attribute_facts()?
                    .into_iter()
                    .find(|f| f.name == "severity")
                    .and_then(|f| f.value)
                    .map_or(Value::Null, |v| to_json(&v))
            }
        }
        "kind" => json!(metaclass_of(s.kind())),
        // SysML derives both as the reference subsetting's feature, or else the usage itself
        "performedAction" | "exhibitedState" => {
            // the written metaclass tells an exhibited state from a state usage
            let mc = s.metaclass();
            if !matches!(mc, "PerformActionUsage" | "ExhibitStateUsage" | "IncludeUseCaseUsage")
                || (check == "exhibitedState" && mc != "ExhibitStateUsage")
            {
                Value::Null
            } else {
                match s.specializations().into_iter().find(|sp| sp.kind == "references") {
                    Some(sp) => json!(sp.target_id),
                    None => json!(s.id()),
                }
            }
        }
        // Symbol metadata carries `abstract` / `variation: true` when they hold, nothing otherwise
        "isAbstract" => json!(meta.get("abstract").is_some_and(|v| v == "true")),
        "isVariation" => json!(meta.get("variation").is_some_and(|v| v == "true")),
        "referenceTarget" => {
            if via == Some("type") {
                s.type_facts().map_or(Value::Null, |t| json!(t.resolved_id))
            } else {
                s.specializations()
                    .into_iter()
                    .find(|sp| sp.kind == "subsets")
                    .map_or(Value::Null, |sp| json!(sp.target_id))
            }
        }
        "parameters" => {
            // members the Symbol lists that carry a direction in their metadata
            let mut out: Vec<[String; 2]> = vec![];
            for (_, c) in visible(m, &s)? {
                if let Some(d) = c.metadata().get("direction") {
                    out.push([d.clone(), c.name().to_string()]);
                }
            }
            json!(sorted(out))
        }
        // variant usages carry `variant: true` in their metadata
        "variants" => names(
            s.children()?
                .into_iter()
                .filter(|c| c.metadata().get("variant").is_some_and(|v| v == "true"))
                .collect(),
        ),
        "typeIsConjugated" => match s.type_facts() {
            Some(t) if !t.resolved_id.is_empty() => {
                // a conjugated port definition is named "~" + its original's name (SysML spec)
                json!(sym(m, &t.resolved_id)?.name().starts_with('~'))
            }
            _ => Value::Null,
        },
        // the member's direction as the Symbol reports it when listed through the port
        "direction" => meta.get("direction").map_or(Value::Null, |d| json!(d)),
        "multiplicity" => match s.multiplicity() {
            None => Value::Null,
            Some(mu) => {
                let lower = if !mu.lower.is_empty() {
                    mu.lower
                } else if mu.upper == "*" {
                    "0".into()
                } else {
                    mu.upper.clone()
                };
                json!(format!("{lower}..{}", mu.upper))
            }
        },
        "endCount" | "endNames" => {
            // an end is marked by is_end whatever its kind (an end declared in a connection
            // body keeps its written kind)
            let ends: Vec<Symbol> = s
                .children()?
                .into_iter()
                .filter(|c| c.kind() == "connectorEnd" || c.is_end() == Some(true))
                .collect();
            match check {
                "endCount" => json!(ends.len()),
                _ => json!(ends.iter().map(|e| e.name()).collect::<Vec<_>>()),
            }
        }
        "value" => {
            // a feature's value is reported by its owner's attribute_facts()
            let owner = match owner {
                Some(o) => o,
                None => sym(m, parent(element))?,
            };
            match owner.attribute_facts()?.into_iter().find(|f| f.name == s.name()) {
                None => json!(format!("<{} not in attribute_facts of {}>", s.name(), owner.id())),
                Some(f) => f.value.map_or(Value::Null, |v| to_json(&v)),
            }
        }
        other => return Err(Error(format!("unknown check {other}"))),
    })
}

fn matches(actual: &Value, want: &Value) -> bool {
    match (actual.as_f64(), want.as_f64()) {
        (Some(a), Some(w)) => a == w,
        _ => actual == want,
    }
}

/// Parse a model; one the MDK reports errors for makes every case that uses it an error.
fn load(conn: &Connection, file: &str) -> Result<Model, String> {
    let text = fs::read_to_string(root().join("../data").join(file)).map_err(|e| e.to_string())?;
    let model = conn
        .parse_content(&text, &ParseOptions::default())
        .map_err(|e| format!("model not parsed: {e}"))?;
    let errors: Vec<String> = model
        .diagnostics()
        .iter()
        .filter(|d| d.severity == "error")
        .take(2)
        .map(|d| format!("line {}: {}", d.span.as_ref().map_or(0, |s| s.start_line), d.message))
        .collect();
    if !errors.is_empty() {
        return Err(format!("model rejected: {}", errors.join("; ")));
    }
    Ok(model)
}

#[test]
fn matrices() {
    // The service binary is the locally built one, never a downloaded release.
    if std::env::var_os("OPENSYSML_GRPC_BINARY").is_none() {
        std::env::set_var(
            "OPENSYSML_GRPC_BINARY",
            root().join("../../OpenSysML/bin/sysml-grpc"),
        );
    }
    let conn = Connection::private().expect("start sysml-grpc (OPENSYSML_GRPC_BINARY)");

    let mut files: Vec<_> = fs::read_dir(root().join("../data/cases"))
        .unwrap()
        .map(|e| e.unwrap().path())
        .filter(|p| p.extension().is_some_and(|x| x == "json"))
        .collect();
    files.sort();
    let specs: Vec<Value> = files
        .iter()
        .map(|f| serde_json::from_str(&fs::read_to_string(f).unwrap()).unwrap())
        .collect();

    let mut models: HashMap<String, Result<Model, String>> = HashMap::new();
    let mut ctx = Ctx { instantiations: HashMap::new() };
    let mut rows: Vec<[String; 5]> = vec![];
    let mut failed = vec![];
    for s in &specs {
        let matrix = s["matrix"].as_str().unwrap();
        for c in s["cases"].as_array().unwrap() {
            let id = c["id"].as_str().unwrap();
            let file = c["model"].as_str().or(s["model"].as_str()).unwrap();
            let model = models
                .entry(file.to_string())
                .or_insert_with(|| load(&conn, file));
            let result = match model {
                Err(why) => Err(Error(why.clone())),
                Ok(m) => check(&mut ctx, m, c),
            };
            let result = match result {
                Err(Answer(v)) => Ok(v),
                other => other,
            };
            let (outcome, detail) = match result {
                Err(Error(e)) => ("error", e),
                Err(Unsupported(why)) => ("unsupported", why),
                Err(Answer(_)) => unreachable!(),
                Ok(v) => {
                    let accepted = c["accept"]
                        .as_array()
                        .is_some_and(|a| a.iter().any(|w| matches(&v, w)));
                    if matches(&v, &c["expect"]) || accepted {
                        ("pass", String::new())
                    } else {
                        let what = format!("{} {}", c["check"].as_str().unwrap(), c["element"].as_str().unwrap());
                        ("fail", format!("{what}: got {v}, want {}", c["expect"]))
                    }
                }
            };
            println!("{id} {outcome} {detail}");
            if outcome == "fail" || outcome == "error" {
                failed.push(id.to_string());
            }
            rows.push([SUITE.into(), matrix.into(), id.into(), outcome.into(), detail]);
        }
    }
    write_csv(&rows);
    assert!(failed.is_empty(), "{} cases failed or errored", failed.len());
}

fn write_csv(rows: &[[String; 5]]) {
    let dir = std::env::var("RESULTS_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|_| root().join("../results"));
    fs::create_dir_all(&dir).unwrap();
    let q = |s: &str| format!("\"{}\"", s.replace('"', "\"\"").replace('\n', " "));
    let mut out = String::from("suite,matrix,id,outcome,detail\n");
    for r in rows {
        out.push_str(&r.iter().map(|c| q(c)).collect::<Vec<_>>().join(","));
        out.push('\n');
    }
    fs::write(dir.join(format!("{SUITE}.csv")), out).unwrap();
}

/// The derived properties GetSymbol answers when the request names them
/// (`SymbolOptions::properties`, OpenSysML #2913), read for the checks no Symbol field answers.
/// Each read takes the same route through the abstract syntax as the element-properties
/// readers (test-opensysml-py/test_props.py, read_check); only those checks are ported here.
struct Derived<'m> {
    m: &'m Model,
    implied: bool,
    props: HashMap<(String, String), ElementProperty>,
}

/// The checks read from derived properties.
const DERIVED_CHECKS: [&str; 34] = ["entryKind", "doKind", "exitKind", "isParallel", "source",
    "target", "triggerPayload", "guardKind", "effectKind", "payloadTypes", "sourceOutput",
    "targetInput", "sourceFeature", "targetFeature", "relatedFeature", "result", "subject",
    "inputCount", "loopVariable", "payloadArgument", "senderArgument", "receiverArgument",
    "assignedFeature", "exprKind", "instantiatedType", "argumentCount", "argumentReferences",
    "hasResult", "resultType", "exprFunction", "valueKind", "valueOperator", "valueReferences",
    "endReferences"];

/// A Symbol as the element reference a derived read gives.
fn identity(s: &Symbol) -> ElementIdentity {
    ElementIdentity {
        id: s.id().to_string(),
        qualified_name: if s.name().is_empty() { String::new() } else { s.id().to_string() },
        metaclass: s.metaclass().to_string(),
    }
}

type E = Option<ElementIdentity>;

impl<'m> Derived<'m> {
    fn new(m: &'m Model, implied: bool) -> Self {
        Derived { m, implied, props: HashMap::new() }
    }

    fn read(&mut self, e: &ElementIdentity, name: &str) -> R<ElementProperty> {
        let key = (e.id.clone(), name.to_string());
        if !self.props.contains_key(&key) {
            let opts = SymbolOptions {
                lookup: Lookup::ElementId,
                properties: vec![name.to_string()],
                include_implied: self.implied,
                ..Default::default()
            };
            let s = match self.m.symbol_with(&e.id, &opts) {
                Ok(s) => s,
                Err(opensysml::Error::Model(_)) => {
                    return Err(answer(format!("<GetSymbol answers no symbol for {} {}>", e.metaclass, e.id)))
                }
                Err(err) => return Err(err.into()),
            };
            for p in s.properties() {
                self.props.insert((e.id.clone(), p.name.clone()), p);
            }
        }
        let p = self.props.get(&key).cloned().ok_or_else(|| Error(format!("no entry for {name} of {}", e.id)))?;
        if !p.unsupported.is_empty() && !p.defining_class.is_empty() {
            return Err(Unsupported(format!("{name} of {}: {}", e.metaclass, p.unsupported)));
        }
        Ok(p)
    }

    fn elements(&mut self, e: &ElementIdentity, name: &str) -> R<Vec<ElementIdentity>> {
        Ok(self.read(e, name)?.elements().into_iter().cloned().collect())
    }

    fn element(&mut self, e: &E, name: &str) -> R<E> {
        match e {
            None => Ok(None),
            Some(e) => Ok(self.elements(e, name)?.into_iter().next()),
        }
    }

    fn scalar(&mut self, e: &ElementIdentity, name: &str) -> R<Value> {
        Ok(match self.read(e, name)?.value() {
            None => Value::Null,
            Some(PropertyValue::String(s)) => json!(s),
            Some(PropertyValue::Bool(b)) => json!(b),
            Some(PropertyValue::Int(i)) => json!(i),
            Some(PropertyValue::Real(r)) => json!(r),
            Some(PropertyValue::Number(n)) => n.parse::<f64>().map_or(json!(n), |x| json!(x)),
            Some(PropertyValue::Element(x)) => json!(x.qualified_name),
        })
    }

    fn qn(e: &E) -> Value {
        match e {
            Some(e) if !e.qualified_name.is_empty() => json!(e.qualified_name),
            _ => Value::Null,
        }
    }

    fn qn_of(&mut self, e: &E, prop: &str) -> R<Value> {
        Ok(Self::qn(&self.element(e, prop)?))
    }

    /// A referenced feature as its chainingFeatures' qualified names (one if not a chain).
    fn chain_form(&mut self, f: &ElementIdentity) -> R<Vec<Value>> {
        let chain = self.elements(f, "chainingFeature")?;
        let parts = if chain.is_empty() { vec![f.clone()] } else { chain };
        Ok(parts.into_iter().map(|p| Self::qn(&Some(p))).collect())
    }

    /// The value expression of the feature's owned FeatureValue.
    fn value_expr(&mut self, e: &ElementIdentity) -> R<E> {
        let fv = self.elements(e, "ownedMembership")?.into_iter().find(|m| m.metaclass == "FeatureValue");
        self.element(&fv, "value")
    }

    /// Referenced features of an expression, left to right, each in chain form.
    fn references(&mut self, x: &ElementIdentity) -> R<Vec<Vec<Value>>> {
        if x.metaclass == "FeatureReferenceExpression" {
            return Ok(match self.element(&Some(x.clone()), "referent")? {
                Some(f) => vec![self.chain_form(&f)?],
                None => vec![],
            });
        }
        if x.metaclass == "FeatureChainExpression" {
            let args = self.elements(x, "argument")?;
            let mut chain = vec![];
            if let Some(a) = args.first() {
                if let Some(last) = self.references(a)?.pop() {
                    chain = last;
                }
            }
            if let Some(t) = self.element(&Some(x.clone()), "targetFeature")? {
                chain.extend(self.chain_form(&t)?);
            }
            return Ok(vec![chain]);
        }
        let mut out = vec![];
        for a in self.elements(x, "argument")? {
            out.extend(self.references(&a)?);
        }
        Ok(out)
    }

    /// The value of the case's check for element e.
    fn check(&mut self, check: &str, e: &ElementIdentity) -> R<Value> {
        let se = Some(e.clone());
        Ok(match check {
            "isParallel" => self.scalar(e, check)?,
            "entryKind" | "doKind" | "exitKind" | "guardKind" | "effectKind" => {
                let prop = match check {
                    "entryKind" => "entryAction",
                    "doKind" => "doAction",
                    "exitKind" => "exitAction",
                    "guardKind" => "guardExpression",
                    _ => "effectAction",
                };
                self.element(&se, prop)?.map_or(Value::Null, |a| json!(a.metaclass))
            }
            "source" | "target" => self.qn_of(&se, check)?,
            "triggerPayload" => {
                let acc = self.element(&se, "triggerAction")?;
                let p = self.element(&acc, "payloadParameter")?;
                if p.is_some() { self.qn_of(&p, "type")? } else { Value::Null }
            }
            "payloadTypes" => {
                let mut out: Vec<String> = self
                    .elements(e, "payloadType")?
                    .into_iter()
                    .map(|t| t.qualified_name)
                    .collect();
                out.sort();
                json!(out)
            }
            "sourceOutput" | "targetInput" => {
                let prop = if check == "sourceOutput" { "sourceOutputFeature" } else { "targetInputFeature" };
                let f = self.element(&se, prop)?;
                let mut target = Value::Null;
                if let Some(f) = f {
                    for r in self.elements(&f, "ownedRedefinition")? {
                        let t = self.qn_of(&Some(r), "redefinedFeature")?;
                        if !t.is_null() {
                            target = t;
                        }
                    }
                }
                target
            }
            "result" | "subject" => {
                let p = self.element(&se, if check == "result" { "result" } else { "subjectParameter" })?;
                match p {
                    Some(p) => self.scalar(&p, "name")?,
                    None => Value::Null,
                }
            }
            "inputCount" => json!(self.elements(e, "input")?.len()),
            "loopVariable" => {
                // SysML derives ForLoopActionUsage::loopVariable as the first ownedFeature, if a ReferenceUsage
                if e.metaclass != "ForLoopActionUsage" {
                    return Ok(Value::Null);
                }
                match self.element(&se, "ownedFeature")? {
                    Some(f) if f.metaclass == "ReferenceUsage" => Self::qn(&Some(f)),
                    _ => Value::Null,
                }
            }
            "payloadArgument" | "senderArgument" | "receiverArgument" => match self.element(&se, check)? {
                Some(x) => json!(self.references(&x)?),
                None => Value::Null,
            },
            "assignedFeature" => match self.element(&se, "referent")? {
                Some(f) => json!(self.chain_form(&f)?),
                None => Value::Null,
            },
            "exprKind" | "instantiatedType" | "argumentCount" | "argumentReferences" | "hasResult"
            | "resultType" | "exprFunction" => {
                let x = if e.metaclass == "SendActionUsage" {
                    self.element(&se, "payloadArgument")?
                } else {
                    self.value_expr(e)?
                };
                let Some(x) = x else { return Ok(Value::Null) };
                let sx = Some(x.clone());
                match check {
                    "exprKind" => json!(x.metaclass),
                    "instantiatedType" => self.qn_of(&sx, "instantiatedType")?,
                    "exprFunction" => self.qn_of(&sx, "function")?,
                    "argumentCount" => json!(self.elements(&x, "argument")?.len()),
                    "argumentReferences" => {
                        let mut out = vec![];
                        for a in self.elements(&x, "argument")? {
                            out.extend(self.references(&a)?);
                        }
                        json!(out)
                    }
                    _ => {
                        let r = self.element(&sx, "result")?;
                        if check == "hasResult" {
                            json!(r.is_some())
                        } else if r.is_some() {
                            self.qn_of(&r, "type")?
                        } else {
                            Value::Null
                        }
                    }
                }
            }
            "valueKind" | "valueOperator" | "valueReferences" => {
                let Some(x) = self.value_expr(e)? else { return Ok(Value::Null) };
                match check {
                    "valueKind" => json!(x.metaclass),
                    "valueOperator" => self.scalar(&x, "operator")?,
                    _ => json!(self.references(&x)?),
                }
            }
            "endCount" | "endNames" => {
                let prop = if e.metaclass.ends_with("Definition") { "endFeature" } else { "connectorEnd" };
                let ends = self.elements(e, prop)?;
                if check == "endCount" {
                    json!(ends.len())
                } else {
                    let mut out = vec![];
                    for x in ends {
                        out.push(self.scalar(&x, "name")?);
                    }
                    json!(out)
                }
            }
            "endReferences" => {
                // an unwritten end's ReferenceSubsetting is an implied relationship (#2068): only
                // the end's own reference is read with implied relationships included
                let mut ia = Derived::new(self.m, true);
                let mut out = vec![];
                for end in self.elements(e, "connectorEnd")? {
                    let rs = ia.element(&Some(end), "ownedReferenceSubsetting")?;
                    let f = ia.element(&rs, "referencedFeature")?;
                    out.push(match f {
                        Some(f) => json!(self.chain_form(&f)?),
                        None => Value::Null,
                    });
                }
                json!(out)
            }
            "sourceFeature" => match self.element(&se, "sourceFeature")? {
                Some(f) => json!(self.chain_form(&f)?),
                None => Value::Null,
            },
            "targetFeature" | "relatedFeature" => {
                let mut out = vec![];
                for f in self.elements(e, check)? {
                    out.push(self.chain_form(&f)?);
                }
                json!(out)
            }
            other => return Err(Error(format!("not a derived check: {other}"))),
        })
    }
}

/// Every symbol a root package owns, directly or not, by children().
fn tree(m: &Model, root: &str) -> R<Vec<Symbol>> {
    let mut out = vec![];
    let mut seen = std::collections::HashSet::new();
    let mut todo = vec![sym(m, root)?];
    while let Some(cur) = todo.pop() {
        if !seen.insert(cur.id().to_string()) {
            continue;
        }
        todo.extend(cur.children()?);
        out.push(cur);
    }
    Ok(out)
}
