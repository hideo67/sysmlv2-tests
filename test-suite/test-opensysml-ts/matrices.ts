// Every matrix in data/cases/*.json against the OpenSysML TypeScript client
// (client/node), in one of two backends, chosen by OPENSYSML_TS_BACKEND:
//   grpc (default; suite opensysml-ts): connect(), a private child of the locally
//     built sysml-grpc;
//   wasm (suite opensysml-ts-wasm): connectWasm(), the locally built sysml-wasm
//     WebAssembly module, with no service process.
//
// Only the Symbol API is used: it is OpenSysML's element API, the counterpart of the
// Pilot's EMF model and sysml-toolkit's ResolvedModel (DISCUSSIONS.md, Step 5 decision).
// A derived property is read from the properties GetSymbol derives when the request names
// them (SymbolLookupOptions.properties, OpenSysML #2913; DISCUSSIONS.md, Step 76), as the
// element-properties readers read them (DerivedReads); sysml-wasm serves no such read. The
// Node client does not bind the Symbol's written facts (symbol_written_facts), so the reads
// the other Symbol suites take from them are unsupported here. When a read is unsupported,
// the detail says whether the standard SysML v2 API & Services query API offers the
// property; the query API is consulted for that note only, never for a value.
//
// A TS ModelSymbol has the shape of the Go client's Symbol (child ids, and the attribute
// facts the service sends), and Model.symbol() takes the service's answer as Go's
// LookupSymbol does, so the reads follow the Go adapter.
import { readFileSync, readdirSync, mkdirSync, writeFileSync } from "node:fs";
import { dirname, join, resolve as resolvePath } from "node:path";
import { fileURLToPath } from "node:url";
import {
  connect,
  connectWasm,
  ElementIdentity,
  MissingCapabilityError,
  SymbolNotFoundError,
} from "@openmbee/opensysml";
import type {
  Connection, ElementProperty, Model, ModelSymbol, SysMLValue, InstanceTree, Instance,
} from "@openmbee/opensysml";

const HERE = dirname(fileURLToPath(import.meta.url));
const DATA = join(HERE, "..", "data");
const OPENSYSML = join(HERE, "..", "..", "OpenSysML");

const BACKEND = process.env.OPENSYSML_TS_BACKEND || "grpc";
if (BACKEND !== "grpc" && BACKEND !== "wasm") {
  throw new Error(`OPENSYSML_TS_BACKEND=${BACKEND}: expected grpc or wasm`);
}
const SUITE = BACKEND === "wasm" ? "opensysml-ts-wasm" : "opensysml-ts";

type Json = null | boolean | number | string | Json[];

interface Case {
  id: string;
  check: string;
  element: string;
  through?: string | string[];
  expect: Json;
  accept?: Json[];
  via?: string;
  model?: string;
  subject?: string;
  path?: string;
  path2?: string;
  unnamed?: { metaclass: string; index: number };
}

/** Why a check stops before its last line: an early answer, or an unsupported read. */
class Answer {
  readonly value: Json;
  constructor(value: Json) {
    this.value = value;
  }
}
class Unsupported {
  readonly why: string;
  constructor(why: string) {
    this.why = why;
  }
}

/** Qualified names compared without quoting: OpenSysML spells `CmdPort::~CmdPort`
 * where the textual notation quotes `CmdPort::'~CmdPort'`. */
const norm = (qn: string): string => qn.replaceAll("'", "");
const parent = (qn: string): string => (qn.includes("::") ? qn.slice(0, qn.lastIndexOf("::")) : "");
const last = (qn: string): string => (qn.includes("::") ? qn.slice(qn.lastIndexOf("::") + 2) : qn);
const byString = (a: string, b: string): number => (a < b ? -1 : a > b ? 1 : 0);
const sortPairs = (v: string[][]): string[][] => v.sort((a, b) => byString(a.join(" "), b.join(" ")));

/** The client's name lookup, Model.symbol(qualified name), as written or unquoted. */
async function lookup(m: Model, qn: string): Promise<ModelSymbol | undefined> {
  for (const name of [qn, norm(qn)]) {
    try {
      return await m.symbol(name);
    } catch (error) {
      if (!(error instanceof SymbolNotFoundError)) {
        throw error;
      }
    }
  }
  return undefined;
}

/** The client's name lookup of a member, read as a member of the type typeId (memberOf,
 * OpenSysML #3061), as written or unquoted, where the backend serves it; otherwise as sym(). */
async function symAsMemberOf(m: Model, qn: string, typeId: string): Promise<ModelSymbol> {
  if (!MEMBER_DIRECTION()) return sym(m, qn);
  for (const name of [qn, norm(qn)]) {
    try {
      return await m.symbolByName(name, { memberOf: typeId });
    } catch (error) {
      if (!(error instanceof SymbolNotFoundError)) {
        throw error;
      }
    }
  }
  throw new Answer(`<no symbol ${qn}>`);
}

async function sym(m: Model, qn: string): Promise<ModelSymbol> {
  const s = await lookup(m, qn);
  if (s === undefined) {
    throw new Answer(`<no symbol ${qn}>`);
  }
  return s;
}

/** Symbol kinds whose words are abbreviated (internal/semantic/symbols/symbol.go): `calc`,
 * `enum`, and a binding, which is a BindingConnectorAsUsage. Spelled as the spec metaclass:
 * `Def` for `Definition` and the abbreviations expanded (`calcDef` -> `CalculationDefinition`). */
function metaclassOf(kind: string): string {
  if (kind === "") {
    return "";
  }
  if (kind === "bindingUsage") {
    return "BindingConnectorAsUsage";
  }
  for (const [short, full] of [["calc", "calculation"], ["enum", "enumeration"]]) {
    const rest = kind.slice(short.length);
    if (kind.startsWith(short) && /^[A-Z]/.test(rest)) {
      kind = full + rest;
    }
  }
  if (kind.endsWith("Def")) {
    kind += "inition";
  }
  return kind[0].toUpperCase() + kind.slice(1);
}

/** Unsupported: a written fact (`what`) the Node client does not bind. The detail notes whether
 * the standard query API offers `prop` (consulted for this note only). sysml-wasm serves no Query. */
async function notBound(m: Model, element: string, prop: string, what: string): Promise<Unsupported> {
  let note = "the standard query API does not offer it either";
  try {
    const rows = await m.query({ scope: [element], select: [prop] });
    if (rows.some((r) => prop in r.properties)) {
      note = `available through the standard query API (${prop})`;
    }
  } catch (error) {
    if (error instanceof MissingCapabilityError) {
      note = "the standard query API is not served by this backend (sysml-wasm has no Query)";
    }
  }
  return new Unsupported(`the Node client does not bind the Symbol's written facts (${what}); ${note}`);
}

/** A scalar value as JSON; anything else as a text no expectation matches. */
function toJson(v: SysMLValue | undefined): Json {
  if (v === undefined) {
    return null;
  }
  switch (v.kind) {
    case "int":
      return Number(v.value);
    case "real":
      return v.value;
    case "rational":
      return Number(v.numerator) / Number(v.denominator);
    case "boolean":
      return v.value;
    case "string":
      return v.value;
    case "null":
    case "unset":
    case "absent":
      return null;
    default:
      return `<${v.kind} value>`;
  }
}

function magnitude(v: SysMLValue & { kind: "quantity" }): Json {
  const mg = v.magnitude;
  switch (mg.kind) {
    case "int":
      return Number(mg.value);
    case "real":
      return mg.value;
    default:
      return Number(mg.numerator) / Number(mg.denominator);
  }
}

/** E10: the feature's value from the evaluation API (Model.eval), in its part def's scope
 * or with the usage as subject. */
async function evaluate(m: Model, c: Case): Promise<Json> {
  let v: SysMLValue;
  try {
    v = await m.eval(last(c.element), c.subject ? { subject: c.subject } : { context: parent(c.element) });
  } catch (error) {
    return `<evaluation failed: ${error}>`;
  }
  if (c.check === "evaluatedUnit") {
    return v.kind === "quantity" ? v.unit : null;
  }
  return v.kind === "quantity" ? magnitude(v) : toJson(v);
}

/** What a path of feature names reaches in an instantiated object tree. */
type Node =
  | { kind: "object"; obj: Instance }
  | { kind: "scalar"; value: SysMLValue }
  | { kind: "list"; items: Node[] }
  | { kind: "missing"; why: string };

function walk(tree: InstanceTree, path: string): Node {
  const resolve = (v: SysMLValue): Node => {
    const obj = v.kind === "instance" ? tree.byId(v.id) : undefined;
    return obj ? { kind: "object", obj } : { kind: "scalar", value: v };
  };
  let cur: Node = { kind: "object", obj: tree.root };
  for (const name of path.split(".")) {
    if (cur.kind !== "object") {
      return { kind: "missing", why: `<${name}: not an object>` };
    }
    const fv = cur.obj.get(name);
    if (fv === undefined) {
      return { kind: "missing", why: `<no feature ${name}>` };
    }
    if (fv.kind === "error") {
      return { kind: "missing", why: `<feature ${name}: ${fv.error}>` };
    }
    cur = fv.kind === "many" ? { kind: "list", items: fv.values.map(resolve) } : resolve(fv.value);
  }
  return cur;
}

const describe = (n: Node): string =>
  n.kind === "object" ? `<object ${n.obj.typeId}>`
  : n.kind === "scalar" ? `<${n.value.kind} value>`
  : n.kind === "list" ? `<list of ${n.items.length}>`
  : n.why;

const instantiations = new Map<string, InstanceTree | string>();

/** F10: walk `path` from the object Model.instantiate(root) builds. */
async function instanceCheck(m: Model, c: Case): Promise<Json> {
  const key = `${m.hash} ${c.element}`;
  if (!instantiations.has(key)) {
    try {
      instantiations.set(key, await m.instantiate(c.element));
    } catch (error) {
      instantiations.set(key, `<instantiation failed: ${error}>`);
    }
  }
  const tree = instantiations.get(key)!;
  if (typeof tree === "string") {
    return tree;
  }
  const target = walk(tree, c.path ?? "");
  switch (c.check) {
    case "ownerPath": {
      // the object's path through its owners: of every path InstancePaths lists, the
      // first that steps through no connector end (an end reaches the object it
      // references, not one it owns)
      if (target.kind !== "object") return describe(target);
      let paths;
      try {
        paths = await m.instancePaths(target.obj);
      } catch (error) {
        if (error instanceof MissingCapabilityError) {
          throw new Unsupported("InstancePaths is not served by this backend (sysml-wasm lacks the instance_paths capability)");
        }
        return `<InstancePaths failed: ${error}>`;
      }
      for (const p of paths) {
        let throughEnd = false;
        for (const step of p.steps) {
          if ((await lookup(m, step.featureSymbolId))?.kind === "connectorEnd") throughEnd = true;
        }
        if (!throughEnd) return p.path;
      }
      return `<no path to ${c.path} through owners only>`;
    }
    case "instanceType":
      return target.kind === "object" ? target.obj.typeId : describe(target);
    case "instanceValue":
      return target.kind === "scalar" ? toJson(target.value) : describe(target);
    case "instanceCount":
      return target.kind === "list" ? target.items.length : target.kind === "object" ? 1 : 0;
  }
  const other = walk(tree, c.path2 ?? "");
  return target.kind === "object" && other.kind === "object" && target.obj.id === other.obj.id;
}

/** Ids of the members a Symbol enumerates (own and inherited, library-inherited ones included),
 * unquoted: ModelSymbol.withLibraryMembers() (DISCUSSIONS.md, Step 16). */
/** Symbol kinds that are not features (internal/semantic/symbols/symbol.go); every other kind,
 * the usages above all, is a feature. */
const NON_FEATURE_KINDS = new Set(["documentation", "comment", "textualRepresentation", "alias", "dependency",
  "relationship", "namespace", "package", "kermlType", "metaclass"]);

function isFeatureKind(kind: string): boolean {
  return !NON_FEATURE_KINDS.has(kind) && !kind.endsWith("Def");
}

/** Where a member declared in an element is looked for: the element's children, or, read through
 * a usage (`part holder : Holder;`), the usage's children and members, since what the usage gets
 * from its definition are inherited memberships (as the Python harness reads them). */
async function scopeSymbols(m: Model, o: ModelSymbol, through: boolean): Promise<ModelSymbol[]> {
  if (!through) return o.children();
  return symbols(m, [...new Set([...o.childIds, ...(await memberIds(o))])]);
}

async function memberIds(s: ModelSymbol): Promise<string[]> {
  return (await s.withLibraryMembers()).members.map((mb) => norm(mb.id));
}

/** The symbols of `ids`, each looked up by its id; one the client cannot find is left out. */
async function symbols(m: Model, ids: readonly string[]): Promise<ModelSymbol[]> {
  const out: ModelSymbol[] = [];
  for (const id of ids) {
    const s = await lookup(m, id);
    if (s !== undefined) {
      out.push(s);
    }
  }
  return out;
}

async function check(m: Model, c: Case): Promise<Json> {
  const through = c.through === undefined ? [] : typeof c.through === "string" ? [c.through] : c.through;
  switch (c.check) {
    case "instanceType": case "instanceValue": case "instanceCount": case "endIdentity": case "ownerPath":
      return instanceCheck(m, c);
    case "evaluatedValue": case "evaluatedUnit":
      return evaluate(m, c);
    case "resolve": {
      // the client's name lookup by qualified name: Model.symbolById resolves it from the root
      // namespace (imports, aliases, visibility); Model.symbol also falls back to a walk by id
      try {
        return (await m.symbolById(c.element)).id;
      } catch (error) {
        if (error instanceof SymbolNotFoundError) return null;
        throw error;
      }
    }
    // written facts: the Node client does not bind them (unsupported before the element is
    // even looked up: unsupported takes precedence over not being visible)
    case "shortName": throw await notBound(m, norm(c.element), "shortName", "the short name");
    case "owner": throw await notBound(m, norm(c.element), "owner", "the owner");
    case "isIndividual": case "isComposite": case "isReference":
      throw await notBound(m, norm(c.element), c.check, c.check);
    case "documentation": case "comments": case "textualRepresentation":
      throw await notBound(m, norm(c.element), c.check === "comments" ? "comment" : c.check, c.check);
    case "annotatedElement":
      throw new Unsupported("the Node client does not bind the Symbol's written facts (annotated element ids)");
    case "isDefault":
      throw new Unsupported("the Node client does not bind the Symbol's written facts (the declared value)");
    case "valueText":
      throw new Unsupported("no Symbol field nor derived property holds an expression's source text");
    case "allSupertypes":
      if (!DERIVED_READS()) throw new Unsupported(NO_DERIVED_READS);
      break;
    default:
      // without derived reads, an end's reference is read from its specializations, as before #2913
      if (DERIVED_CHECKS.has(c.check) && c.check !== "endReferences" && !DERIVED_READS()) throw new Unsupported(NO_DERIVED_READS);
      break;
    case "unnamedPartCount": {
      // unnamed part usages declared in c.element, among the children the Symbol lists
      const scope = norm(through.length > 0 ? through[through.length - 1] : c.element);
      const o = await sym(m, scope);
      const prefix = norm(c.element) + "::";
      return (await scopeSymbols(m, o, through.length > 0))
        .filter((ch) => ch.name === "" && ch.kind === "partUsage" && norm(ch.id).startsWith(prefix)).length;
    }
  }

  let owner = parent(c.element);
  let id = norm(c.element);
  // the Symbol the element is read through, when it is: its member is then looked up as a member
  // of it (memberOf), so that relative facts such as direction are stated relative to it
  // (OpenSysML #2251, bound in this client by #3061), as the Go and Python suites do
  let memberOf = "";
  if (through.length > 0) {
    // each step is read as a member the previous Symbol lists: as a child, in its
    // members (own and inherited), or (for attributes, own and inherited) in its attribute facts
    let cur = await sym(m, norm(through[0]));
    const steps = [...through.slice(1), ...(c.unnamed ? [] : [c.element])];
    for (const raw of steps) {
      const step = norm(raw);
      const visible = cur.childIds.includes(step) || cur.attributes.some((a) => a.name === last(step)) ||
        (await memberIds(cur)).includes(step);
      if (!visible) {
        return `<${step} not visible through ${cur.id}>`;
      }
      owner = cur.id;
      cur = await symAsMemberOf(m, step, cur.id);
      memberOf = owner;
    }
  }
  if (c.unnamed) {
    // the index-th unnamed member of the metaclass declared in c.element
    const o = await sym(m, norm(through.length > 0 ? through[through.length - 1] : c.element));
    const meta = c.unnamed.metaclass;
    const prefix = norm(c.element) + "::";
    // matched on the metaclass, read through a derived read where the backend serves one (the
    // Symbol kind of an unnamed transition is actionUsage), and declared in c.element: its owner
    // (an unnamed element's id need not start with its owner's name, as a transition's
    // succession's does not)
    const found: ModelSymbol[] = [];
    for (const ch of await scopeSymbols(m, o, through.length > 0)) {
      if (ch.name !== "") continue;
      if (DERIVED_READS()) {
        const r = DerivedReads.of(m);
        const e = await r.identity(ch);
        const own = await r.element(e, "owner");
        if (e.metaclass.includes(meta) && (through.length === 0 || norm(own?.qualifiedName ?? "") === norm(c.element))) {
          found.push(ch);
        }
      } else if (ch.kind.toLowerCase().includes(meta.toLowerCase()) &&
        (through.length === 0 || norm(ch.id).startsWith(prefix))) {
        found.push(ch);
      }
    }
    if (found.length <= c.unnamed.index) {
      return `<unnamed ${c.unnamed.metaclass} #${c.unnamed.index} of ${c.element} not listed>`;
    }
    id = found[c.unnamed.index].id;
  }
  const s = memberOf !== "" && !c.unnamed ? await symAsMemberOf(m, id, memberOf) : await sym(m, id);
  const isDef = s.kind.toLowerCase().endsWith("def");
  if (DERIVED_READS() && (DERIVED_CHECKS.has(c.check) || ((c.check === "endCount" || c.check === "endNames") && isDef))) {
    // a definition's end features include inherited ones (Type::endFeature); an end's reference
    // is its ownedReferenceSubsetting (with implied relationships, #2068)
    const r = DerivedReads.of(m);
    return r.check(c.check, await r.identity(s));
  }

  switch (c.check) {
    case "allSupertypes":
      return (await m.symbolByElementId(s.id, { allSupertypes: true })).allSupertypes.map((t) => t.id).sort(byString);
    case "name":
      return s.name;
    case "type":
      if (s.type === undefined) throw new Unsupported("no type info");
      // the derived Feature::type, most specific first (resolvedId is the typing as written)
      return s.type.types[0]?.id ?? "";
    case "specializations": case "subsettedFeatures": {
      // OpenSysML's Specialization kind spelled as the spec metaclass
      const kinds: Record<string, string> = { typing: "FeatureTyping", subsets: "Subsetting", redefines: "Redefinition",
        references: "ReferenceSubsetting", specializes: "Subclassification" };
      const specs = s.specializations.map((sp) => [kinds[sp.kind] ?? sp.kind, sp.targetId]);
      if (c.check === "specializations") return sortPairs(specs);
      return specs.filter(([k]) => ["Subsetting", "Redefinition", "ReferenceSubsetting"].includes(k)).map(([, t]) => t).sort(byString);
    }
    case "types":
      if (s.type === undefined) throw new Unsupported("no type info");
      // the derived Feature::type (resolvedId is the typing as written)
      return s.type.types.map((t) => t.id).sort(byString);
    case "idRoundTrip": {
      const again = await lookup(m, s.id);
      return again !== undefined && again.id === s.id;
    }
    case "substates":
      return (await s.children()).filter((ch) => ch.kind === "stateUsage").map((ch) => ch.name).sort(byString);
    case "directGenerals":
      return s.specializations.filter((sp) => sp.kind === "specializes").map((sp) => sp.targetId).sort(byString);
    case "ownedFeatureNames": case "inheritedFeatureNames": case "redefinitions": {
      const children = (await s.children()).filter((ch) => !ch.kind.toLowerCase().endsWith("def"));
      const owned = children.map((ch) => ch.name);
      if (c.check === "ownedFeatureNames") return owned.sort(byString);
      if (c.check === "redefinitions") {
        return sortPairs(children.flatMap((ch) => ch.specializations.filter((sp) => sp.kind === "redefines").map((sp) => [ch.id, sp.targetId])));
      }
      // members the Symbol lists that it does not own: inherited members, and attribute
      // facts (own and inherited) not among the children
      // features only: Type::inheritedFeature, not inheritedMembership (a doc or comment is not);
      // one entry per member id, since unnamed members all have the name ""
      const byId = new Map((await s.withLibraryMembers()).members
        .filter((mb) => mb.inherited && isFeatureKind(mb.kind)).map((mb) => [mb.id, mb.name] as const));
      const inherited = [...byId.values()];
      for (const a of s.attributes) {
        if (!owned.includes(a.name) && !inherited.includes(a.name)) inherited.push(a.name);
      }
      return inherited.sort(byString);
    }
    case "metadataDefs": case "metadataValue": {
      // the metadata usages annotating the element (prefix, body and `about` forms), the
      // inverse of AnnotatingElement::annotatedElement (OpenSysML #2209)
      const annotations = await s.annotatingMetadata();
      if (c.check === "metadataValue") {
        if (annotations.length === 0) return `<no annotation of ${s.id} readable as a Symbol>`;
        return toJson(annotations[0].attribute("severity")?.value);
      }
      return [...new Set(annotations.map((a) => a.type?.resolvedId ?? "").filter((t) => t !== ""))].sort(byString);
    }
    case "kind":
      return metaclassOf(s.kind);
    case "performedAction":
    case "exhibitedState": {
      // SysML derives both as the reference subsetting's feature, or else the usage itself
      if (s.kind === "stateUsage") {
        // the Symbol kind does not tell an exhibited state from a state usage; its metaclass, read
        // through a derived read, does, where the backend serves one
        if (!DERIVED_READS()) throw new Unsupported("the Symbol API kinds an ExhibitStateUsage as stateUsage, and sysml-wasm serves no derived read of its metaclass");
        const mc = (await DerivedReads.of(m).identity(s)).metaclass;
        if (mc !== "ExhibitStateUsage") return null;
        return s.specializations.find((sp) => sp.kind === "references")?.targetId ?? s.id;
      }
      if (s.kind !== "performActionUsage" || c.check === "exhibitedState") return null;
      return s.specializations.find((sp) => sp.kind === "references")?.targetId ?? s.id;
    }
    // Symbol metadata carries `abstract` / `variation: true` when they hold, nothing otherwise
    case "isAbstract":
      return s.metadata.abstract === "true";
    case "isVariation":
      return s.metadata.variation === "true";
    case "referenceTarget":
      if (c.via === "type") return s.type && s.type.resolvedId !== "" ? s.type.resolvedId : null;
      return s.specializations.find((sp) => sp.kind === "subsets")?.targetId ?? null;
    case "parameters":
      // members the Symbol lists (children and members, own and inherited) that carry a
      // direction in their metadata
      return sortPairs((await symbols(m, [...new Set([...s.childIds, ...(await memberIds(s))])]))
        .filter((ch) => (ch.metadata.direction ?? "") !== "").map((ch) => [ch.metadata.direction, ch.name]));
    case "variants":
      // variant usages carry `variant: true` in their metadata
      return (await s.children()).filter((ch) => ch.metadata.variant === "true").map((ch) => ch.name).sort(byString);
    case "typeIsConjugated": {
      if (s.type === undefined || s.type.resolvedId === "") return null;
      // a conjugated port definition is named "~" + its original's name (SysML spec)
      return (await sym(m, s.type.resolvedId)).name.startsWith("~");
    }
    case "direction":
      // the member's direction as the Symbol reports it when listed through the port
      return s.metadata.direction ?? null;
    case "endReferences": {
      // sysml-wasm: an end's reference is reported, if at all, as a subsets/references specialization
      const ends = (await s.children()).filter((ch) => ch.kind.toLowerCase() === "connectorend");
      return ends.map((e) => e.specializations.filter((sp) => sp.kind === "subsets" || sp.kind === "references").map((sp) => sp.targetId));
    }
    case "endCount": case "endNames": {
      if (isDef) {
        throw new Unsupported("the Symbol kind does not mark the end features of a definition, and sysml-wasm serves no derived read of them");
      }
      // without the written isEnd (not bound by the Node client), an end is told by its kind
      const ends = (await s.children()).filter((ch) => ch.kind.toLowerCase() === "connectorend");
      if (c.check === "endCount") return ends.length;
      return ends.map((e) => e.name);
    }
    case "multiplicity": {
      if (s.multiplicity === undefined) return null;
      const { lower, upper } = s.multiplicity;
      return `${lower !== "" ? lower : upper === "*" ? "0" : upper}..${upper}`;
    }
    case "value": {
      // a feature's value is reported in its owner's attribute facts
      const o = await sym(m, owner);
      const fact = o.attribute(s.name);
      return fact === undefined ? `<${s.name} not in attributes of ${owner}>` : toJson(fact.value);
    }
  }
  throw new Error(`unknown check ${c.check}`);
}

/** Whether the backend derives the properties a Symbol request names (sysml-wasm does not). */
const DERIVED_READS = (): boolean => conn.info.has("symbol_derived_reads");
const MEMBER_DIRECTION = (): boolean => conn.info.has("symbol_member_direction");
const NO_DERIVED_READS = "sysml-wasm serves no derived property on a Symbol read (symbol_derived_reads)";

/** The checks read from derived properties. */
const DERIVED_CHECKS = new Set(["entryKind", "doKind", "exitKind", "isParallel", "source", "target",
  "triggerPayload", "guardKind", "effectKind", "payloadTypes", "sourceOutput", "targetInput", "sourceFeature",
  "targetFeature", "relatedFeature", "result", "subject", "inputCount", "loopVariable", "payloadArgument",
  "senderArgument", "receiverArgument", "assignedFeature", "exprKind", "instantiatedType", "argumentCount",
  "argumentReferences", "hasResult", "resultType", "exprFunction", "valueKind", "valueOperator",
  "valueReferences", "endReferences"]);

type E = ElementIdentity | undefined;

/** The derived properties GetSymbol answers when the request names them, read for the checks no
 * Symbol field answers. Each read takes the same route through the abstract syntax as the
 * element-properties readers (test-opensysml-py/test_props.py, read_check); only those checks are
 * ported here. */
class DerivedReads {
  private static readonly all = new Map<string, DerivedReads>();
  private readonly props = new Map<string, ElementProperty>();
  private withImplied: DerivedReads | undefined;

  private readonly m: Model;
  private readonly implied: boolean;

  private constructor(m: Model, implied: boolean) {
    this.m = m;
    this.implied = implied;
  }

  static of(m: Model): DerivedReads {
    let r = DerivedReads.all.get(m.hash);
    if (r === undefined) {
      r = new DerivedReads(m, false);
      DerivedReads.all.set(m.hash, r);
    }
    return r;
  }

  impliedView(): DerivedReads {
    if (this.implied) return this;
    this.withImplied ??= new DerivedReads(this.m, true);
    return this.withImplied;
  }

  /** A Symbol as the element reference a derived read gives. The Node client does not bind the
   * written metaclass, so it is read from the element's owning relationship, whose
   * ownedRelatedElement lists the element with its metaclass. */
  async identity(s: ModelSymbol): Promise<ElementIdentity> {
    const self = new ElementIdentity({ id: s.id, qualifiedName: s.name === "" ? "" : s.id });
    const rel = await this.element(self, "owningRelationship");
    // (the element form may spell an unnamed element's id otherwise than the Symbol does; an owning
    // relationship that owns one element owns this one)
    const owned = rel === undefined ? [] : await this.elements(rel, "ownedRelatedElement");
    const listed = owned.find((x) => x.id === s.id) ?? (owned.length === 1 ? owned[0] : undefined);
    return new ElementIdentity({ id: s.id, qualifiedName: self.qualifiedName, metaclass: listed?.metaclass ?? metaclassOf(s.kind) });
  }

  async read(e: ElementIdentity, name: string): Promise<ElementProperty> {
    const key = `${e.id}\u0000${name}`;
    if (!this.props.has(key)) {
      let s: ModelSymbol;
      try {
        s = await this.m.symbolByElementId(e.id, { properties: [name], includeImplied: this.implied });
      } catch (error) {
        if (error instanceof SymbolNotFoundError) throw new Answer(`<GetSymbol answers no symbol for ${e.metaclass} ${e.id}>`);
        throw error;
      }
      for (const p of s.properties) this.props.set(`${e.id}\u0000${p.name}`, p);
    }
    const p = this.props.get(key);
    if (p === undefined) throw new Error(`no entry for ${name} of ${e.id}`);
    if (p.unsupported !== "" && p.definingClass !== "") throw new Unsupported(`${name} of ${e.metaclass}: ${p.unsupported}`);
    return p;
  }

  async elements(e: ElementIdentity, name: string): Promise<ElementIdentity[]> {
    return (await this.read(e, name)).elements;
  }

  async element(e: E, name: string): Promise<E> {
    return e === undefined ? undefined : (await this.elements(e, name))[0];
  }

  async scalar(e: ElementIdentity, name: string): Promise<Json> {
    const v = (await this.read(e, name)).value;
    if (v === undefined) return null;
    if (v instanceof ElementIdentity) return v.qualifiedName;
    if (typeof v === "bigint") return Number(v);
    return v;
  }

  static qn(e: E): Json {
    return e === undefined || e.qualifiedName === "" ? null : e.qualifiedName;
  }

  async qnOf(e: E, prop: string): Promise<Json> {
    return DerivedReads.qn(await this.element(e, prop));
  }

  /** A referenced feature as its chainingFeatures' qualified names (one if not a chain). */
  async chainForm(f: ElementIdentity): Promise<Json[]> {
    const chain = await this.elements(f, "chainingFeature");
    return (chain.length > 0 ? chain : [f]).map((p) => DerivedReads.qn(p));
  }

  /** The value expression of the feature's owned FeatureValue. */
  async valueExpr(e: ElementIdentity): Promise<E> {
    const fv = (await this.elements(e, "ownedMembership")).find((x) => x.metaclass === "FeatureValue");
    return this.element(fv, "value");
  }

  /** Referenced features of an expression, left to right, each in chain form. */
  async references(x: ElementIdentity): Promise<Json[][]> {
    if (x.metaclass === "FeatureReferenceExpression") {
      const f = await this.element(x, "referent");
      return f === undefined ? [] : [await this.chainForm(f)];
    }
    if (x.metaclass === "FeatureChainExpression") {
      const args = await this.elements(x, "argument");
      let chain: Json[] = [];
      if (args.length > 0) {
        const refs = await this.references(args[0]);
        if (refs.length > 0) chain = [...refs[refs.length - 1]];
      }
      const t = await this.element(x, "targetFeature");
      if (t !== undefined) chain.push(...(await this.chainForm(t)));
      return [chain];
    }
    const out: Json[][] = [];
    for (const a of await this.elements(x, "argument")) out.push(...(await this.references(a)));
    return out;
  }

  /** The value of the case's check for element e. */
  async check(check: string, e: ElementIdentity): Promise<Json> {
    switch (check) {
      case "isParallel":
        return this.scalar(e, check);
      case "entryKind": case "doKind": case "exitKind": case "guardKind": case "effectKind": {
        const prop = ({ entryKind: "entryAction", doKind: "doAction", exitKind: "exitAction",
          guardKind: "guardExpression", effectKind: "effectAction" } as Record<string, string>)[check];
        return (await this.element(e, prop))?.metaclass ?? null;
      }
      case "source": case "target":
        return this.qnOf(e, check);
      case "triggerPayload": {
        const p = await this.element(await this.element(e, "triggerAction"), "payloadParameter");
        return p === undefined ? null : this.qnOf(p, "type");
      }
      case "payloadTypes":
        return (await this.elements(e, "payloadType")).map((t) => t.qualifiedName).sort(byString);
      case "sourceOutput": case "targetInput": {
        const f = await this.element(e, check === "sourceOutput" ? "sourceOutputFeature" : "targetInputFeature");
        let target: Json = null;
        for (const r of f === undefined ? [] : await this.elements(f, "ownedRedefinition")) {
          target = (await this.qnOf(r, "redefinedFeature")) ?? target;
        }
        return target;
      }
      case "result": case "subject": {
        const p = await this.element(e, check === "result" ? "result" : "subjectParameter");
        return p === undefined ? null : this.scalar(p, "name");
      }
      case "inputCount":
        return (await this.elements(e, "input")).length;
      case "loopVariable": {
        // SysML derives ForLoopActionUsage::loopVariable as the first ownedFeature, if a ReferenceUsage
        if (e.metaclass !== "ForLoopActionUsage") return null;
        const f = await this.element(e, "ownedFeature");
        return f !== undefined && f.metaclass === "ReferenceUsage" ? DerivedReads.qn(f) : null;
      }
      case "payloadArgument": case "senderArgument": case "receiverArgument": {
        const x = await this.element(e, check);
        return x === undefined ? null : this.references(x);
      }
      case "assignedFeature": {
        const f = await this.element(e, "referent");
        return f === undefined ? null : this.chainForm(f);
      }
      case "exprKind": case "instantiatedType": case "argumentCount": case "argumentReferences": case "hasResult":
      case "resultType": case "exprFunction": {
        const x = e.metaclass === "SendActionUsage" ? await this.element(e, "payloadArgument") : await this.valueExpr(e);
        if (x === undefined) return null;
        switch (check) {
          case "exprKind": return x.metaclass;
          case "instantiatedType": return this.qnOf(x, "instantiatedType");
          case "exprFunction": return this.qnOf(x, "function");
          case "argumentCount": return (await this.elements(x, "argument")).length;
          case "argumentReferences": {
            const out: Json[] = [];
            for (const a of await this.elements(x, "argument")) out.push(...(await this.references(a)));
            return out;
          }
        }
        const r = await this.element(x, "result");
        if (check === "hasResult") return r !== undefined;
        return r === undefined ? null : this.qnOf(r, "type");
      }
      case "valueKind": case "valueOperator": case "valueReferences": {
        const x = await this.valueExpr(e);
        if (x === undefined) return null;
        if (check === "valueKind") return x.metaclass;
        if (check === "valueOperator") return this.scalar(x, "operator");
        return this.references(x);
      }
      case "endCount": case "endNames": {
        const ends = await this.elements(e, e.metaclass.endsWith("Definition") ? "endFeature" : "connectorEnd");
        if (check === "endCount") return ends.length;
        const out: Json[] = [];
        for (const x of ends) out.push(await this.scalar(x, "name"));
        return out;
      }
      case "endReferences": {
        // an unwritten end's ReferenceSubsetting is an implied relationship (#2068): only the end's
        // own reference is read with implied relationships included
        const ia = this.impliedView();
        const out: Json[] = [];
        for (const end of await this.elements(e, "connectorEnd")) {
          const f = await ia.element(await ia.element(end, "ownedReferenceSubsetting"), "referencedFeature");
          out.push(f === undefined ? null : await this.chainForm(f));
        }
        return out;
      }
      case "sourceFeature": {
        const f = await this.element(e, "sourceFeature");
        return f === undefined ? null : this.chainForm(f);
      }
      case "targetFeature": case "relatedFeature": {
        const out: Json[] = [];
        for (const f of await this.elements(e, check)) out.push(await this.chainForm(f));
        return out;
      }
    }
    throw new Error(`not a derived check: ${check}`);
  }
}

/** Equal as JSON values; numbers by value. */
function matches(got: Json, want: Json): boolean {
  if (Array.isArray(got) && Array.isArray(want)) {
    return got.length === want.length && got.every((g, i) => matches(g, want[i]));
  }
  return got === want;
}

/** Parse a model; one the MDK reports errors for makes every case that uses it an error. */
async function load(conn: Connection, file: string): Promise<Model | string> {
  let model: Model;
  try {
    model = await conn.loads(readFileSync(join(DATA, file), "utf8"));
  } catch (error) {
    return `model not parsed: ${error}`;
  }
  const errors = model.errors.slice(0, 2).map((d) => `line ${d.startLine ?? 0}: ${d.message}`);
  return errors.length > 0 ? `model rejected: ${errors.join("; ")}` : model;
}

async function open(): Promise<Connection> {
  if (BACKEND === "wasm") {
    // the locally built module and the Go runtime it was built with, never a package's
    const dir = process.env.OPENSYSML_WASM_DIR || join(OPENSYSML, "bin", "wasm", "release");
    return connectWasm({ wasm: join(dir, "sysml-wasm.wasm"), wasmExec: join(dir, "wasm_exec.js") });
  }
  // the service binary is the locally built one, never a downloaded release
  process.env.OPENSYSML_BINARY ||= join(OPENSYSML, "bin", "sysml-grpc");
  return connect();
}

const conn = await open();
const rows: string[][] = [];
let failed = 0;
const models = new Map<string, Model | string>();
for (const file of readdirSync(join(DATA, "cases")).filter((f) => f.endsWith(".json")).sort()) {
  const spec = JSON.parse(readFileSync(join(DATA, "cases", file), "utf8"));
  for (const c of spec.cases as Case[]) {
    const modelFile: string = c.model ?? spec.model;
    if (!models.has(modelFile)) {
      models.set(modelFile, await load(conn, modelFile));
    }
    const model = models.get(modelFile)!;
    let outcome: string;
    let detail = "";
    if (typeof model === "string") {
      outcome = "error";
      detail = model;
    } else {
      try {
        let got: Json;
        try {
          got = await check(model, c);
        } catch (stop) {
          if (!(stop instanceof Answer)) throw stop;
          got = stop.value;
        }
        if (matches(got, c.expect) || (c.accept ?? []).some((a) => matches(got, a))) {
          outcome = "pass";
        } else {
          outcome = "fail";
          detail = `${c.check} ${c.element}: got ${JSON.stringify(got)}, want ${JSON.stringify(c.expect)}`;
        }
      } catch (stop) {
        if (stop instanceof Unsupported) {
          outcome = "unsupported";
          detail = stop.why;
        } else {
          outcome = "error";
          detail = String(stop);
        }
      }
    }
    detail = detail.replace(/\s+/g, " ");
    console.log(`${c.id} ${outcome} ${detail}`);
    if (outcome === "fail" || outcome === "error") failed++;
    rows.push([SUITE, spec.matrix, c.id, outcome, detail]);
  }
}
await conn.close();

const out = resolvePath(process.env.RESULTS_DIR || join(HERE, "..", "results"));
mkdirSync(out, { recursive: true });
const q = (s: string): string => `"${s.replaceAll('"', '""')}"`;
writeFileSync(join(out, `${SUITE}.csv`),
  ["suite,matrix,id,outcome,detail", ...rows.map((r) => r.map(q).join(","))].join("\n") + "\n");
console.log(`${SUITE}: ${rows.length} cases, ${failed} failed or errored`);
process.exitCode = failed > 0 ? 1 : 0;
