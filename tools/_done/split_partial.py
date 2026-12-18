#!/usr/bin/env python3
"""Generic semantics-preserving partial-class splitter.

  python split_partial.py analyze <src.cs> <MainType>
  python split_partial.py apply   <plan.json>

Plan JSON: {"src":..., "out_dir":..., "main_type":..., "files":[
   {"name":"X.cs","desc":"...","patterns":["^private void Foo", ...]}, ...]}

Units = sibling top-level types + member blocks of MainType. Col0 attributes/
comments belong to the unit of the declaration they precede (for the main type
they are repeated before the partial decl in every output file that has one).
A unit is
assigned to the FIRST plan file whose regex list matches its signature
(first declaration line; comments/attributes skipped). Every unit must be
assigned, and unit concatenation in original order must reproduce the
original region byte-exactly (structural lines of the main type — decl,
'{' and '}' — are regenerated, not taken from units); non-empty lines
outside all units abort the run instead of being dropped silently.
The main type is declared `partial` in every output file.
"""
import json, os, re, sys

TYPE_DECL = re.compile(r"^(public|internal|static|sealed|abstract|partial|\s)*(class|struct|enum|interface)\s+\w")

def split_units(lines):
    ns = next(i for i, l in enumerate(lines) if l.startswith("namespace ") and l.rstrip().endswith(";"))
    header_end = ns + 1
    region = lines[header_end:]
    starts, decls, in_block = [], [], False
    pending = None  # col0-атрибуты/комментарии относятся к следующей декларации, а не к хвосту предыдущего юнита
    for i, l in enumerate(region):
        s = l.strip()
        col0 = not l.startswith(("\t", " "))
        if not in_block:
            if col0 and s == "}":
                continue
            if col0 and s != "" and (s.startswith("//") or s.startswith("[")):
                if pending is None:
                    pending = i
                continue
            if col0 and s != "":
                if not TYPE_DECL.match(s):
                    sys.exit(f"unexpected top-level line at region+{i}: {s[:80]}")
                starts.append(pending if pending is not None else i)
                decls.append(i)
                pending = None
                in_block = True
        elif l == "":
            in_block = False
    type_ends = [(starts[k + 1] if k + 1 < len(starts) else len(region)) - 1 for k in range(len(starts))]
    return header_end, region, starts, type_ends, decls

def member_blocks(body):
    starts, in_b = [], False
    for i, l in enumerate(body):
        s = l.strip()
        member_line = l.startswith("\t") and not l.startswith("\t\t") and s != "" and not s.startswith("//")
        if not in_b:
            if member_line or (s.startswith("//") and l.startswith("\t") and not l.startswith("\t\t")):
                starts.append(i)
                in_b = True
        elif l == "":
            in_b = False
    ends = [(starts[k + 1] if k + 1 < len(starts) else len(body)) - 1 for k in range(len(starts))]
    return list(zip(starts, ends))

def first_sig(block_lines, a, b):
    for q in range(a, b + 1):
        sq = block_lines[q].strip()
        if sq.startswith("[") or sq.startswith("//"):
            continue
        return sq
    return ""

def load(path, main_type):
    with open(path, "r", encoding="utf-8-sig") as f:
        lines = f.read().split("\n")
    header_end, region, starts, type_ends, decls = split_units(lines)
    units, main_span = [], None
    for k, st in enumerate(starts):
        end = type_ends[k]
        decl = region[decls[k]].strip()
        tname = re.match(r"^(?:public|internal|static|sealed|abstract|partial|\s)*(?:class|struct|enum|interface)\s+(\w+)", decl).group(1)
        if tname != main_type:
            units.append({"kind": "type", "sig": decl, "src": region, "s": st, "e": end})
            continue
        open_idx = next(i for i in range(decls[k], end + 1) if region[i] == "{")
        close_idx = max(i for i in range(decls[k], end + 1) if region[i].strip() == "}")
        main_span = (st, decls[k], open_idx, close_idx, end)
        body = region[open_idx + 1:close_idx]
        for (a, b) in member_blocks(body):
            units.append({"kind": "member", "sig": first_sig(body, a, b), "src": body, "s": a, "e": b})
    if main_span is None:
        sys.exit(f"main type {main_type} not found in {path}")
    return lines, header_end, region, units, main_span

def unit_lines(u):
    return u["src"][u["s"]:u["e"] + 1]

def verify_reassembly(region, units, span):
    st, decl, op, cl, end = span
    pre = [u for u in units if u["kind"] == "type" and u["s"] < st]
    post = [u for u in units if u["kind"] == "type" and u["s"] > end]
    members = [u for u in units if u["kind"] == "member"]
    consumed = set()
    mid = []
    for u in pre:
        mid.extend(unit_lines(u))
        consumed.update(range(u["s"], u["e"] + 1))
    mid.extend(region[st:op + 1])  # col0-атрибуты/комментарии + декларация + '{' главного типа
    for u in members:
        mid.extend(unit_lines(u))
    mid.extend(region[cl:end + 1])
    for u in post:
        mid.extend(unit_lines(u))
        consumed.update(range(u["s"], u["e"] + 1))
    prefix = [l for i, l in enumerate(region[:st]) if i not in consumed]
    tail = [l for i, l in enumerate(region[end + 1:], start=end + 1) if i not in consumed]
    stray = [l.strip() for l in prefix + tail if l.strip()]
    if stray:
        # раньше такие строки молча терялись при os.remove оригинала
        sys.exit("SELF-CHECK FAILED: non-empty lines outside units: " + "; ".join(s[:60] for s in stray))
    if prefix + mid + tail != region:
        sys.exit("SELF-CHECK FAILED: reassembled region != original region")

def main():
    if len(sys.argv) < 3 or sys.argv[1] not in ("analyze", "apply"):
        sys.exit(__doc__)
    if sys.argv[1] == "analyze" and len(sys.argv) < 4:
        sys.exit(__doc__)
    mode, path = sys.argv[1], sys.argv[2]
    if mode == "analyze":
        lines, he, region, units, span = load(path, sys.argv[3])
        st, decl, op, cl, end = span
        print(f"main decl @region+{decl}: {region[decl]}")
        for idx, u in enumerate(units):
            off = u["s"] if u["kind"] == "type" else op + 1 + u["s"]
            print(f"{idx:3d} {u['kind']:6s} +{off:5d} | {u['sig'][:95]}")
        print(f"\nunits={len(units)} region_lines={len(region)}")
        return
    plan = json.load(open(path, "r", encoding="utf-8"))
    lines, he, region, units, span = load(plan["src"], plan["main_type"])
    st, decl, op, cl, end = span
    verify_reassembly(region, units, span)

    compiled = [(f["name"], f["desc"], [re.compile(p) for p in f.get("patterns", [])]) for f in plan["files"]]
    explicit = {}
    for f in plan["files"]:
        for tok in f.get("indices", []):
            a, b = (tok.split("-") + [None])[:2] if isinstance(tok, str) else (tok, None)
            a, b = int(a), int(b or a)
            for i in range(a, b + 1):
                if i in explicit:
                    sys.exit(f"index {i} assigned twice ({explicit[i]} and {f['name']})")
                if not 0 <= i < len(units):
                    sys.exit(f"index {i} out of range (n={len(units)})")
                explicit[i] = f["name"]
    assign, report = {}, {f["name"]: [] for f in plan["files"]}
    for idx, u in enumerate(units):
        if idx in explicit:
            assign[idx] = explicit[idx]
            report[assign[idx]].append(u["sig"][:60])
            continue
        for name, _d, pats in compiled:
            if pats and any(p.search(u["sig"]) for p in pats):
                assign[idx] = name
                report[name].append(u["sig"][:60])
                break
        else:
            sys.exit(f"UNASSIGNED unit {idx}: {u['sig'][:100]}")

    usings = [l for l in lines[:he] if l.startswith("using")]
    ns = next(l for l in lines[:he] if l.startswith("namespace"))
    orig_decl = region[decl].strip()
    partial_decl = orig_decl if "partial" in orig_decl else re.sub(
        r"\b(class|struct)\b", r"partial \1", orig_decl, count=1)
    # col0-атрибуты/комментарии главного типа: C# мержит атрибуты partial-частей,
    # поэтому повторяем их перед каждой partial-декларацией
    main_attr = region[st:decl]

    os.makedirs(plan["out_dir"], exist_ok=True)
    for name, desc, _p in compiled:
        idxs = [i for i in range(len(units)) if assign[i] == name]
        if not idxs:
            sys.exit(f"empty output file {name} — adjust plan")
        parts = list(usings) + ["", ns, "", f"// {desc}"]
        n = 0
        siblings = [i for i in idxs if units[i]["kind"] == "type"]
        members = [i for i in idxs if units[i]["kind"] == "member"]
        for i in siblings:
            parts.extend(unit_lines(units[i]))
            parts.append("")
        if members:
            parts.extend(main_attr)
            parts.append(partial_decl)
            parts.append("{")
            for i in members:
                parts.extend(unit_lines(units[i]))
            while parts and parts[-1] == "":
                parts.pop()
            parts.append("}")
        n = sum(units[i]["e"] - units[i]["s"] + 1 for i in idxs)
        with open(os.path.join(plan["out_dir"], name), "w", encoding="utf-8", newline="\n") as f:
            f.write("\n".join(parts) + "\n")
        print(f"{name:36s} units={len(idxs):3d} lines={n:5d}")
    os.remove(plan["src"])
    print(f"\nOK: {len(units)} units distributed; original removed")
    for name in report:
        print(f"  {name}: {len(report[name])} units")

if __name__ == "__main__":
    main()
