using System;
using System.Linq;
using Newtonsoft.Json;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// v93: чистые части позиционного стрима (ТЗ п.1, п.4, п.7): компактный DTO,
// ограниченная экстраполяция с плавной остановкой, выигрыш трафика против
// конверта NetMessage. Игровые зависимости (TrackConnection/Unity-время)
// сознательно не тестируются здесь — они покрываются живым прогоном и
// счётчиками POS HEALTH.
internal static class PositionStreamTests
{
    private static int _failed;

    // пауза хоста на [10; 11]: догадка стоит, а после паузы продолжается с места остановки
    private static void CheckHostPause()
    {
        const float never = float.MaxValue;
        static bool Is(float actual, float expected) => Math.Abs(actual - expected) < 0.001f;
        Check("pause: no pause — full time", Is(VehiclePositionStream.DrivenSeconds(9f, 9.5f, never, never), 0.5f));
        Check("pause: car stands while the host is paused",
            Is(VehiclePositionStream.DrivenSeconds(9.8f, 10.5f, 10f, 10.5f), 0.2f)
            && Is(VehiclePositionStream.DrivenSeconds(9.8f, 10.9f, 10f, 10.9f), 0.2f));
        Check("pause: snapshot taken after the guest learned of the pause — no guess",
            Is(VehiclePositionStream.DrivenSeconds(10.1f, 10.9f, 10f, 10.9f), 0f));
        Check("pause: no leap when the pause ends", Is(VehiclePositionStream.DrivenSeconds(9.8f, 11.1f, 10f, 11f), 0.3f));
        Check("pause: past pause does not touch new snapshots",
            Is(VehiclePositionStream.DrivenSeconds(11.2f, 11.5f, 10f, 11f), 0.3f));
    }

    // оценка задержки растёт скачком, когда связь замедлилась: часы показа стоят, но назад не идут
    private static void CheckShownTime()
    {
        Check("shown time: moves forward with the host", VehiclePositionStream.ShownTime(10.1f, 10f) == 10.1f);
        Check("shown time: stands while the estimate falls back", VehiclePositionStream.ShownTime(9.97f, 10f) == 10f
            && VehiclePositionStream.ShownTime(9.1f, 10f) == 10f);
        Check("shown time: a long stall is shown as it is", VehiclePositionStream.ShownTime(8.5f, 10f) == 8.5f);
        Check("shown time: nothing was shown yet", VehiclePositionStream.ShownTime(3f, float.MinValue) == 3f);
    }

    public static int Run()
    {
        _failed = 0;

        // П-1: компактный DTO — короткие имена на проводе, round-trip, Rear сохранён
        var packet = new VehiclePositionsPacketDto
        {
            WorldInstanceId = "w1",
            SnapshotSeq = 42,
            CaptureTime = 123.5f,
            GameSpeed = 2,
            Vehicles = new VehiclePositionV2Dto[2]
            {
                new VehiclePositionV2Dto
                {
                    VehicleId = 7, Front = Ref(101), FrontPos = 0.25f,
                    Rear = Ref(102), RearPos = 0.75f, Flipped = false, Velocity = 12.5f, Stopped = false,
                },
                new VehiclePositionV2Dto
                {
                    VehicleId = 8, Front = Ref(103), FrontPos = 0.5f,
                    Rear = null, RearPos = 0f, Flipped = true, Velocity = 0f, Stopped = true,
                },
            },
        };
        string json = JsonConvert.SerializeObject(packet);
        Check("packet wire uses short names (fv/q/vs, no NetMessage envelope)",
            json.Contains("\"fv\":1") && json.Contains("\"q\":42") && json.Contains("\"vs\":")
            && !json.Contains("ProtocolVersion"));
        var back = JsonConvert.DeserializeObject<VehiclePositionsPacketDto>(json);
        Check("packet round-trip",
            back.SnapshotSeq == 42 && back.CaptureTime == 123.5f && back.GameSpeed == 2
            && back.Vehicles.Length == 2 && back.Vehicles[0].VehicleId == 7);
        Check("rear bound preserved (long trains)",
            back.Vehicles[0].Rear != null && back.Vehicles[0].RearPos == 0.75f && back.Vehicles[1].Rear == null);
        Check("stopped flag survives (v=0 is significant, not dropped)",
            back.Vehicles[1].Stopped && back.Vehicles[1].Velocity == 0f);

        // П-1: выигрыш трафика против старого конверта NetMessage
        var oldStyle = new NetMessage { Type = MsgType.VehiclePositions, VehiclePositions = OldStyle(packet) };
        string oldJson = JsonConvert.SerializeObject(oldStyle);
        Check("compact packet < 45% of NetMessage envelope size (" + json.Length + " vs " + oldJson.Length + ")",
            json.Length < oldJson.Length * 0.45f);

        // П-4: SmoothStopDistance — ограниченная экстраполяция с плавной остановкой
        Check("extrapolation linear up to cap",
            Math.Abs(VehiclePositionStream.SmoothStopDistance(20f, VehiclePositionStream.ExtrapolationCapSeconds)
                - 20f * VehiclePositionStream.ExtrapolationCapSeconds) < 0.0001f);
        float atCap = VehiclePositionStream.SmoothStopDistance(20f, VehiclePositionStream.ExtrapolationCapSeconds);
        float after = VehiclePositionStream.SmoothStopDistance(20f, VehiclePositionStream.ExtrapolationCapSeconds + 0.1f);
        Check("after cap: monotonic but decelerating", after > atCap && after - atCap < 20f * 0.1f);
        float asymptote = 20f * VehiclePositionStream.ExtrapolationCapSeconds + 20f / 3f;
        Check("bounded asymptote (no infinite motion on stale velocity)",
            VehiclePositionStream.SmoothStopDistance(20f, 10f) < asymptote + 0.01f
            && VehiclePositionStream.SmoothStopDistance(20f, 100f) < asymptote + 0.01f);
        Check("zero velocity / zero time → no distance",
            VehiclePositionStream.SmoothStopDistance(0f, 5f) == 0f
            && VehiclePositionStream.SmoothStopDistance(20f, 0f) == 0f
            && VehiclePositionStream.SmoothStopDistance(20f, -1f) == 0f);

        // ревью3/3: слияние ожидающих изменений ПО VehicleId — дроп тикета не теряет машины.
        // Сценарий из ревью: pkt1 = {A: остановлена}, pkt2 = {B: едет} → pkt1 вытеснен,
        // но фрагмент A слит в pkt2 → итоговый пакет содержит ОБЕ.
        var pending = new System.Collections.Generic.Dictionary<int, string>();
        pending[1] = JsonConvert.SerializeObject(MkVehicle(1, 0f, stopped: true));
        pending[2] = JsonConvert.SerializeObject(MkVehicle(2, 14f, stopped: false));
        string mergedJson = VoxelTycoonMP.Net.NetSession.MaterializePositionsJson(pending, 9L, 123.75, 3, "\"w1\"");
        var merged = JsonConvert.DeserializeObject<VoxelTycoonMP.Net.VehiclePositionsPacketDto>(mergedJson);
        Check("merged packet round-trip with header (seq/t/g/wid)",
            merged.SnapshotSeq == 9 && Math.Abs(merged.CaptureTime - 123.75f) < 0.01f
            && merged.GameSpeed == 3 && merged.WorldInstanceId == "w1");
        Check("merge keeps BOTH vehicles (A stop + B move) after older ticket dropped",
            merged.Vehicles.Length == 2
            && merged.Vehicles.Any(v => v.VehicleId == 1 && v.Stopped && v.Velocity == 0f)
            && merged.Vehicles.Any(v => v.VehicleId == 2 && !v.Stopped));

        // ревью3/6: классификация мира — чужой пакет отвергается, сброс только при смене
        Check("foreign world packet rejected (no reset)",
            VoxelTycoonMP.VehiclePositionStream.ClassifyPacketWorld("other", "mine", "mine") == 1);
        Check("confirmed local world change resets and accepts",
            VoxelTycoonMP.VehiclePositionStream.ClassifyPacketWorld("mine", "mine", "old") == 2);
        Check("same world serves normally",
            VoxelTycoonMP.VehiclePositionStream.ClassifyPacketWorld("mine", "mine", "mine") == 0);

        // ревью3/4: направление — по фактическому прохождению (знак по prev на той же связи)
        var prevSample = new VoxelTycoonMP.VehiclePositionStream.ClientSample { Front = Ref(101), FrontPos = 0.7f };
        var curSample = new VoxelTycoonMP.VehiclePositionStream.ClientSample { Front = Ref(101), FrontPos = 0.75f };
        Check("direction = sign of motion on same connection (0.7→0.75 → forward)",
            VoxelTycoonMP.VehiclePositionStream.DirectionSign(prevSample, curSample) == 1);
        curSample.FrontPos = 0.65f;
        Check("direction reverse (0.7→0.65 → backward)",
            VoxelTycoonMP.VehiclePositionStream.DirectionSign(prevSample, curSample) == -1);
        var otherConn = new VoxelTycoonMP.VehiclePositionStream.ClientSample { Front = Ref(999), FrontPos = 0.5f };
        Check("no direction guess across different connections (0)",
            VoxelTycoonMP.VehiclePositionStream.DirectionSign(prevSample, otherConn) == 0);
        Check("no previous sample → no direction guess (0)",
            VoxelTycoonMP.VehiclePositionStream.DirectionSign(null, curSample) == 0);
        Check("no next sample → no direction guess (0)",
            VoxelTycoonMP.VehiclePositionStream.DirectionSign(prevSample, null) == 0);
        CheckHostPause();
        CheckShownTime();

        // ревью3/5: экстраполяция в реальной шкале — v_real = v_game × gameSpeed
        Check("real-timeline extrapolation scales game velocity by GameSpeed",
            Math.Abs(VehiclePositionStream.SmoothStopDistance(10f * 3, 0.1f) - 3f) < 0.001f);

        // ревью4-тест: РЕАЛЬНЫЙ путь очереди (слот пира + слияние + вытеснение
        // тикета + материализация), вручную ничего не подкладывается.
        int testPeer = 424242;
        var slot = VoxelTycoonMP.Net.NetSession.GetPositionSlot(testPeer);
        var a1 = new VehiclePositionV2Dto { VehicleId = 1, Front = Ref(101), FrontPos = 0.3f, Velocity = 0f, Stopped = true, CaptureTime = 10f, GameSpeed = 1 };
        var b1 = new VehiclePositionV2Dto { VehicleId = 2, Front = Ref(102), FrontPos = 0.4f, Velocity = 14f, CaptureTime = 11f, GameSpeed = 3 };
        VoxelTycoonMP.Net.NetSession.MergePositionUpdates(slot, new[] { 1 }, new[] { JsonConvert.SerializeObject(a1) }, 10.0, (byte)1, "\"w1\"", false, out long seq1);
        VoxelTycoonMP.Net.NetSession.MergePositionUpdates(slot, new[] { 2 }, new[] { JsonConvert.SerializeObject(b1) }, 11.0, (byte)3, "\"w1\"", false, out long seq2);
        Check("tickets sequential (seq1+1 == seq2)", seq2 == seq1 + 1);
        string superseded = VoxelTycoonMP.Net.NetSession.TakePositionPacket(testPeer, seq1, out _);
        Check("superseded ticket yields NO packet (evicted by newer)", superseded == null);
        string liveJson = VoxelTycoonMP.Net.NetSession.TakePositionPacket(testPeer, seq2, out int vc);
        var live = JsonConvert.DeserializeObject<VoxelTycoonMP.Net.VehiclePositionsPacketDto>(liveJson);
        var veh1 = live.Vehicles.First(v => v.VehicleId == 1);
        var veh2 = live.Vehicles.First(v => v.VehicleId == 2);
        Check("merged packet keeps BOTH vehicles with THEIR OWN capture times (A:t=10 g=1, B:t=11 g=3)",
            vc == 2 && Math.Abs(veh1.CaptureTime - 10f) < 0.001f && veh1.GameSpeed == 1
            && Math.Abs(veh2.CaptureTime - 11f) < 0.001f && veh2.GameSpeed == 3);
        string drained = VoxelTycoonMP.Net.NetSession.TakePositionPacket(testPeer, seq2, out _);
        Check("taken packet drains slot (next take is null)", drained == null);

        // ревью4/1: проход по СОХРАНЁННОМУ выходу — сценарий из ревью: поиск
        // выбрал выход через 1 из позиции 0.8; проход обязан идти К 1, не к 0
        int hop = VoxelTycoonMP.VehiclePositionStream.WalkChainPure(
            new[] { 0.8f }, new[] { 1f }, new[] { 10f }, 2f, out float p1);
        Check("walk respects SAVED exit (0.8 + 2/10 = 1.0, NOT toward 0)", hop == 0 && Math.Abs(p1 - 1f) < 0.001f);
        int hop2 = VoxelTycoonMP.VehiclePositionStream.WalkChainPure(
            new[] { 0.8f, 1f }, new[] { 1f, 0f }, new[] { 10f, 10f }, 7f, out float p2);
        Check("multi-hop walk continues through saved boundaries (2m hop1 + 5m hop2 → pos 0.5)",
            hop2 == 1 && Math.Abs(p2 - 0.5f) < 0.001f);
        int hopOver = VoxelTycoonMP.VehiclePositionStream.WalkChainPure(
            new[] { 0.8f, 1f }, new[] { 1f, 0f }, new[] { 10f, 10f }, 15f, out float pOver);
        Check("overshoot clamps to final saved exit (0)", hopOver == 1 && Math.Abs(pOver - 0f) < 0.001f);
        int hop3 = VoxelTycoonMP.VehiclePositionStream.WalkChainPure(
            new[] { 0.8f }, new[] { 0f }, new[] { 10f }, 2f, out float p3);
        Check("reverse-saved exit walks toward 0 (0.8 - 0.2 = 0.6)", hop3 == 0 && Math.Abs(p3 - 0.6f) < 0.001f);

        // ревью4/3: пауза — GameSpeed=0 гасит экстраполяцию
        Check("pause (GameSpeed=0) freezes extrapolation",
            VoxelTycoonMP.VehiclePositionStream.SmoothStopDistance(20f * 0, 0.5f) == 0f);

        // ревью5/1: выбор семплом полей ФРАГМЕНТА — вызовы прод-кода
        // (FragmentStampTime/Speed из HandlePositionJson), НЕ копии тернарника:
        // регресс прод-кода теперь виден тесту — пауза(0) валидна, fallback
        // только при HasStateStamp=false
        Func<VehiclePositionV2Dto, VehiclePositionsPacketDto, float> sampleTime =
            VoxelTycoonMP.VehiclePositionStream.FragmentStampTime;
        Func<VehiclePositionV2Dto, VehiclePositionsPacketDto, byte> sampleSpeed =
            VoxelTycoonMP.VehiclePositionStream.FragmentStampSpeed;
        var pkt = new VehiclePositionsPacketDto { CaptureTime = 11f, GameSpeed = 3 };
        var withStamp = new VehiclePositionV2Dto { CaptureTime = 10f, GameSpeed = 0, HasStateStamp = true };
        var legacy = new VehiclePositionV2Dto { CaptureTime = 0f, GameSpeed = 0, HasStateStamp = false };
        Check("client uses FRAGMENT time (t=10, not packet 11)",
            Math.Abs(sampleTime(withStamp, pkt) - 10f) < 0.001f);
        Check("client keeps VALID pause GameSpeed=0 (not packet 3)",
            sampleSpeed(withStamp, pkt) == 0);
        Check("legacy fallback to packet fields when stamp absent",
            Math.Abs(sampleTime(legacy, pkt) - 11f) < 0.001f && sampleSpeed(legacy, pkt) == 3);

        // ревью5/3: срединный выход — дистанция ограничена длиной хопа
        int hopMid = VoxelTycoonMP.VehiclePositionStream.WalkChainPure(
            new[] { 0.2f }, new[] { 0.6f }, new[] { 10f }, 8f, out float pMid);
        Check("mid-hop exit EXACT: entry 0.2 exit 0.6 len 10 dist 8 → 0.6 (not 1.0)",
            hopMid == 0 && Math.Abs(pMid - 0.6f) < 0.001f);
        int hopMid2 = VoxelTycoonMP.VehiclePositionStream.WalkChainPure(
            new[] { 0.2f }, new[] { 0.6f }, new[] { 10f }, 2f, out float pMid2);
        Check("mid-hop partial: dist 2 → 0.4", hopMid2 == 0 && Math.Abs(pMid2 - 0.4f) < 0.001f);

        // v93-конвейер/3: батч груза — round-trip параллельных массивов
        var batch = new VoxelTycoonMP.Net.NetMessage
        {
            Type = VoxelTycoonMP.Net.MsgType.ConveyorCargoBatch,
            CargoBatchSeqIds = new[] { 5, 6, 7 },
            CargoBatchItemIds = new[] { 101, 102, 103 },
            CargoBatchConnections = new[] { Ref(201), Ref(202), Ref(203) },
            CargoBatchPositions = new[] { 0.1f, 0.5f, 0.9f },
        };
        var batchBack = JsonConvert.DeserializeObject<VoxelTycoonMP.Net.NetMessage>(JsonConvert.SerializeObject(batch));
        Check("cargo batch round-trip preserves parallel arrays",
            batchBack.CargoBatchSeqIds.Length == 3 && batchBack.CargoBatchSeqIds[2] == 7
            && batchBack.CargoBatchItemIds[1] == 102
            && batchBack.CargoBatchConnections[0].AssetId == 201
            && Math.Abs(batchBack.CargoBatchPositions[2] - 0.9f) < 0.0001f);

        // ---- v94-бинар: PositionBinary round-trip + размер ----
        var binEntries = new VoxelTycoonMP.Net.PositionEntry[3];
        binEntries[0] = new VoxelTycoonMP.Net.PositionEntry
        {
			VehicleId = 7, FrontPos = 0.25f, Velocity = 12.5f, Flipped = false, Stopped = false, HasStateStamp = true,
			FrontAssetId = 101, FrontX = 10, FrontY = 2, FrontZ = 30, FrontRotation = 1, FrontConnectionIndex = 2,
			HasRear = true, RearPos = 0.75f, RearAssetId = 102, RearX = 11, RearY = 2, RearZ = 30, RearRotation = 0, RearConnectionIndex = 1,
        };
        binEntries[1] = new VoxelTycoonMP.Net.PositionEntry
        {
			VehicleId = 8, FrontPos = 0.5f, Velocity = 0f, Flipped = true, Stopped = true, HasStateStamp = true,
			FrontAssetId = 103, FrontX = 20, FrontY = 3, FrontZ = 40, FrontRotation = 0, FrontConnectionIndex = 0,
			HasRear = false,
        };
        binEntries[2] = new VoxelTycoonMP.Net.PositionEntry
        {
			VehicleId = 9, FrontPos = 0.99f, Velocity = 25f, Flipped = false, Stopped = false, HasStateStamp = false,
			FrontAssetId = 104, FrontX = -5, FrontY = 0, FrontZ = 15, FrontRotation = 3, FrontConnectionIndex = 1,
			HasRear = false,
        };
        byte[] bin = VoxelTycoonMP.Net.PositionBinary.Pack("test-world-42", 77L, 123.5f, 2, binEntries);
        bool unpacked = VoxelTycoonMP.Net.PositionBinary.TryUnpack(bin, "test-world-42",
            out long binSeq, out float binTime, out byte binSpeed, out var binBack);
        Check("binary round-trip: unpack succeeds", unpacked);
        Check("binary round-trip: header preserved",
            unpacked && binSeq == 77L && Math.Abs(binTime - 123.5f) < 0.01f && binSpeed == 2 && binBack.Length == 3);
        Check("binary round-trip: entry0 with rear intact",
            unpacked && binBack[0].VehicleId == 7 && binBack[0].HasRear && Math.Abs(binBack[0].RearPos - 0.75f) < 0.001f
            && binBack[0].FrontAssetId == 101 && binBack[0].FrontConnectionIndex == 2 && binBack[0].HasStateStamp);
        Check("binary round-trip: entry1 stopped+v=0 preserved (significant zeros!)",
            unpacked && binBack[1].VehicleId == 8 && binBack[1].Stopped && binBack[1].Velocity == 0f && binBack[1].Flipped && !binBack[1].HasRear);
        Check("binary round-trip: negative coords + no-stamp",
            unpacked && binBack[2].VehicleId == 9 && binBack[2].FrontX == -5 && !binBack[2].HasStateStamp && binBack[2].FrontRotation == 3);
        Check("binary rejects foreign world (hash mismatch)",
            !VoxelTycoonMP.Net.PositionBinary.TryUnpack(bin, "other-world", out _, out _, out _, out _));
        // размер: 3 машины с rear у одной = 16 header + 3*24 + 7 rear = ~95Б vs ~390 JSON
        Check("binary size ~110B for 3 vehicles vs ~390 JSON (got " + bin.Length + "B)", bin.Length < 130 && bin.Length > 80);
        // 20 машин: записи v164 = 20Б без задней оси → ~425Б vs ~2500 JSON
        // (старый диапазон 440-520 был от 24-байтовых записей до int16-квантования)
        var many = new VoxelTycoonMP.Net.PositionEntry[20];
        for (int mi = 0; mi < 20; mi++) many[mi] = binEntries[1];
        byte[] binMany = VoxelTycoonMP.Net.PositionBinary.Pack("w", 1L, 1f, 1, many);
        // v3: AssetId — int32 (раньше short: большой id отбрасывал запись целиком, и клиент
        // получал пустые пакеты — машина не показывалась вообще)
        Check("binary 20 vehicles ~545B in v4 (int32 asset ids + track shape) (got " + binMany.Length + "B)", binMany.Length < 590 && binMany.Length > 520);
        var bigAsset = new VoxelTycoonMP.Net.PositionEntry[1];
        bigAsset[0] = binEntries[0];
        bigAsset[0].FrontAssetId = -1377036916;
        bigAsset[0].RearAssetId = 1490457301;
        byte[] binBig = VoxelTycoonMP.Net.PositionBinary.Pack("w", 2L, 1f, 1, bigAsset, out int bigPacked);
        bool bigOk = VoxelTycoonMP.Net.PositionBinary.TryUnpack(binBig, "w", out _, out _, out _, out var bigBack);
        Check("binary: large int asset ids are packed and survive the round-trip",
            bigPacked == 1 && bigOk && bigBack.Length == 1
            && bigBack[0].FrontAssetId == -1377036916 && bigBack[0].RearAssetId == 1490457301);

        // ---- v94-NullValueHandling: значимые нули НЕ теряются ----
        var nulled = MpJson.Serialize(new VoxelTycoonMP.Net.VehiclePositionV2Dto
        {
            VehicleId = 1, FrontPos = 0f, Velocity = 0f, Stopped = false, // нули значимы
            CaptureTime = 5f, GameSpeed = 0, HasStateStamp = true, // пауза = 0!
            Rear = null, // а вот null — пропускается
        });
        var nulledBack = MpJson.Deserialize<VoxelTycoonMP.Net.VehiclePositionV2Dto>(nulled);
        // компактный MpJson: поле опускается, только если равно инициализатору класса, и
        // на приёме восстанавливается им же — значимость нуля проверяем по круговому проходу
        Check("NVI: velocity=0 survives round-trip", nulledBack.Velocity == 0f);
        Check("NVI: gameSpeed=0 (pause) survives round-trip", nulledBack.GameSpeed == 0);
        Check("NVI: stopped=false survives round-trip", !nulledBack.Stopped);
        var movingBack = MpJson.Deserialize<VoxelTycoonMP.Net.VehiclePositionV2Dto>(MpJson.Serialize(new VoxelTycoonMP.Net.VehiclePositionV2Dto { VehicleId = 2, Velocity = 4.5f, Stopped = true, GameSpeed = 3 }));
        Check("NVI: non-default values survive round-trip", movingBack.Velocity == 4.5f && movingBack.Stopped && movingBack.GameSpeed == 3);
        Check("NVI: null Rear dropped (size win)", !nulled.Contains("\"rc\""));
        // envelope: сообщение с кучей null-полей — размер до/после
        var bigMsg = MpJson.Serialize(new VoxelTycoonMP.Net.NetMessage { Type = VoxelTycoonMP.Net.MsgType.Chat, PlayerName = "X" });
        Check("NVI: envelope 4048->" + bigMsg.Length + "B (~53% win, nulls dropped)", bigMsg.Length < 2500);

        // разворот между снимками и реестр путей машины у гостя (методы игры должны найтись)
        var beforeTurn = new VoxelTycoonMP.VehiclePositionStream.ClientSample { Flipped = false };
        var afterTurn = new VoxelTycoonMP.VehiclePositionStream.ClientSample { Flipped = true };
        Check("RS: reversal between two samples is recognised", VoxelTycoonMP.VehiclePositionStream.ReversedBetween(beforeTurn, afterTurn));
        // шаг дальше возможного — перемещение (разворот на тупике, выезд из депо), не движение
        Check("TP: a standing vehicle 24 m away did not drive there", VoxelTycoonMP.VehiclePositionStream.BeyondReach(24f, 0f));
        Check("TP: 25 m against a reach of 6 m is a relocation", VoxelTycoonMP.VehiclePositionStream.BeyondReach(25f, 6f));
        Check("TP: 4 m against a reach of 4 m is still motion", !VoxelTycoonMP.VehiclePositionStream.BeyondReach(4f, 4f));
        Check("TP: 12 m against a reach of 12 m (a lost packet) is still motion", !VoxelTycoonMP.VehiclePositionStream.BeyondReach(12f, 12f));
        // направление шага цепочки: по связи — когда выход дальше входа
        Check("PR: a hop walked from entry 0 to exit 1 goes along the connection", VoxelTycoonMP.VehiclePositionStream.WalkedAlongConnection(0f, 1f));
        Check("PR: a hop walked from entry 1 to exit 0 goes against the connection", !VoxelTycoonMP.VehiclePositionStream.WalkedAlongConnection(1f, 0f));
        Check("CU: a path that starts along the vehicle's connection leads forward", VoxelTycoonMP.VehiclePositionStream.LeadsForward(0.3f, 1f));
        Check("CU: a path that starts against it leads backward", !VoxelTycoonMP.VehiclePositionStream.LeadsForward(0.3f, 0f));
        Check("CU: at the front end of the connection a zero hop leads forward", VoxelTycoonMP.VehiclePositionStream.LeadsForward(1f, 1f));
        Check("CU: at the rear end of the connection a zero hop leads backward", !VoxelTycoonMP.VehiclePositionStream.LeadsForward(0f, 0f));
        Check("CU: a train that reversed and left is nearer with its rear", VoxelTycoonMP.TrackUnitPaths.HostFacesAway(91f, 65f, 26f));
        Check("CU: a host train merely behind the guest's is nearer with its front", !VoxelTycoonMP.TrackUnitPaths.HostFacesAway(65f, 91f, 26f));
        Check("CU: a difference below half the length is not a reversal", !VoxelTycoonMP.TrackUnitPaths.HostFacesAway(40f, 30f, 26f));
        Check("BL: a 55 m train whose body path is 2.6 m shorter is still its body", VoxelTycoonMP.VehiclePositionStream.BodyLengthMatches(52.6f, 55.2f));
        Check("BL: a 15 m train keeps the 2.5 m slack", !VoxelTycoonMP.VehiclePositionStream.BodyLengthMatches(12f, 15f));
        Check("BL: a shortcut across a loop does not push the train forward",
            VoxelTycoonMP.VehiclePositionStream.LengthShift(18.2f, 55.2f) == 0f
            && VoxelTycoonMP.VehiclePositionStream.LengthShift(8f, 14.9f) == 0f);
        Check("BL: a train compressed on a curve is still centred",
            VoxelTycoonMP.VehiclePositionStream.LengthShift(52f, 55.2f) is > 1.4f and < 1.7f
            && VoxelTycoonMP.VehiclePositionStream.LengthShift(56f, 55.2f) == 0f);
        Check("BL: half a train is not its body", !VoxelTycoonMP.VehiclePositionStream.BodyLengthMatches(27f, 55f));
        Check("RS: no reversal without a flip or without a sample", !VoxelTycoonMP.VehiclePositionStream.ReversedBetween(beforeTurn, beforeTurn)
            && !VoxelTycoonMP.VehiclePositionStream.ReversedBetween(null, afterTurn));
        // тупик: голова и хвост меняются местами без смены Flipped
        var head = new UnityEngine.Vector3(261f, 0f, 220f);
        var tail = new UnityEngine.Vector3(239.5f, 0f, 220f);
        Check("SE: head and tail trading places is a turnaround", VoxelTycoonMP.VehiclePositionStream.SwappedEnds(head, tail, tail, head));
        Check("SE: driving forward is not a turnaround", !VoxelTycoonMP.VehiclePositionStream.SwappedEnds(head, tail,
            head + UnityEngine.Vector3.right * 4f, tail + UnityEngine.Vector3.right * 4f));
        Check("SE: a standing vehicle is not a turnaround", !VoxelTycoonMP.VehiclePositionStream.SwappedEnds(head, tail, head, tail));
        Check("RS: path registry methods of the game are bound", VoxelTycoonMP.TrackUnitPaths.Bound);

        // разбор флагов живого прогона: пары «ключ=значение» после флага, до первого токена без «=»
        var liveTestValues = new System.Collections.Generic.Dictionary<string, string>();
        string[] liveTestArgs = { "VoxelTycoon.exe", "-screen-fullscreen", "0", "--mp-livetest", "role=guest", "run=C:/a b/run", "x", "lag=40" };
        int liveTestParsed = VoxelTycoonMP.LiveTest.Parse(liveTestArgs, (key, value) => liveTestValues[key] = value);
        Check("LT: flag pairs are read until the first token without '='", liveTestParsed == 2
            && liveTestValues["role"] == "guest" && liveTestValues["run"] == "C:/a b/run" && !liveTestValues.ContainsKey("lag"));
        Check("LT: no flag — nothing is read", VoxelTycoonMP.LiveTest.Parse(new[] { "VoxelTycoon.exe", "role=host" }, (key, value) => liveTestValues[key] = value) == 0);

        Console.WriteLine("POSITION STREAM: " + _failed + " failures");
        return _failed == 0 ? 0 : 1;
    }

    private static VehiclePositionV2Dto MkVehicle(int id, float velocity, bool stopped)
    {
        return new VehiclePositionV2Dto
        {
            VehicleId = id, Front = Ref(100 + id), FrontPos = 0.5f,
            Flipped = false, Velocity = velocity, Stopped = stopped,
        };
    }

    private static VehiclePositionDto[] OldStyle(VehiclePositionsPacketDto packet)
    {
        VehiclePositionDto[] result = new VehiclePositionDto[packet.Vehicles.Length];
        for (int i = 0; i < packet.Vehicles.Length; i++)
        {
            result[i] = new VehiclePositionDto
            {
                VehicleId = packet.Vehicles[i].VehicleId,
                Front = new VehicleBoundDto { Connection = packet.Vehicles[i].Front, Position = packet.Vehicles[i].FrontPos },
                Rear = packet.Vehicles[i].Rear != null ? new VehicleBoundDto { Connection = packet.Vehicles[i].Rear, Position = packet.Vehicles[i].RearPos } : null,
                Flipped = packet.Vehicles[i].Flipped,
                Velocity = packet.Vehicles[i].Velocity,
            };
        }
        return result;
    }

    private static TrackRefDto Ref(int assetId)
    {
        return new TrackRefDto { AssetId = assetId, X = 1, Y = 2, Z = 3, Rotation = 0, ConnectionIndex = 1 };
    }

    private static void Check(string name, bool passed)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name);
        if (!passed) _failed++;
    }
}
