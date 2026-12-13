"""Every matrix in data/cases/*.json against the OpenSysML Python client.

Only the Symbol API is used: it is OpenSysML's element API, the counterpart of the
Pilot's EMF model and sysml-toolkit's ResolvedModel (DISCUSSIONS.md, Step 5 decision).
An element is found through the Symbol API's own lookups and listings. What a
declaration writes of itself is read from the Symbol's written facts, and a derived
property from the properties GetSymbol derives when the request names them
(OpenSysML #2913; DISCUSSIONS.md, Step 76): those reads take the same route through
the abstract syntax as suite opensysml-py-props (test_props.read_check). When the
Symbol API offers no read, the result is unsupported, and the detail says whether the
standard SysML v2 API & Services query API offers the property; the query API is
consulted for that note only, never for a value.
"""
import json
import os
from functools import lru_cache
from pathlib import Path

import opensysml
import pytest

DATA = Path(__file__).resolve().parents[1] / "data"
# The service binary is the locally built one, never a downloaded release.
os.environ.setdefault("OPENSYSML_BINARY", str(
    Path(__file__).resolve().parents[2] / "OpenSysML" / "bin" / "sysml-grpc"))

SPECS = [json.loads(p.read_text()) for p in sorted((DATA / "cases").glob("*.json"))]
CASES = [(case.get("model", spec["model"]), case) for spec in SPECS for case in spec["cases"]]


class Unsupported(Exception):
    """The API offers no way to obtain this information."""


class ModelRejected(Exception):
    """The MDK reported errors loading the matrix's model: every case of it is an error."""


@lru_cache(maxsize=None)
def load(model_file):
    m = opensysml.loads((DATA / model_file).read_text())
    if not m.ok:
        errors = [f"line {d.start_line}: {d.message}" for d in m.diagnostics if d.severity == "error"]
        raise ModelRejected("model rejected: " + "; ".join(errors[:2]))
    return m


class SymbolReads:
    """test_props.Api with every property read through GetSymbol: the properties a Symbol
    request names are derived for it (Symbol.derived_properties), with implied
    relationships included in implied_view(). Built on first use (test_props imports
    this module)."""
    _cls = None
    _apis = {}

    @classmethod
    def of(cls, model):
        if cls._cls is None:
            import test_props

            class Reads(test_props.Api):
                def implied_view(self):
                    if self.include_implied:
                        return self
                    if self._with_implied is None:
                        self._with_implied = Reads(self.model, include_implied=True)
                    return self._with_implied

                def find(self, qn):
                    if qn not in self._found:
                        s = self.model.get(name=qn) or self.model.get(name=norm(qn))
                        self._found[qn] = identity(s) if s else None
                    return self._found[qn]

                def read(self, e, *names):
                    test_props.need_id(e)
                    missing = [n for n in names if (e.id, n) not in self._props]
                    if missing:
                        s = self.model.get(id=e.id, properties=missing, include_implied=self.include_implied)
                        if s is None:
                            raise NoSymbol(e)
                        for p in s.derived_properties:
                            self._props[(e.id, p.name)] = p
                    out = []
                    for n in names:
                        p = self._props[(e.id, n)]
                        if p.unsupported and p.defining_class:
                            raise Unsupported(f"{n} of {e.metaclass}: {p.unsupported}")
                        out.append(p)
                    return out
            cls._cls = Reads
        if model.hash not in cls._apis:
            cls._apis[model.hash] = cls._cls(model)
        return cls._apis[model.hash]


class NoSymbol(Exception):
    """GetSymbol answers no symbol for an id a derived read reported."""


def identity(s):
    """A Symbol as the element reference a derived read gives (ElementIdentity)."""
    return opensysml.ElementIdentity(id=s.id, qualified_name=s.id if s.name else "", metaclass=s.metaclass)


# checks read from the properties GetSymbol derives on request (test_props.read_check)
DERIVED_CHECKS = {
    "entryKind", "doKind", "exitKind", "isParallel", "source", "target", "triggerPayload", "guardKind",
    "effectKind", "payloadTypes", "sourceOutput", "targetInput", "sourceFeature", "targetFeature",
    "relatedFeature", "result", "subject", "inputCount", "loopVariable", "payloadArgument",
    "senderArgument", "receiverArgument", "assignedFeature", "exprKind", "instantiatedType",
    "argumentCount", "argumentReferences", "hasResult", "resultType", "exprFunction", "valueKind",
    "valueOperator", "valueReferences",
}


def norm(qn):
    """Qualified names compared without quoting: OpenSysML spells `CmdPort::~CmdPort`
    where the textual notation quotes `CmdPort::'~CmdPort'`."""
    return qn.replace("'", "")


def _sym(model, element):
    s = model.get(element) or model.get(norm(element))
    assert s is not None, f"no symbol {element}"
    return s


_trees = {}


def _tree(model, root):
    """Every symbol a root package owns, directly or not, by children()."""
    key = (model.hash, root)
    if key not in _trees:
        out, todo, seen = [], [_sym(model, root)], set()
        while todo:
            cur = todo.pop()
            if cur.id in seen:
                continue
            seen.add(cur.id)
            out.append(cur)
            todo += cur.children()
        _trees[key] = out
    return _trees[key]


def _visible(s):
    """Members a Symbol lists: children, parts, attributes (own and inherited)."""
    out = {}
    for listing in (s.children(), s.parts(), s.attributes(), s.members(inherited=True, library=True)):
        out.update({norm(c.id): c for c in listing})
    return out


def _resolve(model, element, through, unnamed=None):
    """The element's Symbol, read through a path of usages when `through` is given.
    Returns (symbol, owner symbol) or (message, None) when not visible."""
    path = [] if not through else [through] if isinstance(through, str) else through
    if unnamed:
        # the index-th unnamed member of the metaclass declared in `element`
        if path:
            cur, _ = _resolve(model, path[-1], path[:-1] or None)
            if isinstance(cur, str):
                return cur, None
            # declared in `element`: its owner as written (an unnamed element's id need not
            # start with its owner's name, as a transition's succession's does not)
            listed = [c for c in _visible(cur).values()
                      if c.owner_id == norm(element) or c.id.startswith(norm(element) + "::")]
        else:
            cur = _sym(model, element)
            listed = cur.children()
        # matched on the written metaclass: the Symbol kind of an unnamed transition is actionUsage
        found = [c for c in listed if not c.name and unnamed["metaclass"] in c.metaclass]
        if len(found) <= unnamed["index"]:
            return f"<unnamed {unnamed['metaclass']} #{unnamed['index']} of {element} not listed>", None
        return found[unnamed["index"]], cur
    if not path:
        return _sym(model, element), None
    cur = _sym(model, path[0])
    for step in path[1:] + [element]:
        nxt = _visible(cur).get(norm(step))
        if nxt is None:
            return f"<{step} not visible through {cur.id}>", None
        owner, cur = cur, nxt
    return cur, owner


# Symbol kinds whose words are abbreviated (internal/semantic/symbols/symbol.go): `calc`,
# `enum`, and a binding, which is a BindingConnectorAsUsage.
KIND_WORDS = {"calc": "calculation", "enum": "enumeration"}
KIND_WHOLE = {"bindingUsage": "BindingConnectorAsUsage"}


# Symbol kinds that are not features (internal/semantic/symbols/symbol.go); every other kind,
# the usages above all, is a feature.
NON_FEATURE_KINDS = {"documentation", "comment", "textualRepresentation", "alias", "dependency",
                     "relationship", "namespace", "package", "kermlType", "metaclass"}


def is_feature_kind(kind):
    return kind not in NON_FEATURE_KINDS and not kind.endswith("Def")


def metaclass_of(kind):
    """The Symbol kind spelled as the spec metaclass: lower camel case, with `Def` for
    `Definition` and the abbreviations of KIND_WORDS expanded (`calcDef` -> `CalculationDefinition`)."""
    if kind in KIND_WHOLE:
        return KIND_WHOLE[kind]
    for short, full in KIND_WORDS.items():
        if kind.startswith(short) and kind[len(short):len(short) + 1].isupper():
            kind = full + kind[len(short):]
    if kind.endswith("Def"):
        kind += "inition"
    return kind[:1].upper() + kind[1:]


def _multiplicity(m):
    if m is None:
        return None
    lower = m.lower if m.lower != "" else ("0" if m.upper == "*" else m.upper)
    return f"{lower}..{m.upper}"


def evaluate(model, check, element, subject):
    """E10: the feature's value from the evaluation API (Evaluate), in its part def's scope
    or with the usage as subject."""
    owner, name = element.rsplit("::", 1)
    try:
        v = model.eval(name, subject=subject) if subject else model.eval(name, context_symbol_id=owner)
    except opensysml.errors.OpenSysMLError as e:
        return f"<evaluation failed: {e}>"
    is_quantity = isinstance(v, opensysml.values.Quantity)
    if check == "evaluatedUnit":
        return v.unit.text if is_quantity else None
    return v.magnitude if is_quantity else v


_instances = {}


def instance_check(model, check, root, path, path2):
    """F10: walk `path` from the object instantiate(root) builds."""
    key = (model.hash, root)
    if key not in _instances:
        try:
            _instances[key] = model.instantiate(root)
        except opensysml.errors.OpenSysMLError as e:
            _instances[key] = f"<instantiation failed: {e}>"
    obj = _instances[key]
    if isinstance(obj, str):
        return obj

    def walk(p):
        cur = obj
        for name in p.split("."):
            if not hasattr(cur, "get"):
                return f"<{name}: not an object>"
            cur = cur.get(name)
            if cur is None:
                return f"<no feature {name}>"
        return cur

    target = walk(path)
    if check == "ownerPath":
        # the object's path through its owners: of every path paths() lists, the
        # first that steps through no connector end (an end reaches the object
        # it references, not one it owns)
        if isinstance(target, str):
            return target

        def through_end(p):
            return any(getattr(model.get(s.feature_symbol_id), "kind", None) == "connectorEnd" for s in p.steps)
        owned = [p.path for p in target.paths() if not through_end(p)]
        return owned[0] if owned else f"<no path to {path} through owners only>"
    if check == "instanceType":
        return getattr(target, "type_symbol_id", target)
    if check == "instanceValue":
        return target
    if check == "instanceCount":
        return len(target) if isinstance(target, (list, tuple)) else (0 if isinstance(target, str) else 1)
    other = walk(path2)
    return getattr(target, "id", "a") == getattr(other, "id", "b")


def do_check(model, check, element, through=None, unnamed=None, via=None, subject=None,
             path=None, path2=None):
    if check in ('instanceType', 'instanceValue', 'instanceCount', 'endIdentity', 'ownerPath'):
        return instance_check(model, check, element, path, path2)
    if check in ("evaluatedValue", "evaluatedUnit"):
        return evaluate(model, check, element, subject)
    if check == "resolve":
        # the Symbol API's one name lookup: get(qualified name)
        s = model.get(element) or model.get(norm(element))
        return s.id if s else None
    if check == "valueText":
        raise Unsupported("no Symbol field nor derived property holds an expression's source text")
    if check == "substates":
        s, _ = _resolve(model, element, through)
        if isinstance(s, str):
            return s
        return sorted(c.name for c in s.children() if c.kind == "stateUsage")
    if check == "unnamedPartCount":
        # unnamed part usages declared in `element`, among the members the Symbol lists
        if through:
            cur, _ = _resolve(model, through[-1] if isinstance(through, list) else through,
                              through[:-1] if isinstance(through, list) and len(through) > 1 else None)
            if isinstance(cur, str):
                return cur
            listed = [c for c in _visible(cur).values() if norm(c.id).startswith(norm(element) + "::")]
        else:
            listed = _sym(model, element).children()
        return sum(1 for c in listed if c.kind == "partUsage" and not c.name)
    s, owner = _resolve(model, element, through, unnamed)
    if isinstance(s, str):
        return s
    if check in DERIVED_CHECKS or check == "endReferences" or (
            check in ("endCount", "endNames") and s.kind.endswith("Def")):
        # a definition's end features include inherited ones (Type::endFeature); an end's
        # reference is its ownedReferenceSubsetting (with implied relationships, #2068)
        import test_props
        case = {"check": check, "element": element, "via": via}
        return test_props.read_check(SymbolReads.of(model), identity(s), owner and identity(owner), case)
    # written facts (Symbol fields every GetSymbol answer carries)
    if check == "shortName":
        return s.short_name or None
    if check == "owner":
        return s.owner_id or None
    if check in ("isIndividual", "isComposite", "isReference"):
        return {"isIndividual": s.is_individual, "isComposite": s.is_composite,
                "isReference": s.is_reference}[check]
    if check == "isDefault":
        return s.value.is_default if s.value is not None else None
    if check == "documentation":
        return sorted(d.body.strip() for d in s.documentation)
    if check == "comments":
        # the comments it owns, and the ones written elsewhere `about` it: an about comment is
        # a member of the namespace it is written in, so its annotated_element_ids are read
        bodies = {c.id: c.body for c in s.comments}
        # (a Comment's Symbol carries no body field: its `body` is read as a derived property)
        api = SymbolReads.of(model)
        bodies.update({c.id: api.body(identity(c)) for c in _tree(model, s.id.split("::")[0])
                       if c.kind == "comment" and s.id in (c.annotated_element_ids or [])})
        return sorted(b.strip() for b in bodies.values())
    if check == "textualRepresentation":
        return sorted(([r.language, r.body.strip()] for r in s.textual_representations), key=json.dumps)
    if check == "annotatedElement":
        symbols = s.annotating_metadata()
        if not symbols:
            return f"<no annotation of {s.id} readable as a Symbol>"
        return list(symbols[0].annotated_element_ids or [])
    if check == "allSupertypes":
        return sorted(t.id for t in model.get(id=s.id, all_supertypes=True).all_supertypes)
    if check == "name":
        return s.name
    if check == "type":
        if s.type_facts is None:
            raise Unsupported("no type_facts")
        # the derived Feature::type, most specific first (resolved_id is the typing as written)
        return s.type_facts.types[0].id if s.type_facts.types else ""
    if check in ("specializations", "subsettedFeatures"):
        # OpenSysML's Specialization.kind spelled as the spec metaclass
        kinds = {"typing": "FeatureTyping", "subsets": "Subsetting", "redefines": "Redefinition",
                 "references": "ReferenceSubsetting", "specializes": "Subclassification"}
        specs = [[kinds.get(sp.kind, sp.kind), sp.target_id] for sp in s.specializations]
        if check == "specializations":
            return sorted(specs)
        return sorted(t for k, t in specs if k in ("Subsetting", "Redefinition", "ReferenceSubsetting"))
    if check == "types":
        if s.type_facts is None:
            raise Unsupported("no type_facts")
        # the derived Feature::type (resolved_id is the typing as written)
        return sorted(t.id for t in s.type_facts.types)
    if check == "idRoundTrip":
        again = model.get(s.id)
        return again is not None and again.id == s.id
    if check == "directGenerals":
        return sorted(sp.target_id for sp in s.specializations if sp.kind == "specializes")
    if check == "ownedFeatureNames":
        return sorted(c.name for c in s.children() if not c.kind.endswith("Def"))
    if check == "inheritedFeatureNames":
        # members the Symbol lists (children, parts, attributes) that it does not own, and that
        # are features: Type::inheritedFeature, not inheritedMembership (a doc or comment is not)
        return sorted(c.name for c in _visible(s).values()
                      if not norm(c.id).startswith(norm(s.id) + "::") and is_feature_kind(c.kind))
    if check == "redefinitions":
        return sorted([c.id, sp.target_id] for c in s.children() for sp in c.specializations if sp.kind == "redefines")
    if check in ("metadataDefs", "metadataValue"):
        # the metadata usages annotating the element (prefix, body and `about` forms), the
        # inverse of AnnotatingElement::annotatedElement (OpenSysML #2209)
        symbols = s.annotating_metadata()
        if check == "metadataDefs":
            return sorted({c.type_facts.resolved_id for c in symbols if c.type_facts})
        if not symbols:
            return f"<no annotation of {s.id} readable as a Symbol>"
        facts = {f.name: f.value for f in symbols[0].attribute_facts()}
        return facts.get("severity")
    if check == "kind":
        return metaclass_of(s.kind)
    if check in ("performedAction", "exhibitedState"):
        # SysML derives both as the reference subsetting's feature, or else the usage itself
        # the written metaclass tells an exhibited state from a state usage
        if s.metaclass not in ("PerformActionUsage", "ExhibitStateUsage", "IncludeUseCaseUsage") or (
                check == "exhibitedState" and s.metaclass != "ExhibitStateUsage"):
            return None
        refs = [sp.target_id for sp in s.specializations if sp.kind == "references"]
        return refs[0] if refs else s.id
    if check in ("isAbstract", "isVariation"):
        # Symbol metadata carries `abstract` / `variation: true` when they hold, nothing otherwise
        return s.metadata.get("abstract" if check == "isAbstract" else "variation") == "true"
    if check == "referenceTarget":
        if via == "type":
            return s.type_facts.resolved_id if s.type_facts else None
        targets = [sp.target_id for sp in s.specializations if sp.kind == "subsets"]
        return targets[0] if targets else None
    if check == "parameters":
        # members the Symbol lists that carry a direction in their metadata
        return sorted([c.metadata["direction"], c.name] for c in _visible(s).values() if "direction" in c.metadata)
    if check == "variants":
        # variant usages carry `variant: true` in their metadata
        return sorted(c.name for c in s.children() if c.metadata.get("variant") == "true")
    if check == "typeIsConjugated":
        if s.type_facts is None or not s.type_facts.resolved_id:
            return None
        # a conjugated port definition is named "~" + its original's name (SysML spec)
        return _sym(model, s.type_facts.resolved_id).name.startswith("~")
    if check == "direction":
        # the member's direction as the Symbol reports it when listed through the port
        return s.metadata.get("direction")
    if check == "multiplicity":
        return _multiplicity(s.multiplicity)
    if check in ("endCount", "endNames"):
        # an end is marked by is_end whatever its kind (an end declared in a connection
        # body keeps its written kind)
        ends = [c for c in s.children() if c.kind == "connectorEnd" or c.is_end]
        if check == "endCount":
            return len(ends)
        return [e.name for e in ends]
    if check == "value":
        # a feature's value is reported by its owner's attribute_facts()
        owner = owner or _sym(model, element.rsplit("::", 1)[0])
        facts = {f.name: f for f in owner.attribute_facts()}
        if s.name not in facts:
            return f"<{s.name} not in attribute_facts of {owner.id}>"
        return facts[s.name].value
    raise AssertionError(f"unknown check {check}")


@pytest.mark.parametrize("model_file,case", CASES, ids=[c["id"] for _, c in CASES])
def test_case(model_file, case):
    try:
        actual = do_check(load(model_file), case["check"], case["element"], case.get("through"), case.get("unnamed"),
                          case.get("via"), case.get("subject"), case.get("path"), case.get("path2"))
    except Unsupported as e:
        pytest.skip(f"UNSUPPORTED: {e}")
    except opensysml.errors.ConversionError as e:
        actual = f"<unreadable element: {e}>"
    except NoSymbol as e:
        actual = f"<GetSymbol answers no symbol for {e}>"
    ok = actual == case["expect"] or actual in case.get("accept", [])
    assert ok, f"{case['check']} {case['element']}: got {actual!r}, want {case['expect']!r}"
