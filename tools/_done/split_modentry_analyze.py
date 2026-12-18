#!/usr/bin/env python3
# Analysis pass for the ModEntry split: prints every top-level member block
# of VoxelTycoonMP/ModEntry.cs as "idx start end | first line | name guess".
# Member block = lines from first non-blank line after a blank/class-open
# up to (excluding) the line before the next such block. Comments, attributes
# and multi-line initializers stay with their member.
import re, sys

SRC = r"E:\steam\steamapps\common\VoxelTycoon\mp_poc_work\src\VoxelTycoonMP\ModEntry.cs"

with open(SRC, "r", encoding="utf-8-sig") as f:
    lines = f.read().split("\n")

# locate class open brace line (first line == "{")
class_open = next(i for i, l in enumerate(lines) if l == "{")
# class close = last line == "}" (file-scoped namespace: no extra brace)
class_close = max(i for i, l in enumerate(lines) if l.strip() == "}")

body = lines[class_open + 1 : class_close]

blocks = []  # (start_offset_in_body, first_decl_line_text)
in_block = False
for i, l in enumerate(body):
    stripped = l.strip()
    is_member_line = l.startswith("\t") and not l.startswith("\t\t") and stripped != "" and not stripped.startswith("//")
    if not in_block:
        if is_member_line or (stripped.startswith("//") and l.startswith("\t") and not l.startswith("\t\t")):
            blocks.append([i, l])
            in_block = True
    else:
        if l == "":
            in_block = False

# attach trailing comment-only lines after a blank to the next block:
# (already handled: comment lines start a new block)

for idx, (off, first) in enumerate(blocks):
    end = (blocks[idx + 1][0] if idx + 1 < len(blocks) else len(body)) - 1
    # name guess: skip attributes/comments, take first decl-ish line
    name = first.strip()
    for j in range(off, end + 1):
        s = body[j].strip()
        if s.startswith("[") or s.startswith("//"):
            continue
        name = s
        break
    print(f"{idx:3d} {class_open+2+off:5d}-{class_open+2+end:5d} | {name[:100]}")

covered = sum((blocks[i+1][0] if i+1 < len(blocks) else len(body)) - blocks[i][0] for i in range(len(blocks)))
print(f"\nblocks={len(blocks)} body_lines={len(body)} covered={covered}", file=sys.stderr)
