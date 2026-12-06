// The derived-property census (data/gen_census.py) against OpenSysML's element properties
// API (GetElementProperties), in process through the Go client, as suite opensysml-go-props
// reads a property. Runs only with CENSUS set (run-census.sh); writes
// results/census-opensysml-go-props.json and, for the corpora CENSUS_VALUES names (default
// matrix-models), every element's values in results/census-values-opensysml-go-props.json
// (census_values.py, phase 2).
package suite

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"github.com/Open-MBEE/OpenSysML/client/opensysml"
)

type censusSpec struct {
	Corpora     map[string][]string `json:"corpora"`
	Metaclasses map[string][]string `json:"metaclasses"`
}

// counts: carriers, non-empty, empty, unanswered, error
type census struct {
	Elements int                           `json:"elements"`
	Counts   map[string]map[string]*[5]int `json:"counts"`
	Notes    map[string]string             `json:"notes"`
	Unknown  map[string]int                `json:"unknownMetaclasses"`
	Files    int                           `json:"files"`
	Errors   []string                      `json:"filesWithErrors"`
	Excluded map[string]string             `json:"excludedByMdk"`
	seen     map[string]bool
	// phase 2: the walked elements in order, each one's children as walked (non-implied owned
	// relationships, then a relationship's owned related elements), declared name and values;
	// values is nil when this corpus's values are not written
	order    []opensysml.ElementRef
	children map[string][]string
	names    map[string]string
	values   map[string]map[string]rawValue
}

// rawValue is one property's answer before element ids become indices: kind r (elements),
// s (scalars), u (unanswered) or x (error).
type rawValue struct {
	kind  string
	items []opensysml.PropertyValue
	why   string
}

// uuidLike: 8-4-4-4-12 hexadecimal digits.
func uuidLike(id string) bool {
	if len(id) != 36 {
		return false
	}
	for i, r := range id {
		switch i {
		case 8, 13, 18, 23:
			if r != '-' {
				return false
			}
		default:
			if !strings.ContainsRune("0123456789abcdefABCDEF", r) {
				return false
			}
		}
	}
	return true
}

func (c *census) record(id, key string, v rawValue) {
	if c.values == nil {
		return
	}
	if c.values[id] == nil {
		c.values[id] = map[string]rawValue{}
	}
	c.values[id][key] = v
}

// valuesJSON: an element of the walked set by its index, another element of the corpus as "#+"
// and its metaclass, a library element as "#" and its qualified name, or "#?" and its metaclass when it has none (an unnamed library member's
// path, owner/Metaclass[i], is no name); a scalar as itself.
func (c *census) valuesJSON() map[string]any {
	index := map[string]int{}
	for i, e := range c.order {
		index[e.ID] = i
	}
	item := func(v opensysml.PropertyValue) any {
		switch {
		case v.Element != nil:
			if i, ok := index[v.Element.ID]; ok {
				return i
			}
			if !uuidLike(v.Element.ID) {
				// an element of the corpus outside the set (implied): model ids are positional,
				// library ids are UUIDs
				return "#+" + v.Element.Metaclass
			}
			if qn := v.Element.QualifiedName; qn != "" && !strings.Contains(qn, "/") {
				return "#" + qn
			}
			return "#?" + v.Element.Metaclass
		case v.String != nil:
			return *v.String
		case v.Bool != nil:
			return *v.Bool
		case v.Int != nil:
			return *v.Int
		case v.Real != nil:
			return *v.Real
		case v.Number != nil:
			return *v.Number
		}
		return nil
	}
	els := make([]map[string]any, len(c.order))
	for i, e := range c.order {
		o := map[string]any{"m": e.Metaclass, "i": e.ID}
		if n := c.names[e.ID]; n != "" {
			o["n"] = n
		}
		cs := []int{}
		for _, ch := range c.children[e.ID] {
			if j, ok := index[ch]; ok {
				cs = append(cs, j)
			}
		}
		o["c"] = cs
		vs := map[string]any{}
		for key, v := range c.values[e.ID] {
			switch v.kind {
			case "u", "x":
				vs[key] = map[string]any{v.kind: v.why}
			default:
				a := []any{}
				for _, x := range v.items {
					a = append(a, item(x))
				}
				vs[key] = map[string]any{v.kind: a}
			}
		}
		o["v"] = vs
		els[i] = o
	}
	return map[string]any{"elements": els}
}

func (c *census) note(key, why string) {
	if _, ok := c.Notes[key]; !ok {
		c.Notes[key] = strings.Join(strings.Fields(why), " ")
	}
}

func emptyValues(vs []opensysml.PropertyValue) bool {
	for _, v := range vs {
		if v.String != nil && *v.String == "" {
			continue
		}
		return false
	}
	return true
}

func (c *census) measure(ctx context.Context, cl opensysml.Client, m *opensysml.Model, e opensysml.ElementRef, keys []string) {
	names := make([]string, len(keys))
	for i, k := range keys {
		names[i] = k[strings.Index(k, "::")+2:]
	}
	r, err := cl.ElementProperties(ctx, m, e.ID, names...)
	for i, key := range keys {
		byMeta := c.Counts[key]
		if byMeta == nil {
			byMeta = map[string]*[5]int{}
			c.Counts[key] = byMeta
		}
		n := byMeta[e.Metaclass]
		if n == nil {
			n = &[5]int{}
			byMeta[e.Metaclass] = n
		}
		n[0]++
		if err != nil {
			n[4]++
			c.note(key, err.Error())
			c.record(e.ID, key, rawValue{kind: "x", why: err.Error()})
			continue
		}
		p := r.Property(names[i])
		switch {
		case p == nil:
			n[3]++
			c.note(key, "no entry in the answer")
			c.record(e.ID, key, rawValue{kind: "u", why: "no entry in the answer"})
		case p.DefiningClass == "":
			n[3]++
			c.note(key, "not declared on "+e.Metaclass+": "+p.Unsupported)
			c.record(e.ID, key, rawValue{kind: "u", why: "not declared on " + e.Metaclass + ": " + p.Unsupported})
		case p.Unsupported != "":
			n[3]++
			c.note(key, p.Unsupported)
			c.record(e.ID, key, rawValue{kind: "u", why: p.Unsupported})
		default:
			if emptyValues(p.Values) {
				n[2]++
			} else {
				n[1]++
			}
			kind := "s"
			for _, v := range p.Values {
				if v.Element != nil {
					kind = "r"
				}
			}
			c.record(e.ID, key, rawValue{kind: kind, items: p.Values})
		}
	}
}

// walk: e, its non-implied owned relationships and their owned related elements, transitively.
func (c *census) walk(ctx context.Context, t *testing.T, cl opensysml.Client, m *opensysml.Model, metaclasses map[string][]string, start opensysml.ElementRef) {
	todo := []opensysml.ElementRef{start}
	for len(todo) > 0 {
		e := todo[len(todo)-1]
		todo = todo[:len(todo)-1]
		if c.seen[e.ID] {
			continue
		}
		c.seen[e.ID] = true
		c.Elements++
		c.order = append(c.order, e)
		if keys, ok := metaclasses[e.Metaclass]; ok {
			c.measure(ctx, cl, m, e, keys)
		} else {
			c.Unknown[e.Metaclass]++
		}
		r, err := cl.ElementProperties(ctx, m, e.ID, "ownedRelationship", "declaredName")
		if err != nil {
			t.Logf("ownedRelationship of %s: %v", e.ID, err)
			continue
		}
		if p := r.Property("declaredName"); p != nil && len(p.Values) == 1 && p.Values[0].String != nil {
			c.names[e.ID] = *p.Values[0].String
		}
		owned := r.Property("ownedRelationship").Elements()
		var kept []string
		for i := len(owned) - 1; i >= 0; i-- {
			rel, err := cl.ElementProperties(ctx, m, owned[i].ID, "isImplied", "ownedRelatedElement")
			if err != nil {
				t.Logf("relationship %s: %v", owned[i].ID, err)
				continue
			}
			if p := rel.Property("isImplied"); p != nil && len(p.Values) == 1 && p.Values[0].Bool != nil && *p.Values[0].Bool {
				continue
			}
			related := rel.Property("ownedRelatedElement").Elements()
			for _, x := range related {
				c.children[owned[i].ID] = append(c.children[owned[i].ID], x.ID)
			}
			kept = append([]string{owned[i].ID}, kept...)
			todo = append(todo, related...)
			todo = append(todo, owned[i])
		}
		c.children[e.ID] = append(kept, c.children[e.ID]...)
	}
}

func TestCensus(t *testing.T) {
	if os.Getenv("CENSUS") == "" {
		t.Skip("CENSUS not set")
	}
	raw, err := os.ReadFile(filepath.Join("..", "data", "census", "derived-properties.json"))
	if err != nil {
		t.Fatal(err)
	}
	var spec censusSpec
	if err := json.Unmarshal(raw, &spec); err != nil {
		t.Fatal(err)
	}
	ctx := context.Background()
	cl, err := opensysml.New()
	if err != nil {
		t.Fatal(err)
	}
	defer cl.Close()

	valueCorpora := map[string]bool{}
	vc := os.Getenv("CENSUS_VALUES")
	if strings.TrimSpace(vc) == "" {
		vc = "matrix-models"
	}
	for _, n := range strings.Split(vc, ",") {
		valueCorpora[n] = true
	}
	valuesCorpora := map[string]any{}
	out := map[string]any{"suite": "opensysml-go-props"}
	corpora := map[string]*census{}
	out["corpora"] = corpora
	for name, files := range spec.Corpora {
		paths := make([]string, len(files))
		for i, f := range files {
			paths[i] = filepath.Join("..", f)
		}
		c := &census{Counts: map[string]map[string]*[5]int{}, Notes: map[string]string{},
			Unknown: map[string]int{}, Files: len(files), Errors: []string{}, seen: map[string]bool{},
			Excluded: map[string]string{}, children: map[string][]string{}, names: map[string]string{}}
		if valueCorpora[name] {
			c.values = map[string]map[string]rawValue{}
		}
		// a document with an error diagnostic makes GetElementProperties refuse the whole
		// model; such documents are left out (excludedByMdk) and the rest parsed again
		var m *opensysml.Model
		for {
			var err error
			m, err = cl.ParseFiles(ctx, paths)
			if err != nil {
				t.Fatalf("%s: %v", name, err)
			}
			bad := map[string]string{}
			for _, d := range m.Errors() {
				if d.Span == nil || d.Span.File == "" {
					c.Errors = append(c.Errors, "(no file): "+d.Message)
					continue
				}
				if _, ok := bad[d.Span.File]; !ok {
					bad[d.Span.File] = fmt.Sprintf("line %d: %s", d.Span.StartLine, d.Message)
				}
			}
			if len(bad) == 0 {
				break
			}
			var kept []string
			for _, p := range paths {
				if why, ok := bad[p]; ok {
					c.Excluded[strings.TrimPrefix(p, "../")] = why
				} else {
					kept = append(kept, p)
				}
			}
			if len(kept) == len(paths) {
				// errors in files not among the inputs: keep the model as it is
				for f, why := range bad {
					c.Errors = append(c.Errors, f+": "+why)
				}
				break
			}
			paths = kept
		}
		// each document's root namespace: the owning namespace of its top-level members
		for _, root := range m.Roots {
			for _, child := range root.ChildIDs {
				r, err := cl.ElementProperties(ctx, m, child, "owningNamespace")
				var fe *opensysml.FailureError
				if errors.As(err, &fe) {
					t.Logf("top-level %s: %v", child, err)
					continue
				}
				if err != nil {
					t.Fatal(err)
				}
				ns := r.Property("owningNamespace").Elements()
				if len(ns) == 1 {
					c.walk(ctx, t, cl, m, spec.Metaclasses, ns[0])
				} else {
					c.walk(ctx, t, cl, m, spec.Metaclasses, r.Element)
				}
			}
		}
		corpora[name] = c
		if c.values != nil {
			valuesCorpora[name] = c.valuesJSON()
		}
		t.Logf("%s: %d elements", name, c.Elements)
	}
	dir := os.Getenv("RESULTS_DIR")
	if dir == "" {
		dir = filepath.Join("..", "results")
	}
	if err := os.MkdirAll(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	b, _ := json.MarshalIndent(out, "", " ")
	if err := os.WriteFile(filepath.Join(dir, "census-opensysml-go-props.json"), b, 0o644); err != nil {
		t.Fatal(err)
	}
	vb, _ := json.Marshal(map[string]any{"suite": "opensysml-go-props", "corpora": valuesCorpora})
	if err := os.WriteFile(filepath.Join(dir, "census-values-opensysml-go-props.json"), vb, 0o644); err != nil {
		t.Fatal(err)
	}
}
