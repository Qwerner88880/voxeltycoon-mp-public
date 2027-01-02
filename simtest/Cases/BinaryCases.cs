using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace SimTest;

/// <summary>Двоичные пакеты мода — позиции машин и груз на конвейерах — настоящими упаковщиками через сеть стенда:
/// с задержкой, остановкой чтения, потерей, сменой мира и порчей. Что гость делает с распакованным, решает
/// маленькая модель; движение машин и конвейеры игры здесь не проверяются.</summary>
internal static class BinaryCases
{
    private const string World = "0a1b2c3d4e5f60718293a4b5c6d7e8f9";

    private const string OtherWorld = "ffffffffffffffffffffffffffffffff";

    public static IEnumerable<SimCase> All()
    {
        yield return new SimCase("binary.positions", Positions);
        yield return new SimCase("binary.cargo", Cargo);
        yield return new SimCase("binary.damaged", Damaged);
    }

    private static PositionEntry Vehicle(SimRandom random, int id)
    {
        var entry = new PositionEntry
        {
            VehicleId = id, FrontPos = (random.Next(60_000) - 30_000) / 64f, Velocity = (random.Next(1200) - 600) / 16f,
            Flipped = random.Next(2) == 1, Stopped = random.Next(2) == 1, HasStateStamp = random.Next(2) == 1,
            FrontAssetId = random.Next(int.MaxValue), FrontX = random.Next(4000) - 2000, FrontY = random.Next(64), FrontZ = random.Next(4000) - 2000,
            FrontRotation = (byte)random.Next(4), FrontConnectionIndex = (byte)random.Next(6), FrontShape = random.Next(1000), HasRear = random.Next(3) > 0
        };
        if (entry.HasRear)
        {
            (entry.RearPos, entry.RearAssetId) = (random.Next(30_000) / 64f, random.Next(int.MaxValue));
            (entry.RearX, entry.RearY, entry.RearZ) = (random.Next(4000) - 2000, random.Next(64), random.Next(4000) - 2000);
            (entry.RearRotation, entry.RearConnectionIndex, entry.RearShape) = ((byte)random.Next(4), (byte)random.Next(6), random.Next(1000));
        }
        return entry;
    }

    // Хост шлёт снимок каждые 100 мс. Один снимок потерян, один гость на время перестал читать, в середине хост сменил
    // мир: последний снимок обязан дойти до обоих точно, снимок чужого мира — не дойти ни до кого
    private static void Positions(CaseContext context)
    {
        var faults = new FaultPlan();
        var network = new SimNetwork(context.Loop, context.Clock, context.Trace, faults);
        var seen = new Dictionary<string, (long Seq, PositionEntry[] Entries)>();
        int foreign = 0;
        network.Deliver = frame =>
        {
            if (!PositionBinary.TryUnpack(frame.Bytes, World, out long seq, out float capture, out byte speed, out var entries))
            {
                context.Check(PositionBinary.TryPeekWorldHash(frame.Bytes, out ulong hash) && hash == PositionBinary.Fnv1a(OtherWorld), "refused", $"packet {frame.OpSeq}");
                foreign++;
                return;
            }
            context.Check(seq == frame.OpSeq && capture == frame.OpSeq / 10f && speed == 2, "header", $"{seq} {capture} {speed}");
            seen[frame.Guest] = (seq, entries);
        };
        var connections = new[] { ("A", network.Connect("A", 5)), ("B", network.Connect("B", 80)) };
        faults.Drop("positions", "A", 7, 1, optional: false);
        PositionEntry[] last = null;
        for (long tick = 1; tick <= 40; tick++)
        {
            last = Enumerable.Range(1, 30).Select(id => Vehicle(context.Random, id)).ToArray();
            bool old = tick is > 20 and <= 22;
            byte[] bytes = PositionBinary.Pack(old ? OtherWorld : World, tick, tick / 10f, 2, last, out int packed);
            context.Check(packed == last.Length, "packed", $"{packed} of {last.Length}");
            foreach (var (guest, connection) in connections)
            {
                network.Send(new SimFrame("positions", false, guest, connection, "s", tick) { Bytes = bytes });
            }
            Array.Clear(bytes); // отправитель вправе переиспользовать свой массив: в сети лежит копия
            network.Stall("B", tick is >= 10 and < 15);
            context.Loop.RunUntil(tick * 100);
            if (tick == 7)
            {
                context.Same(6L, seen["A"].Seq, "the lost one is skipped");
            }
        }
        context.Loop.RunUntil(10_000);
        faults.CheckAllFired();
        context.Same(4, foreign, "another world");
        foreach (var (guest, _) in connections)
        {
            context.Same(40L, seen[guest].Seq, guest);
            context.Check(seen[guest].Entries.SequenceEqual(last), guest, "the last positions are exact");
        }
    }

    // Предметы появляются и исчезают на конвейерах; копия гостя собирается только из пакетов
    private static void Cargo(CaseContext context)
    {
        var network = new SimNetwork(context.Loop, context.Clock, context.Trace, new FaultPlan());
        var host = new SortedDictionary<int, string>();
        var guest = new SortedDictionary<int, string>();
        long revision = 0;
        network.Deliver = frame =>
        {
            context.Check(CargoBatchBinary.TryUnpack(frame.Bytes, out var spawns, out var despawns), "unpack", $"batch {frame.OpSeq}");
            foreach (var spawn in spawns)
            {
                context.Check(spawn.Rev > revision, "order", $"{spawn.Rev} after {revision}");
                revision = spawn.Rev;
                guest.Add(spawn.SeqId, Describe(spawn));
            }
            foreach (var despawn in despawns)
            {
                context.Check(guest.Remove(despawn.SeqId) && despawn.Rev > 0, "despawn", $"{despawn.SeqId} {despawn.SegmentKey}");
            }
        };
        int connection = network.Connect("A", 30);
        int items = 0;
        for (long tick = 1; tick <= 200; tick++)
        {
            var spawns = Enumerable.Range(0, context.Random.Next(6)).Select(_ => new CargoBatchBinary.SpawnEntry
            {
                SeqId = ++items, ItemId = context.Random.Next(int.MaxValue), Position = context.Random.Next(1000) / 64f, Rev = items,
                SegmentKey = context.Random.Next(2) == 0 ? $"{items}:7,-3" : "сегмент-" + items,
                Connection = new TrackRefDto
                {
                    AssetId = context.Random.Next(int.MaxValue), X = -context.Random.Next(70_000), Y = context.Random.Next(64), Z = context.Random.Next(70_000),
                    Rotation = context.Random.Next(4), ConnectionIndex = context.Random.Next(256)
                }
            }).ToArray();
            var gone = host.Keys.Where(_ => context.Random.Next(8) == 0).ToArray();
            var despawns = gone.Select(id => new CargoBatchBinary.DespawnEntry { SeqId = id, SegmentKey = "k" + id, Rev = tick }).ToArray();
            context.Check(CargoBatchBinary.CanPack(spawns, despawns), "can pack", $"batch {tick}");
            network.Send(new SimFrame("cargo", false, "A", connection, "s", tick) { Bytes = CargoBatchBinary.Pack(spawns, despawns) });
            foreach (var spawn in spawns)
            {
                host.Add(spawn.SeqId, Describe(spawn));
            }
            foreach (int id in gone)
            {
                host.Remove(id);
            }
            network.Stall("A", tick % 50 is > 20 and < 30);
            context.Loop.RunUntil(tick * 20);
        }
        network.Stall("A", false);
        context.Loop.RunUntil(10_000);
        context.Check(items > 300 && host.Count > 0, "size", $"{items} items, {host.Count} left");
        context.SameList(host.Values, guest.Values, "cargo");
        // то, что в байт не помещается, пакетом не уходит: такой груз мод шлёт обычным сообщением
        context.Check(!CargoBatchBinary.CanPack([new() { SegmentKey = "k", Connection = new TrackRefDto { ConnectionIndex = 256 } }], null), "connection", "256 does not fit");
        context.Check(!CargoBatchBinary.CanPack([new() { SegmentKey = new string('ж', 128), Connection = new TrackRefDto() }], null), "key", "256 bytes do not fit");
    }

    private static string Describe(CargoBatchBinary.SpawnEntry spawn)
    {
        var at = spawn.Connection;
        return $"{spawn.SeqId}/{spawn.ItemId}/{(int)(spawn.Position * 64)}/{at.AssetId}@{at.X},{at.Y},{at.Z}/{at.Rotation}.{at.ConnectionIndex}/{spawn.SegmentKey}";
    }

    // Пакет, обрезанный на любом байте, обязан быть отвергнут целиком и без исключения
    private static void Damaged(CaseContext context)
    {
        byte[] positions = PositionBinary.Pack(World, 1, 1f, 1, [Vehicle(context.Random, 1), Vehicle(context.Random, 2)]);
        byte[] cargo = CargoBatchBinary.Pack([new() { SeqId = 1, SegmentKey = "ключ", Connection = new TrackRefDto() }], [new() { SeqId = 1, SegmentKey = "k" }]);
        context.Check(PositionBinary.TryUnpack(positions, World, out _, out _, out _, out _) && CargoBatchBinary.TryUnpack(cargo, out _, out _), "whole", "both are readable");
        for (int length = 0; length < positions.Length; length++)
        {
            MpLog.Errors.Clear();
            context.Check(!PositionBinary.TryUnpack(positions[..length], World, out _, out _, out _, out _), "positions", $"{length} of {positions.Length} bytes");
            context.Check(MpLog.Errors.Count == 1, "log", "one line about it");
        }
        for (int length = 0; length < cargo.Length; length++)
        {
            MpLog.Errors.Clear();
            context.Check(!CargoBatchBinary.TryUnpack(cargo[..length], out _, out _), "cargo", $"{length} of {cargo.Length} bytes");
            context.Check(MpLog.Errors.Count == 1, "log", "one line about it");
        }
        MpLog.Errors.Clear();
        foreach (byte[] packet in new[] { positions, cargo })
        {
            packet[0]++;
        }
        context.Check(!PositionBinary.TryUnpack(positions, World, out _, out _, out _, out _) && !CargoBatchBinary.TryUnpack(cargo, out _, out _), "version", "another format");
    }
}
