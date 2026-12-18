#!/usr/bin/env python3
"""Post-hoc verification of partial-class splits.

For each split: fetch the ORIGINAL file from git (parent commit), extract
its normalized content lines; extract the same from ALL new files in the
output folder; compare as multisets. Normalization drops blank lines,
type-declaration lines (partial keyword differs), column-0 structural
braces of type wrappers, and using/namespace lines. Anything left over on
either side is printed — expected leftovers on the new side are only the
per-file `// description` header comments.
"""
import re, subprocess, sys
from collections import Counter
from pathlib import Path

ROOT = Path(r"E:\steam\steamapps\common\VoxelTycoon\mp_poc_work")
TYPE_DECL = re.compile(r"^(public|internal|static|sealed|abstract|partial|\s)*(class|struct|enum|interface)\s+\w")

SPLITS = [
    # (label, git_commit_with_original, original_path_in_repo, out_dir, split_commit)
    ("ModEntry", "2a6c95c^", "src/VoxelTycoonMP/ModEntry.cs", "src/VoxelTycoonMP/ModEntry", "2a6c95c"),
    ("NetSession", "f724bba^", "src/VoxelTycoonMP.Net/NetSession.cs", "src/VoxelTycoonMP.Net/NetSession", "f724bba"),
    ("MapOverlayController", "f724bba^", "src/VoxelTycoonMP.Ui/MapOverlayController.cs", "src/VoxelTycoonMP.Ui/MapOverlayController", "f724bba"),
    ("BuildPreviewSync", "f724bba^", "src/VoxelTycoonMP.Ui/BuildPreviewSync.cs", "src/VoxelTycoonMP.Ui/BuildPreviewSync", "f724bba"),
    ("ProductionSync", "f724bba^", "src/VoxelTycoonMP/ProductionSync.cs", "src/VoxelTycoonMP/ProductionSync", "f724bba"),
    ("SaveSync", "f724bba^", "src/VoxelTycoonMP.Net/SaveSync.cs", "src/VoxelTycoonMP.Net/SaveSync", "f724bba"),
    ("VehicleSync", "f724bba^", "src/VoxelTycoonMP/VehicleSync.cs", "src/VoxelTycoonMP/VehicleSync", "f724bba"),
]

def norm_lines(text):
    out = []
    for l in text.split("\n"):
        s = l.strip()
        if s == "" or s == "{" or s == "}":
            continue
        if l.startswith("using ") or l.startswith("namespace "):
            continue
        if TYPE_DECL.match(s):
            continue
        out.append(l.rstrip())
    return out

def git_show(commit, path):
    r = subprocess.run(["git", "show", f"{commit}:{path}"], cwd=ROOT, capture_output=True, text=True, encoding="utf-8")
    if r.returncode != 0:
        sys.exit(f"git show failed for {path}@{commit}: {r.stderr[:200]}")
    return r.stdout

mode = sys.argv[1] if len(sys.argv) > 1 else "worktree"
fail = False
for label, commit, orig, outdir, split_commit in SPLITS:
    orig_lines = Counter(norm_lines(git_show(commit, orig)))
    new_counter = Counter()
    nfiles = 0
    for f in sorted((ROOT / outdir).glob("*.cs")):
        nfiles += 1
        text = None
        if mode == "split":
            try:
                text = git_show(split_commit, f.relative_to(ROOT).as_posix())
            except SystemExit:
                # файл добавлен ПОСЛЕ коммита разреза (напр. ModEntry.Handlers.cs):
                # сверяем его с рабочим деревом — это осознанное дополнение, не потеря
                text = f.read_text(encoding="utf-8-sig")
        else:
            text = f.read_text(encoding="utf-8-sig")
        new_counter.update(norm_lines(text))
    only_orig = orig_lines - new_counter
    only_new = new_counter - orig_lines
    # my added header desc comments are expected on the new side
    desc_like = Counter()
    for line, cnt in only_new.items():
        if line.startswith("// "):
            desc_like[line] = cnt
    unexpected_new = only_new - desc_like
    status = "OK" if not only_orig and not unexpected_new else "DIFF"
    print(f"[{mode:8s}] {label:22s} {status}  files={nfiles} orig_lines={sum(orig_lines.values())} new_lines={sum(new_counter.values())}")
    if only_orig:
        fail = True
        print(f"  !! LOST from original ({sum(only_orig.values())} lines):")
        for line, cnt in sorted(only_orig.items()):
            print(f"     x{cnt} {line[:110]}")
    if unexpected_new:
        fail = True
        print(f"  !! UNEXPECTED in new files ({sum(unexpected_new.values())} lines):")
        for line, cnt in sorted(unexpected_new.items()):
            print(f"     x{cnt} {line[:110]}")
    if only_orig or unexpected_new:
        pass
    elif desc_like:
        print(f"     (expected: {sum(desc_like.values())} added header-desc comment lines)")
sys.exit(1 if fail else 0)
