using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace SimTest;

/// <summary>Настоящие TouchedCells (только высоты, без отпечатков) и ZoneAnswer.</summary>
internal static class WorldCases
{
    public static IEnumerable<SimCase> All()
    {
        yield return new SimCase("terrain.unreadable", Unreadable);
        yield return new SimCase("terrain.neighbours", Neighbours);
        yield return new SimCase("terrain.late-guest", LateGuest);
        yield return new SimCase("zones.overlap", Overlap);
    }

    private static readonly HashSet<int> OnlyZone = [0];

    private static string Heights(TouchedCells cells) => string.Join("; ", cells.ItemsIn(OnlyZone).OrderBy(item => item, StringComparer.Ordinal));

    // Высоту один раз прочитать не удалось: клетка ждёт следующей сверки, а не остаётся старой навсегда
    private static void Unreadable(CaseContext context)
    {
        var cells = new TouchedCells();
        cells.Touch(1, 2, (_, _) => 10);
        cells.Refresh((_, _) => int.MinValue);
        context.Same("1,2=10", Heights(cells), "not readable");
        cells.Refresh((_, _) => 12);
        context.Same("1,2=12", Heights(cells), "readable again");

        cells = new TouchedCells();
        cells.Touch(1, 2, (_, _) => 10);
        cells.Refresh((_, _) => 12);
        context.Same("1,2=12", Heights(cells), "without the trouble");
    }

    private static void Neighbours(CaseContext context)
    {
        var map = new Dictionary<(int, int), int> { [(1, 1)] = 5, [(2, 1)] = 6 };
        var reads = new List<string>();
        bool broken = true;
        int Read(int x, int z)
        {
            reads.Add($"{x},{z}");
            return broken && x == 2 ? int.MinValue : map[(x, z)];
        }
        var cells = new TouchedCells();
        cells.Touch(1, 1, (x, z) => map[(x, z)]);
        cells.Touch(2, 1, (x, z) => map[(x, z)]);
        map[(1, 1)] = 8;
        map[(2, 1)] = 9;
        for (int i = 0; i < 3; i++)
        {
            cells.Refresh(Read);
        }
        context.Same("1,1=8; 2,1=6", Heights(cells), "one cell is stuck");
        context.Same(1, reads.Count(cell => cell == "1,1"), "the good neighbour is read once");
        broken = false;
        cells.Refresh(Read);
        reads.Clear();
        cells.Refresh(Read);
        context.Same("1,1=8; 2,1=9", Heights(cells), "both are right");
        context.Same(0, reads.Count, "nothing is read without changes");
    }

    // Вошедший позже получил высоты вместе с миром, но правок не видел: расхождением это не считается
    private static void LateGuest(CaseContext context)
    {
        var map = new Dictionary<(int, int), int> { [(1, 1)] = 8, [(2, 1)] = 9 };
        int Read(int x, int z) => map[(x, z)];
        var guest = new TouchedCells();
        List<string> missing = [], extra = [];
        guest.Compare(["1,1=8", "2,1=9"], guest.ItemsIn(OnlyZone), missing, extra, Read);
        context.Same(0, missing.Count + extra.Count, "the same heights are not a difference");
        context.Same("1,1=8; 2,1=9", Heights(guest), "and are remembered");
        map[(2, 1)] = 7;
        guest.Compare(["1,1=8", "2,1=9"], guest.ItemsIn(OnlyZone), missing, extra, Read);
        context.SameList(["2,1=9"], missing, "a wrong height is found");
    }

    // Два ответа хоста о тех же участках приходят вперемешку: собраться может только один целый
    private static void Overlap(CaseContext context)
    {
        int[] zones = [3, 4];
        NetMessage[] Answer(long seq, string name) => Enumerable.Range(0, 3).Select(chunk => new NetMessage
        {
            WorldSeq = seq, ZoneKeys = zones, ChunkIndex = chunk, ChunkCount = 3, BuildingRefs = [name + chunk]
        }).ToArray();
        int whole = 0;
        for (int round = 0; round < 200; round++)
        {
            Queue<NetMessage> first = new(Answer(10, "a")), second = new(Answer(11, "b"));
            var guest = new ZoneAnswer();
            var order = "";
            while (first.Count + second.Count > 0)
            {
                bool fromFirst = second.Count == 0 || first.Count > 0 && context.Random.Next(2) == 0;
                var part = (fromFirst ? first : second).Dequeue();
                order += part.BuildingRefs[0];
                var list = guest.Add(part);
                if (list == null)
                {
                    continue;
                }
                whole++;
                string text = string.Join("", list.OrderBy(key => key, StringComparer.Ordinal));
                context.Check(text is "a0a1a2" or "b0b1b2", $"round {round}", $"{order} gave {text}");
            }
        }
        context.Check(whole >= 200, "answers", $"{whole} whole answers of 200 pairs: at least one of each pair must arrive");
        context.Trace.Write("whole", ("count", whole));
    }
}
