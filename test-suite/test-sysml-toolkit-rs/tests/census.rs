//! The derived-property census (data/gen_census.py) against sysml-toolkit's `ResolvedModel`,
//! read as the compatibility reader of suite sysml-toolkit-rs reads a property: owned through
//! `element_properties` when the element carries it, else `derived(element, "<spec name>")`;
//! under the closure policy with the implied library heritage. Runs only with CENSUS set
//! (run-census.sh); writes results/census-sysml-toolkit-rs.json and, for the corpora
//! CENSUS_VALUES names (default matrix-models), every element's values in
//! results/census-values-sysml-toolkit-rs.json (census_values.py, phase 2).
use serde_json::{json, Map, Value};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::fs;
use std::path::PathBuf;
use sysmlv2_parser::json::{ClosurePolicy, Derived, DerivedValue, ElementRef, Reference, ResolvedModel};
use sysmlv2_parser::model::Model;

fn root() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR"))
}

/// carriers, non-empty, empty, unanswered, error
type Counts = [u64; 5];

#[derive(Default)]
struct Census {
    counts: BTreeMap<String, BTreeMap<String, Counts>>,
    notes: BTreeMap<String, String>,
    unknown: BTreeMap<String, u64>,
    seen: HashSet<ElementRef>,
    // phase 2: the walked elements in order, each one's children as walked (non-implied owned
    // relationships, then a relationship's owned related elements) by id, and its values;
    // values is None when this corpus's values are not written
    order: Vec<ElementRef>,
    children: BTreeMap<String, Vec<String>>,
    values: Option<BTreeMap<ElementRef, Vec<(String, Raw)>>>,
}

enum Raw {
    Items(bool, Vec<Item>),
    Why(String),
}

/// One item of a value before elements become indices.
enum Item {
    El(ElementRef),
    Id(String),
    Other(String),
    Scalar(Value),
}

fn owned_items(v: &Value) -> (bool, Vec<Item>) {
    let one = |x: &Value| match x.get("@id").and_then(Value::as_str) {
        Some(id) => (true, Item::Id(id.to_string())),
        None => (false, Item::Scalar(x.clone())),
    };
    match v {
        Value::Null => (false, vec![]),
        Value::Array(a) => {
            let items: Vec<(bool, Item)> = a.iter().map(one).collect();
            (items.iter().any(|(r, _)| *r), items.into_iter().map(|(_, i)| i).collect())
        }
        x => {
            let (r, i) = one(x);
            (r, vec![i])
        }
    }
}

fn reference_item(r: &Reference) -> Item {
    match r {
        Reference::Element(e) => Item::El(*e),
        Reference::External(u) => Item::Id(u.to_string()),
        Reference::Unresolved(s) => Item::Other(format!("#?unresolved {s}")),
        other => Item::Other(format!("#?{other:?}")),
    }
}

fn derived_items(v: &DerivedValue) -> (bool, Vec<Item>) {
    let s = |x: &str| Item::Scalar(Value::String(x.to_string()));
    match v {
        DerivedValue::Null => (false, vec![]),
        DerivedValue::Bool(b) => (false, vec![Item::Scalar(Value::Bool(*b))]),
        DerivedValue::Str(x) | DerivedValue::Literal(x) => (false, vec![s(x)]),
        DerivedValue::Strings(x) | DerivedValue::Literals(x) => (false, x.iter().map(|y| s(y)).collect()),
        DerivedValue::Element(e) => (true, vec![Item::El(*e)]),
        DerivedValue::Elements(es) => (true, es.iter().map(|e| Item::El(*e)).collect()),
        DerivedValue::Reference(r) => (true, vec![reference_item(r)]),
        DerivedValue::References(rs) => (true, rs.iter().map(reference_item).collect()),
        other => (false, vec![Item::Other(format!("{other:?}"))]),
    }
}

fn owned_empty(v: &Value) -> bool {
    match v {
        Value::Null => true,
        Value::Array(a) => a.is_empty(),
        Value::String(s) => s.is_empty(),
        _ => false,
    }
}

fn derived_empty(v: &DerivedValue) -> bool {
    match v {
        DerivedValue::Null => true,
        DerivedValue::Elements(x) => x.is_empty(),
        DerivedValue::References(x) => x.is_empty(),
        DerivedValue::Strings(x) => x.is_empty(),
        DerivedValue::Literals(x) => x.is_empty(),
        _ => false,
    }
}

impl Census {
    /// Items are kept as elements and ids until the walk is done; see `values_json`.
    fn record(&mut self, e: ElementRef, key: &str, reference: bool, items: Vec<Item>) {
        if let Some(values) = self.values.as_mut() {
            values.entry(e).or_default().push((key.into(), Raw::Items(reference, items)));
        }
    }

    fn record_why(&mut self, e: ElementRef, key: &str, why: String) {
        if let Some(values) = self.values.as_mut() {
            values.entry(e).or_default().push((key.into(), Raw::Why(why)));
        }
    }

    /// An element of the walked set by its index, another element of the corpus as "#+" and its
    /// metaclass, a library element as "#" and its qualified
    /// name, or "#?" and its metaclass when it has none; a scalar as itself.
    fn values_json(&self, rm: &mut ResolvedModel) -> Value {
        let index: HashMap<ElementRef, usize> = self.order.iter().enumerate().map(|(i, e)| (*e, i)).collect();
        let by_id: HashMap<String, usize> =
            self.order.iter().enumerate().map(|(i, e)| (rm.element_id(*e).to_string(), i)).collect();
        let element = |rm: &mut ResolvedModel, e: ElementRef| -> Value {
            if let Some(i) = index.get(&e) {
                return json!(i);
            }
            if !rm.is_library_element(e) {
                // an element of the corpus outside the set (implied)
                return Value::String(format!("#+{}", rm.element_type(e)));
            }
            match rm.element_qualified_name(e) {
                Some(qn) if !qn.is_empty() => Value::String(format!("#{qn}")),
                _ => Value::String(format!("#?{}", rm.element_type(e))),
            }
        };
        let item = |rm: &mut ResolvedModel, x: &Item| -> Value {
            match x {
                Item::El(e) => element(rm, *e),
                Item::Id(id) => match by_id.get(id) {
                    Some(i) => json!(i),
                    None => match rm.element_by_id(id) {
                        Some(e) => element(rm, e),
                        None => Value::String("#?external".into()),
                    },
                },
                Item::Other(s) => Value::String(s.clone()),
                Item::Scalar(v) => v.clone(),
            }
        };
        let empty = vec![];
        let mut els = vec![];
        for e in &self.order {
            let id = rm.element_id(*e).to_string();
            let mut o = Map::new();
            o.insert("m".into(), json!(rm.element_type(*e)));
            o.insert("i".into(), json!(id));
            if let Some(n) = rm.element_name(*e) {
                o.insert("n".into(), json!(n));
            }
            let cs: Vec<Value> =
                self.children.get(&id).into_iter().flatten().filter_map(|c| by_id.get(c)).map(|i| json!(i)).collect();
            o.insert("c".into(), Value::Array(cs));
            let mut vs = Map::new();
            for (key, raw) in self.values.as_ref().unwrap().get(e).unwrap_or(&empty) {
                let v = match raw {
                    Raw::Why(why) => json!({ "u": why }),
                    Raw::Items(r, items) => {
                        let a: Vec<Value> = items.iter().map(|x| item(rm, x)).collect();
                        json!({ (if *r { "r" } else { "s" }): a })
                    }
                };
                vs.insert(key.clone(), v);
            }
            o.insert("v".into(), Value::Object(vs));
            els.push(Value::Object(o));
        }
        json!({ "elements": els })
    }

    /// e, its non-implied owned relationships and their owned related elements, transitively,
    /// read off the compact rows (`element_properties` leaves the ownership properties out).
    fn walk(&mut self, rm: &mut ResolvedModel, metaclasses: &Map<String, Value>, rows: &BTreeMap<String, Value>, start: &str) {
        let ids = |v: Option<&Value>| -> Vec<String> {
            match v {
                Some(Value::Array(a)) => a.iter().filter_map(|r| r["@id"].as_str().map(String::from)).collect(),
                Some(o @ Value::Object(_)) => o["@id"].as_str().map(String::from).into_iter().collect(),
                _ => vec![],
            }
        };
        let mut todo = vec![start.to_string()];
        while let Some(id) = todo.pop() {
            let Some(e) = rm.element_by_id(&id) else { continue };
            if !self.seen.insert(e) {
                continue;
            }
            self.order.push(e);
            self.measure(rm, metaclasses, e);
            let Some(row) = rows.get(&id) else { continue };
            let mut kept = vec![];
            for r in ids(row.get("ownedRelationship")).into_iter().rev() {
                let Some(rrow) = rows.get(&r) else { continue };
                if rrow.get("isImplied").and_then(Value::as_bool) == Some(true) {
                    continue;
                }
                let related = ids(rrow.get("ownedRelatedElement"));
                self.children.entry(r.clone()).or_default().extend(related.iter().cloned());
                kept.insert(0, r.clone());
                todo.extend(related);
                todo.push(r);
            }
            let after = self.children.remove(&id).unwrap_or_default();
            kept.extend(after);
            self.children.insert(id.clone(), kept);
        }
    }

    fn measure(&mut self, rm: &mut ResolvedModel, metaclasses: &Map<String, Value>, e: ElementRef) {
        let metaclass = rm.element_type(e).to_string();
        let Some(keys) = metaclasses.get(&metaclass).and_then(Value::as_array) else {
            *self.unknown.entry(metaclass).or_default() += 1;
            return;
        };
        let owned = rm.element_properties(e);
        for k in keys {
            let key = k.as_str().unwrap();
            let name = &key[key.find("::").unwrap() + 2..];
            let n = self.counts.entry(key.into()).or_default().entry(metaclass.clone()).or_default();
            n[0] += 1;
            if let Some(v) = owned.get(name) {
                n[if owned_empty(v) { 2 } else { 1 }] += 1;
                let (r, items) = owned_items(v);
                self.record(e, key, r, items);
                continue;
            }
            match rm.derived(e, name) {
                Derived::Value(v) => {
                    n[if derived_empty(&v) { 2 } else { 1 }] += 1;
                    let (r, items) = derived_items(&v);
                    self.record(e, key, r, items);
                }
                Derived::NotComputed => {
                    n[3] += 1;
                    self.notes.entry(key.into()).or_insert_with(|| "not computed by the toolkit".into());
                    self.record_why(e, key, "not computed by the toolkit".into());
                }
                Derived::NotDeclared => {
                    n[3] += 1;
                    self.notes.entry(key.into()).or_insert_with(|| format!("not declared on {metaclass}"));
                    self.record_why(e, key, format!("not declared on {metaclass}"));
                }
            }
        }
    }
}

#[test]
fn census() {
    if std::env::var_os("CENSUS").is_none() {
        eprintln!("CENSUS not set; skipped");
        return;
    }
    let spec: Value =
        serde_json::from_str(&fs::read_to_string(root().join("../data/census/derived-properties.json")).unwrap()).unwrap();
    let metaclasses = spec["metaclasses"].as_object().unwrap();
    let mut corpora = Map::new();
    let mut value_corpora = Map::new();
    let with_values: HashSet<String> = std::env::var("CENSUS_VALUES")
        .ok()
        .filter(|v| !v.trim().is_empty())
        .unwrap_or_else(|| "matrix-models".into())
        .split(',')
        .map(String::from)
        .collect();
    for (corpus, files) in spec["corpora"].as_object().unwrap() {
        let mut model = Model::new();
        model
            .load_library_dir(&root().join("../../sysml-toolkit/spec-refs/SysML-v2-Release/sysml.library"))
            .expect("standard library (initialise the sysml-toolkit submodule spec-refs/SysML-v2-Release)");
        let files: Vec<&str> = files.as_array().unwrap().iter().map(|f| f.as_str().unwrap()).collect();
        for f in &files {
            model.add_source(*f, &fs::read_to_string(root().join("..").join(f)).unwrap());
        }
        let mut with_errors = vec![];
        for i in 0..model.unit_count() {
            if model.is_library_unit(i) {
                continue;
            }
            let unit = &model.units()[i];
            if unit.diagnostics.iter().any(|d| matches!(d.severity, sysmlv2_parser::diag::Severity::Error)) {
                with_errors.push(unit.name.clone());
            }
        }
        let mut rm = ResolvedModel::build(&model);
        rm.set_closure_policy(ClosurePolicy::Closure { include_implied: true });
        // the compact rows by id; each document's root namespace is the user element that
        // neither a relationship owns nor is itself a relationship
        let rows: BTreeMap<String, Value> = rm
            .built_compact_rows()
            .expect("compact rows of the build")
            .elements()
            .filter_map(|row| row["@id"].as_str().map(String::from).map(|id| (id, row)))
            .collect();
        let roots: Vec<String> = rows
            .iter()
            .filter(|(_, row)| {
                ["owningRelationship", "owningRelatedElement"].iter().all(|k| row.get(*k).map_or(true, Value::is_null))
            })
            .map(|(id, _)| id.clone())
            .collect();
        let mut census = Census::default();
        if with_values.contains(corpus.as_str()) {
            census.values = Some(BTreeMap::new());
        }
        for id in &roots {
            census.walk(&mut rm, metaclasses, &rows, id);
        }
        let counts: Map<String, Value> = census
            .counts
            .iter()
            .map(|(k, m)| (k.clone(), json!(m.iter().map(|(mc, n)| (mc.clone(), json!(n))).collect::<Map<_, _>>())))
            .collect();
        corpora.insert(
            corpus.clone(),
            json!({
                "files": files.len(),
                "filesWithErrors": with_errors,
                "elements": census.seen.len(),
                "counts": counts,
                "notes": census.notes,
                "unknownMetaclasses": census.unknown,
            }),
        );
        println!("{corpus}: {} elements", census.seen.len());
        if census.values.is_some() {
            value_corpora.insert(corpus.clone(), census.values_json(&mut rm));
        }
    }
    let dir = std::env::var("RESULTS_DIR").map(PathBuf::from).unwrap_or_else(|_| root().join("../results"));
    fs::create_dir_all(&dir).unwrap();
    let out = json!({"suite": "sysml-toolkit-rs", "corpora": corpora});
    fs::write(dir.join("census-sysml-toolkit-rs.json"), serde_json::to_string_pretty(&out).unwrap()).unwrap();
    let values = json!({"suite": "sysml-toolkit-rs", "corpora": value_corpora});
    fs::write(dir.join("census-values-sysml-toolkit-rs.json"), serde_json::to_string(&values).unwrap()).unwrap();
}
