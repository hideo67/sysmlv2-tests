#!/usr/bin/env python3
"""Census phase 2: compare every element's derived-property values with the Pilot's.

Reads results/census-values-<suite>.json, which the census harnesses write for the corpora
CENSUS_VALUES names (default matrix-models; run-census.sh), and writes the comparison as
Markdown to stdout (update-snapshots.sh: census-values-SNAPSHOT.md).

  ./census_values.py                      every MDK against the Pilot, every corpus dumped
  ./census_values.py --examples 5         up to 5 example elements per property and MDK (default 3)

Each dump lists the walked elements (the census's element set: each document's root
namespace, its non-implied owned relationships and their owned related elements,
transitively) with their metaclass, declared name, children as walked, and values. A value
names an element of the set by its index, another element of the corpus (implied, or added
by resolution) as "#+" and its metaclass, and a library element as "#" and its qualified name
("#?" and its metaclass when it has none).

Matching. The roots are paired by their top-level names. Below a matched pair, the two child
lists are aligned in order: first on metaclass and name (a relationship takes the name of the
element it owns), then what is left in each gap on metaclass alone, then on name alone (a
metaclass difference). An element left over has no counterpart; its subtree is not compared.

Comparison. For a matched pair and a property both answer: equal, equal but for order, or
different. The model is compared as written, as the element set is: the corpus's elements
outside the set ("#+") are left out of both values. An element of the set is compared through
the matching, so a reference to an element that has no counterpart differs. Library elements
compare by qualified name, its names unquoted (`'.'` and `.` alike), unnamed ones by metaclass
only. A property whose values are element
ids (`...ElementId`) is read as references to those elements.
"""
import contextlib
import difflib
import io
import json
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

RESULTS = Path(__file__).resolve().parent / "results"
REFERENCE = "pilot-java"
OTHERS = ["opensysml-go-props", "sysml-toolkit-rs"]


def load(suite):
    p = RESULTS / f"census-values-{suite}.json"
    return json.loads(p.read_text())["corpora"] if p.exists() else None


class Dump:
    def __init__(self, elements):
        self.el = elements
        self.by_id = {e["i"]: i for i, e in enumerate(elements) if "i" in e}
        self.parent = {}
        for i, e in enumerate(elements):
            for c in e["c"]:
                self.parent.setdefault(c, i)
        self.roots = [i for i in range(len(elements)) if i not in self.parent]

    def name(self, i):
        """An element's name for matching: its own, or a relationship's owned element's."""
        e = self.el[i]
        if e.get("n"):
            return e["n"]
        for c in e["c"]:
            if self.el[c].get("n"):
                return self.el[c]["n"]
        return ""

    def top_names(self, root):
        return frozenset(self.name(c) for c in self.el[root]["c"])


def align(a, b, da, db, keys):
    """Pairs of (index in a, index in b), aligning on each key in turn within the gaps left."""
    pairs = []

    def run(ia, ib, level):
        if not ia or not ib or level == len(keys):
            return
        ta = [keys[level](da, x) for x in ia]
        tb = [keys[level](db, x) for x in ib]
        sm = difflib.SequenceMatcher(None, ta, tb, autojunk=False)
        last_a = last_b = 0
        for blk in sm.get_matching_blocks():
            run(ia[last_a:blk.a], ib[last_b:blk.b], level + 1)
            for k in range(blk.size):
                pairs.append((ia[blk.a + k], ib[blk.b + k]))
            last_a, last_b = blk.a + blk.size, blk.b + blk.size

    run(a, b, 0)
    return pairs


KEYS = [
    lambda d, i: (d.el[i]["m"], d.name(i)),
    lambda d, i: d.el[i]["m"],
    lambda d, i: d.name(i) or None,
]


def match(ref, other):
    """The reference index -> other index map, and the reference pairs whose metaclass differs."""
    m = {}
    todo = []
    by_top = defaultdict(list)
    for r in other.roots:
        by_top[other.top_names(r)].append(r)
    for r in ref.roots:
        cands = by_top.get(ref.top_names(r))
        if cands:
            todo.append((r, cands.pop(0)))
    while todo:
        a, b = todo.pop()
        m[a] = b
        for x, y in align(ref.el[a]["c"], other.el[b]["c"], ref, other, KEYS):
            if x not in m:
                todo.append((x, y))
    return m


def paths(d):
    """A readable path per element: a named element by its qualified name, any other by its
    owner's path and its position among the owner's children of its metaclass."""
    out = {}
    sys.setrecursionlimit(max(10000, sys.getrecursionlimit()))

    def visit(i, path, scope):
        out[i] = path
        seen = Counter()
        for c in d.el[i]["c"]:
            ce = d.el[c]
            if ce.get("n") and not is_relationship(ce["m"]):
                p = f"{scope}::{ce['n']}" if scope else ce["n"]
                visit(c, p, p)
            else:
                seen[ce["m"]] += 1
                p = f"{path}/{ce['m']}[{seen[ce['m']] - 1}]"
                # the element a relationship owns is named in the relationship's owner's scope
                visit(c, p, scope if is_relationship(ce["m"]) else p)

    for r in d.roots:
        visit(r, "", "")
    return out


def is_relationship(metaclass):
    return metaclass in RELATIONSHIPS or metaclass.endswith(("Membership", "Relationship"))


RELATIONSHIPS = {
    "Specialization", "Subclassification", "FeatureTyping", "Subsetting", "Redefinition",
    "ReferenceSubsetting", "CrossSubsetting", "Conjugation", "PortConjugation", "Disjoining",
    "Differencing", "Intersecting", "Unioning", "FeatureChaining", "FeatureInverting",
    "TypeFeaturing", "Featuring", "Import", "MembershipImport", "NamespaceImport",
    "Annotation", "Dependency", "Association", "Connector", "Succession", "BindingConnector",
    "ConjugatedPortTyping", "Expose", "MembershipExpose", "NamespaceExpose", "FeatureValue",
}


def resolve_ids(key, items, dump):
    """The values of an ...ElementId property as references: an id of the set by its index."""
    if not key.endswith("ElementId"):
        return items
    return [dump.by_id.get(x, "#id") if isinstance(x, str) else x for x in items]


def as_written(items):
    return [x for x in items if not (isinstance(x, str) and x.startswith("#+"))]


def norm(item, side_map):
    """An item comparable across MDKs: an element of the set by its reference index."""
    if isinstance(item, bool) or item is None:
        return item
    if isinstance(item, int):
        return ("@", side_map.get(item, f"unmatched {item}"))
    if isinstance(item, float) and item.is_integer():
        return int(item)
    if isinstance(item, str) and item.startswith("#") and "'" in item:
        # a qualified name with its unrestricted names quoted or not: ControlFunctions::'.'
        return re.sub(r"'((?:[^'\\]|\\.)*)'", r"\1", item)
    return item


def show(item, side_map, ref_paths, own_paths):
    if isinstance(item, int) and not isinstance(item, bool):
        if item in side_map and side_map[item] in ref_paths:
            return ref_paths[side_map[item]] or "(root)"
        return f"{own_paths.get(item, item)} (no counterpart)"
    return json.dumps(item) if not isinstance(item, str) else item


def compare(ref, other, m):
    ident = {i: i for i in range(len(ref.el))}
    inv = {b: a for a, b in m.items()}
    stats = defaultdict(Counter)        # property -> outcome counts
    examples = defaultdict(list)        # property -> [(ref idx, ref value, other value)]
    only = defaultdict(lambda: (Counter(), Counter()))   # property -> items only in ref, only in other
    for a, b in m.items():
        va, vb = ref.el[a]["v"], other.el[b]["v"]
        for key, x in va.items():
            y = vb.get(key)
            if y is None:
                continue
            (ka, xa), = x.items()
            (kb, yb), = y.items()
            if ka in ("u", "x") or kb in ("u", "x"):
                stats[key]["unanswered" if kb in ("u", "x") and ka not in ("u", "x") else "not compared"] += 1
                continue
            xa = as_written(resolve_ids(key, xa, ref))
            yb = as_written(resolve_ids(key, yb, other))
            na = [norm(v, ident) for v in xa]
            nb = [norm(v, inv) for v in yb]
            if na == nb:
                stats[key]["equal"] += 1
            elif sorted(map(repr, na)) == sorted(map(repr, nb)):
                stats[key]["order"] += 1
            else:
                stats[key]["different"] += 1
                examples[key].append((a, xa, yb))
                ca, cb = Counter(map(kind, na)), Counter(map(kind, nb))
                only[key][0].update(ca - cb)
                only[key][1].update(cb - ca)
    return stats, examples, only


def kind(item):
    """An item's kind for the summary: a library element by name, a model element as such."""
    if isinstance(item, tuple):
        return "(model element)" if not str(item[1]).startswith("unmatched") else "(model element without counterpart)"
    return item if isinstance(item, str) else json.dumps(item)


def brief(items, n=8):
    """A value for an example: its first n items, and how many more."""
    if not items:
        return "(empty)"
    more = f", … ({len(items) - n} more)" if len(items) > n else ""
    return ", ".join(items[:n]) + more


def main():
    n_examples = 3
    if "--examples" in sys.argv:
        n_examples = int(sys.argv[sys.argv.index("--examples") + 1])
    ref_all = load(REFERENCE)
    if ref_all is None:
        sys.exit(f"no {RESULTS}/census-values-{REFERENCE}.json; run ./run-census.sh")
    suites = [REFERENCE] + [x for x in OTHERS if load(x) is not None]
    versions = {x: json.loads((RESULTS / f"census-{x}.version.json").read_text()) for x in suites
                if (RESULTS / f"census-{x}.version.json").exists()}
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf):
        sys.path.insert(0, str(RESULTS.parent))
        from report import print_versions
        print_versions(suites, versions)
    head = buf.getvalue().replace("# SysML v2 MDK test results", "# Census phase 2: values compared with the Pilot", 1)
    out = [head.rstrip("\n"), "", "## How to read this", "",
           "Generated by `./census_values.py` from `results/census-values-*.json` (`./run-census.sh`).",
           "For each element the Pilot and an MDK both build (matched from the document roots down)",
           "and each derived property both answer: equal, equal but for order, or different.",
           "References to elements of the model compare through the matching; library elements",
           "by qualified name. See the docstring of `census_values.py` for the rules.", ""]
    for corpus, rc in ref_all.items():
        out += [f"## Corpus {corpus}", ""]
        ref = Dump(rc["elements"])
        ref_paths = paths(ref)
        for suite in OTHERS:
            oc = (load(suite) or {}).get(corpus)
            if oc is None:
                continue
            other = Dump(oc["elements"])
            other_paths = paths(other)
            m = match(ref, other)
            inv = {b: a for a, b in m.items()}
            stats, examples, only = compare(ref, other, m)
            ident = {i: i for i in range(len(ref.el))}
            meta_diff = Counter((ref.el[a]["m"], other.el[b]["m"]) for a, b in m.items()
                                if ref.el[a]["m"] != other.el[b]["m"])
            unmatched_ref = Counter(ref.el[i]["m"] for i in range(len(ref.el)) if i not in m)
            unmatched_other = Counter(other.el[j]["m"] for j in range(len(other.el)) if j not in inv)
            tot = Counter()
            for s in stats.values():
                tot.update(s)
            out += [f"### {suite}", "",
                    f"Elements: Pilot {len(ref.el)}, {suite} {len(other.el)}; matched {len(m)}"
                    f" ({len(ref.el) - len(m)} of the Pilot's and {len(other.el) - len(m)} of {suite}'s without"
                    f" counterpart; {sum(meta_diff.values())} matched with another metaclass).", "",
                    f"Values compared: {tot['equal'] + tot['order'] + tot['different']}: equal {tot['equal']},"
                    f" equal but for order {tot['order']}, different {tot['different']};"
                    f" unanswered by {suite} {tot['unanswered']}.", ""]
            if unmatched_ref or unmatched_other or meta_diff:
                out += ["<details><summary>Elements without counterpart, by metaclass</summary>", "",
                        "|metaclass|Pilot only|" + suite + " only|", "|--|--:|--:|"]
                for mc in sorted(set(unmatched_ref) | set(unmatched_other),
                                 key=lambda k: (-(unmatched_ref[k] + unmatched_other[k]), k)):
                    out.append(f"|{mc}|{unmatched_ref[mc]}|{unmatched_other[mc]}|")
                if meta_diff:
                    out += ["", "|matched with another metaclass (Pilot → " + suite + ")|count|", "|--|--:|"]
                    for (x, y), n in meta_diff.most_common():
                        out.append(f"|{x} → {y}|{n}|")
                out += ["", "</details>", ""]
            rows = sorted(((k, s) for k, s in stats.items() if s["different"] or s["order"]),
                          key=lambda ks: (-ks[1]["different"], -ks[1]["order"], ks[0]))
            out += ["|property|compared|equal|order only|different|unanswered|most often only in the Pilot's value|most often only in " + suite + "'s|",
                    "|--|--:|--:|--:|--:|--:|--|--|"]

            def top(c):
                return "; ".join(f"`{k}` {n}" for k, n in c.most_common(3))

            for k, s in rows:
                c = s["equal"] + s["order"] + s["different"]
                out.append(f"|`{k}`|{c}|{s['equal']}|{s['order']}|{s['different']}|{s['unanswered']}"
                           f"|{top(only[k][0])}|{top(only[k][1])}|")
            same = sorted(k for k, s in stats.items() if not s["different"] and not s["order"]
                          and s["equal"])
            out += ["", f"{len(same)} more properties are equal wherever both answer.", ""]
            if n_examples:
                out += ["<details><summary>Examples of different values</summary>", ""]
                for k, s in rows:
                    if not examples[k]:
                        continue
                    out.append(f"- `{k}`")
                    for a, xa, yb in examples[k][:n_examples]:
                        px = brief([show(v, ident, ref_paths, ref_paths) for v in xa])
                        py = brief([show(v, inv, ref_paths, other_paths) for v in yb])
                        out.append(f"  - `{ref_paths.get(a) or '(root)'}` ({ref.el[a]['m']}): Pilot {px}; {suite} {py}")
                out += ["", "</details>", ""]
    print("\n".join(out))


if __name__ == "__main__":
    main()
