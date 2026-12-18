#!/usr/bin/env python3
"""Converts ModEntry.Dispatch's Handle() switch into per-case handler methods
+ a lazily-built instance dictionary (ModEntry.Handlers.cs).

Structure is parsed by BRACE DEPTH over comment/string-masked code —
indentation is unreliable (decompiler emits some inner braces at switch
depth). Case labels are 'case MsgType.X:' tokens at depth 1 of the switch.
Section bodies keep their text verbatim, de-indented one tab; 'break' that
binds to the outer switch becomes 'return'; empty (break-only) sections
are not registered (no-op semantics preserved).
"""
import io, re

SRC = "src/VoxelTycoonMP/ModEntry/ModEntry.Dispatch.cs"
OUT = "src/VoxelTycoonMP/ModEntry/ModEntry.Handlers.cs"

src = io.open(SRC, encoding="utf-8").read()
lines = src.split("\n")

def mask(code):
    """Return (masked, idx): masked has strings/chars/comments blanked; idx[i] = original index of masked[i]."""
    out, idx = [], []
    n, p, state = len(code), 0, "n"
    while p < n:
        ch = code[p]
        nxt = code[p + 1] if p + 1 < n else ""
        if state == "n":
            if ch == '"':
                state = "s"; out.append(" "); idx.append(p); p += 1; continue
            if ch == "'":
                state = "c"; out.append(" "); idx.append(p); p += 1; continue
            if ch == "/" and nxt == "/":
                state = "l"; out += [" ", " "]; idx += [p, p + 1]; p += 2; continue
            if ch == "/" and nxt == "*":
                state = "b"; out += [" ", " "]; idx += [p, p + 1]; p += 2; continue
            out.append(ch); idx.append(p); p += 1
        elif state in ("s", "c"):
            q = ch
            if ch == "\\":
                out += [" ", " "]; idx += [p, p + 1]; p += 2; continue
            if (state == "s" and ch == '"') or (state == "c" and ch == "'"):
                state = "n"
            out.append(" "); idx.append(p); p += 1
        elif state == "l":
            if ch == "\n":
                state = "n"; out.append("\n"); idx.append(p); p += 1; continue
            out.append(" "); idx.append(p); p += 1
        else:  # block comment
            if ch == "*" and nxt == "/":
                state = "n"; out += [" ", " "]; idx += [p, p + 1]; p += 2; continue
            out.append(" "); idx.append(p); p += 1
    return "".join(out), idx

# ---- locate the switch and its body span by depth ----
sw_line = next(i for i, l in enumerate(lines) if l == "\t\tswitch (msg.Type)")
sw_text = "\n".join(lines[sw_line:])
masked, midx = mask(sw_text)
open_rel = masked.index("{")
depth = 0
end_rel = None
for j in range(open_rel, len(masked)):
    if masked[j] == "{":
        depth += 1
    elif masked[j] == "}":
        depth -= 1
        if depth == 0:
            end_rel = j
            break
assert end_rel is not None
body_rel_start = open_rel + 1
body_rel_end = end_rel  # exclusive

# ---- section boundaries: 'case MsgType.X:' tokens at switch-body depth ----
tok = re.compile(r"[A-Za-z_]\w*|\S")
depth = 1  # we scan INSIDE the switch's opening brace
km = []  # (label, kw_rel, colon_rel)
for m in tok.finditer(masked[body_rel_start:body_rel_end]):
    rel = body_rel_start + m.start()
    v = m.group(0)
    if v == "{":
        depth += 1
    elif v == "}":
        depth -= 1
    elif depth == 1 and v == "case":
        name = re.match(r"case MsgType\.(\w+)\s*:", masked[rel:rel + 60])
        if name:
            colon_rel = rel + masked[rel:rel + 60].index(":") + 1
            km.append((name.group(1), rel, colon_rel))
    elif depth == 1 and v == "default":
        raise SystemExit("default section present — convert manually")
sections = []
for k, (label, kw_rel, colon_rel) in enumerate(km):
    b0 = colon_rel
    b1 = km[k + 1][1] if k + 1 < len(km) else body_rel_end
    body = sw_text[midx[b0]:midx[b1]].split("\n")
    sections.append((label, body))
print(f"sections: {len(sections)}")

# ---- break conversion (outer-switch-binding break -> return) ----
def convert_breaks(body_lines):
    code = "\n".join(body_lines)
    m2, ix2 = mask(code)
    breakable = []
    repl = []
    parens = 0  # глубина скобок: ';' в заголовке for(;;) не отменяет цикл
    for m in tok.finditer(m2):
        v = m.group(0)
        if v in ("for", "foreach", "while", "switch"):
            breakable.append("pending")
        elif v == "do":
            breakable.append("do")
        elif v == "{":
            if breakable and breakable[-1] in ("pending", "do"):
                breakable[-1] = True
            else:
                breakable.append(False)
        elif v == "}":
            if breakable:
                breakable.pop()
        elif v == "(":
            parens += 1
        elif v == ")":
            parens -= 1
        elif v == ";":
            if not parens and breakable and breakable[-1] == "pending":
                breakable.pop()
        elif v == "break":
            if not any(x is True for x in breakable):
                repl.append(ix2[m.start()])
    if not repl:
        return body_lines, 0
    chars = list(code)
    for pos in repl:
        assert code[pos:pos + 6] == "break;"
        chars[pos:pos + 6] = list("return")  # NOTE: semicolon restored post-hoc by sed
    return "".join(chars).split("\n"), len(repl)

handlers, registry, skipped = [], [], []
for label, body in sections:
    stripped = [l for l in body if l.strip()]
    if stripped and all(l.strip() in ("break;", "return;") for l in stripped):
        skipped.append(label)
        continue
    nb, n = convert_breaks(body)
    de = [l[1:] if l.startswith("\t") else l for l in nb]
    name = "HandleCase_" + label
    handlers.append("\t// MsgType." + label + "\n\tprivate void " + name + "(NetMessage msg, int senderPeerKey)\n\t{\n" + "\n".join(de) + "\n\t}\n")
    registry.append((label, name))
print(f"handlers: {len(handlers)} (converted breaks: see build), skipped-empty: {skipped}")

usings = [l for l in lines[:45] if l.startswith("using")]
ns = next(l for l in lines if l.startswith("namespace"))
out = list(usings) + ["", ns, "",
    "// Сгенерировано tools/convert_dispatch.py из switch метода Handle():",
    "// один кейс = один метод-хендлер; диспетчеризация — словарём в Handle().",
    "public partial class ModEntry", "{"]
out.append("\tprivate Dictionary<MsgType, Action<NetMessage, int>> _msgHandlers;\n")
out.append("\tprivate void EnsureMsgHandlers()\n\t{\n\t\tif (_msgHandlers != null)\n\t\t{\n\t\t\treturn;\n\t\t}\n\t\tDictionary<MsgType, Action<NetMessage, int>> dictionary = new Dictionary<MsgType, Action<NetMessage, int>>();")
for mt, name in registry:
    out.append(f"\t\tdictionary[MsgType.{mt}] = {name};")
out.append("\t\t_msgHandlers = dictionary;\n\t}\n")
out.extend(handlers)
out.append("}")
io.open(OUT, "w", encoding="utf-8", newline="\n").write("\n".join(out) + "\n")

# ---- rewrite Handle ----
handle_sig = next(i for i, l in enumerate(lines) if l.startswith("\tprivate void Handle(NetMessage"))
new_handle = list(lines[handle_sig:sw_line])
new_handle += [
    "\t\tEnsureMsgHandlers();",
    "\t\tif (_msgHandlers.TryGetValue(msg.Type, out var handler))",
    "\t\t{",
    "\t\t\thandler(msg, senderPeerKey);",
    "\t\t}",
    "\t}",
]
switch_close_orig = sw_line + sw_text[:midx[end_rel]].count("\n") + 1  # line index of closing '}'
assert lines[switch_close_orig].startswith("\t}"), lines[switch_close_orig]
new_lines = lines[:handle_sig] + new_handle + lines[switch_close_orig + 1:]
io.open(SRC, "w", encoding="utf-8", newline="\n").write("\n".join(new_lines) + "\n")
print("Handle rewritten; Dispatch.cs:", len(new_lines), "lines (was", len(lines), ")")
