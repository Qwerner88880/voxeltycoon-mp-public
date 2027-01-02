"""Свод замера stand.py --profile: python simgame/stacks.py <profile1.txt> [--under Метод] [--top 40]
self — время самого метода, all — вместе с вызванными. Ожидание остальных и сон в счёт не идут."""
import argparse
import collections
import re
import sys


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("file")
    parser.add_argument("--under", help="только стеки, где есть этот метод; считать от него вглубь")
    parser.add_argument("--callers", help="кто зовёт этот метод")
    parser.add_argument("--top", type=int, default=40)
    args = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    alone, inside, total = collections.Counter(), collections.Counter(), 0
    for line in open(args.file, encoding="utf-8", errors="replace"):
        stack, count = line.rstrip("\n").rsplit(" ", 1)
        frames = [re.sub(r" \(.*", "", f) for f in stack.split(";")]
        if any("Meeting:Wait" in f or "Thread:Sleep" in f for f in frames):
            continue
        if args.under:
            at = next((i for i, f in enumerate(frames) if args.under in f), None)
            if at is None:
                continue
            frames = frames[at:]
        if args.callers:
            at = next((i for i, f in enumerate(frames) if args.callers in f), None)
            if at is None:
                continue
            frames = frames[max(0, at - 6):at]
        total += int(count)
        alone[frames[-1]] += int(count)
        for name in set(frames):
            inside[name] += int(count)
    print("снимков", total)
    for title, what in (("self", alone), ("all", inside)):
        print("==", title)
        for name, count in what.most_common(args.top):
            print("%5.1f%% %s" % (100 * count / total, name[:150]))


if __name__ == "__main__":
    main()
