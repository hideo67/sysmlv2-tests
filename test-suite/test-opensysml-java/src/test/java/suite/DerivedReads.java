package suite;

import static org.junit.jupiter.api.Assumptions.abort;

import com.google.gson.JsonObject;
import java.util.*;
import org.openmbee.opensysml.*;

/**
 * The derived properties GetSymbol answers when the request names them (SymbolOptions.withProperties,
 * OpenSysML #2913), read for the checks no Symbol field answers. Each read takes the same route through
 * the abstract syntax as the element-properties readers (test-opensysml-py/test_props.py, read_check);
 * only those checks are ported here.
 */
final class DerivedReads {
    private final Model model;
    private final boolean implied;
    private DerivedReads withImplied;
    private final Map<String, ElementProperties.Property> props = new HashMap<>();

    private DerivedReads(Model model, boolean implied) {
        this.model = model;
        this.implied = implied;
    }

    private static final Map<String, DerivedReads> READS = new HashMap<>();

    static DerivedReads of(Model m) {
        return READS.computeIfAbsent(m.hash(), k -> new DerivedReads(m, false));
    }

    /** The checks read here. */
    static final Set<String> CHECKS = Set.of("entryKind", "doKind", "exitKind", "isParallel", "source", "target",
        "triggerPayload", "guardKind", "effectKind", "payloadTypes", "sourceOutput", "targetInput", "sourceFeature",
        "targetFeature", "relatedFeature", "result", "subject", "inputCount", "loopVariable", "payloadArgument",
        "senderArgument", "receiverArgument", "assignedFeature", "exprKind", "instantiatedType", "argumentCount",
        "argumentReferences", "hasResult", "resultType", "exprFunction", "valueKind", "valueOperator",
        "valueReferences", "endReferences");

    /** A Symbol as the element reference a derived read gives. */
    static ElementRef ref(Symbol s) {
        return new ElementRef(s.id(), s.name().isEmpty() ? "" : s.id(), s.writtenFacts().metaclass());
    }

    /** The same model read with its implied relationships included (KerML 8.3.2.1). */
    DerivedReads impliedView() {
        if (implied) return this;
        if (withImplied == null) withImplied = new DerivedReads(model, true);
        return withImplied;
    }

    List<ElementProperties.Property> read(ElementRef e, String... names) {
        List<String> missing = new ArrayList<>();
        for (String n : names) if (!props.containsKey(e.id() + "\u0000" + n) && !missing.contains(n)) missing.add(n);
        if (!missing.isEmpty()) {
            Symbol s = model.findSymbol(e.id(), SymbolOptions.defaults().lookup(Lookup.ELEMENT_ID)
                    .withProperties(missing).withImplied(implied))
                .orElseThrow(() -> new MatricesTest.Answer("<GetSymbol answers no symbol for " + e.metaclass() + " " + e.id() + ">"));
            for (ElementProperties.Property p : s.properties()) props.put(e.id() + "\u0000" + p.name(), p);
        }
        List<ElementProperties.Property> out = new ArrayList<>();
        for (String n : names) {
            ElementProperties.Property p = props.get(e.id() + "\u0000" + n);
            if (p == null) throw new IllegalStateException("no entry for " + n + " of " + e.id());
            if (p.unsupported().isPresent() && !p.definingClass().isEmpty()) {
                abort("UNSUPPORTED: " + n + " of " + e.metaclass() + ": " + p.unsupported().get());
            }
            out.add(p);
        }
        return out;
    }

    List<ElementRef> elements(ElementRef e, String name) {
        return read(e, name).get(0).elements();
    }

    ElementRef element(ElementRef e, String name) {
        if (e == null) return null;
        List<ElementRef> els = elements(e, name);
        return els.isEmpty() ? null : els.get(0);
    }

    Object scalar(ElementRef e, String name) {
        return read(e, name).get(0).value().map(v -> switch (v) {
            case ElementProperties.PropertyValue.Text t -> (Object) t.value();
            case ElementProperties.PropertyValue.Bool b -> b.value();
            case ElementProperties.PropertyValue.Integer i -> i.value();
            case ElementProperties.PropertyValue.Real r -> r.value();
            case ElementProperties.PropertyValue.Number n -> Double.parseDouble(n.digits());
            case ElementProperties.PropertyValue.Element x -> x.element().qualifiedName();
        }).orElse(null);
    }

    static String qn(ElementRef e) {
        return e == null || e.qualifiedName().isEmpty() ? null : e.qualifiedName();
    }

    String name(ElementRef e) {
        return (String) scalar(e, "name");
    }

    String qnOf(ElementRef e, String prop) {
        return qn(element(e, prop));
    }

    /** A referenced feature as its chainingFeatures' qualified names (one if not a chain). */
    List<String> chainForm(ElementRef f) {
        List<ElementRef> chain = elements(f, "chainingFeature");
        List<String> out = new ArrayList<>();
        for (ElementRef p : chain.isEmpty() ? List.of(f) : chain) out.add(qn(p));
        return out;
    }

    /** The value expression of the feature's owned FeatureValue. */
    ElementRef valueExpr(ElementRef e) {
        ElementRef fv = elements(e, "ownedMembership").stream().filter(m -> m.metaclass().equals("FeatureValue"))
            .findFirst().orElse(null);
        return fv == null ? null : element(fv, "value");
    }

    /** Referenced features of an expression, left to right, each in chain form. */
    List<List<String>> references(ElementRef x) {
        List<List<String>> out = new ArrayList<>();
        if (x.metaclass().equals("FeatureReferenceExpression")) {
            ElementRef f = element(x, "referent");
            if (f != null) out.add(chainForm(f));
            return out;
        }
        if (x.metaclass().equals("FeatureChainExpression")) {
            List<ElementRef> args = elements(x, "argument");
            List<String> chain = new ArrayList<>();
            if (!args.isEmpty()) {
                List<List<String>> refs = references(args.get(0));
                if (!refs.isEmpty()) chain.addAll(refs.get(refs.size() - 1));
            }
            ElementRef t = element(x, "targetFeature");
            if (t != null) chain.addAll(chainForm(t));
            out.add(chain);
            return out;
        }
        for (ElementRef a : elements(x, "argument")) out.addAll(references(a));
        return out;
    }

    Object literal(ElementRef x) {
        return x.metaclass().equals("LiteralInfinity") ? "*" : scalar(x, "value");
    }

    /** The value of the case's check for element e (its owner along the path in owner). */
    Object check(ElementRef e, ElementRef owner, JsonObject c) {
        String check = c.get("check").getAsString();
        switch (check) {
            case "isParallel":
                return scalar(e, check);
            case "entryKind", "doKind", "exitKind", "guardKind", "effectKind": {
                String prop = Map.of("entryKind", "entryAction", "doKind", "doAction", "exitKind", "exitAction",
                    "guardKind", "guardExpression", "effectKind", "effectAction").get(check);
                ElementRef a = element(e, prop);
                return a == null ? null : a.metaclass();
            }
            case "source", "target":
                return qnOf(e, check);
            case "triggerPayload": {
                ElementRef acc = element(e, "triggerAction");
                ElementRef p = acc == null ? null : element(acc, "payloadParameter");
                return p == null ? null : qnOf(p, "type");
            }
            case "payloadTypes": {
                List<String> out = new ArrayList<>();
                for (ElementRef t : elements(e, "payloadType")) out.add(qn(t));
                out.sort(Comparator.nullsFirst(Comparator.naturalOrder()));
                return out;
            }
            case "sourceOutput", "targetInput": {
                ElementRef f = element(e, check.equals("sourceOutput") ? "sourceOutputFeature" : "targetInputFeature");
                String target = null;
                if (f != null) {
                    for (ElementRef r : elements(f, "ownedRedefinition")) {
                        String t = qnOf(r, "redefinedFeature");
                        if (t != null) target = t;
                    }
                }
                return target;
            }
            case "result", "subject": {
                ElementRef p = element(e, check.equals("result") ? "result" : "subjectParameter");
                return p == null ? null : name(p);
            }
            case "inputCount":
                return elements(e, "input").size();
            case "loopVariable": {
                // SysML derives ForLoopActionUsage::loopVariable as the first ownedFeature, if a ReferenceUsage
                if (!e.metaclass().equals("ForLoopActionUsage")) return null;
                ElementRef f = element(e, "ownedFeature");
                return f != null && f.metaclass().equals("ReferenceUsage") ? qn(f) : null;
            }
            case "payloadArgument", "senderArgument", "receiverArgument": {
                ElementRef x = element(e, check);
                return x == null ? null : references(x);
            }
            case "assignedFeature": {
                ElementRef f = element(e, "referent");
                return f == null ? null : chainForm(f);
            }
            case "exprKind", "instantiatedType", "argumentCount", "argumentReferences", "hasResult", "resultType",
                 "exprFunction": {
                ElementRef x = e.metaclass().equals("SendActionUsage") ? element(e, "payloadArgument") : valueExpr(e);
                if (x == null) return null;
                switch (check) {
                    case "exprKind": return x.metaclass();
                    case "instantiatedType": return qnOf(x, "instantiatedType");
                    case "exprFunction": return qnOf(x, "function");
                    case "argumentCount": return elements(x, "argument").size();
                    case "argumentReferences": {
                        List<List<String>> out = new ArrayList<>();
                        for (ElementRef a : elements(x, "argument")) out.addAll(references(a));
                        return out;
                    }
                    default:
                        ElementRef r = element(x, "result");
                        if (check.equals("hasResult")) return r != null;
                        return r == null ? null : qnOf(r, "type");
                }
            }
            case "valueKind", "valueOperator", "valueReferences": {
                ElementRef x = valueExpr(e);
                if (x == null) return null;
                if (check.equals("valueKind")) return x.metaclass();
                if (check.equals("valueOperator")) return scalar(x, "operator");
                return references(x);
            }
            case "endCount", "endNames": {
                List<ElementRef> ends = elements(e, e.metaclass().endsWith("Definition") ? "endFeature" : "connectorEnd");
                if (check.equals("endCount")) return ends.size();
                List<String> out = new ArrayList<>();
                for (ElementRef x : ends) out.add(name(x));
                return out;
            }
            case "endReferences": {
                // an unwritten end's ReferenceSubsetting is an implied relationship (#2068): only the end's
                // own reference is read with implied relationships included
                DerivedReads ia = impliedView();
                List<Object> out = new ArrayList<>();
                for (ElementRef end : elements(e, "connectorEnd")) {
                    ElementRef rs = ia.element(end, "ownedReferenceSubsetting");
                    ElementRef f = rs == null ? null : ia.element(rs, "referencedFeature");
                    out.add(f == null ? null : chainForm(f));
                }
                return out;
            }
            case "sourceFeature": {
                ElementRef f = element(e, "sourceFeature");
                return f == null ? null : chainForm(f);
            }
            case "targetFeature", "relatedFeature": {
                List<List<String>> out = new ArrayList<>();
                for (ElementRef f : elements(e, check)) out.add(chainForm(f));
                return out;
            }
            default:
                throw new IllegalStateException("not a derived check: " + check);
        }
    }
}
