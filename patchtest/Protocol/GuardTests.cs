using System;
using System.Collections.Generic;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// Р—Р°С‰РёС‚С‹ С…РѕСЃС‚Р° РѕС‚ РєР»РёРµРЅС‚Р°, РєРѕС‚РѕСЂС‹Р№ С€Р»С‘С‚ СЃР»РёС€РєРѕРј РјРЅРѕРіРѕ: Р°РЅС‚Рё-С„Р»СѓРґ РїРѕСЃС‚СЂРѕР№РєРё РїСѓС‚РµР№,
// РёРЅС‚РµСЂРІР°Р» РјРµР¶РґСѓ С‚СЏР¶С‘Р»С‹РјРё Р·Р°РїСЂРѕСЃР°РјРё Рё РїРѕРІС‚РѕСЂРЅС‹Р№ Hello. Р’СЃС‘ РЅР° РїРѕРґРјРµРЅРЅС‹С… С‡Р°СЃР°С….
internal static class GuardTests
{
    private static int _failed;

    private static float _now;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    private static NetMessage TrackOp(int built, long opSeq = 0L, int removed = 0, int bridges = 0)
    {
        return new NetMessage
        {
            Type = MsgType.TrackBuildConfirmed,
            OpSeq = opSeq,
            TrackSegments = built > 0 ? new TrackSegmentDto[built] : null,
            RemovedSegments = removed > 0 ? new TrackSegmentDto[removed] : null,
            Bridges = bridges > 0 ? new BridgeSegmentDto[bridges] : null
        };
    }

    // СЃРєРѕР»СЊРєРѕ РѕРїРµСЂР°С†РёР№ РїРѕРґСЂСЏРґ РїСЂРѕС…РѕРґРёС‚, РїРѕРєР° Р·Р°С‰РёС‚Р° РЅРµ РѕС‚РєР°Р¶РµС‚ (РЅРµ Р±РѕР»СЊС€Рµ limit)
    private static int PassedInARow(int peerKey, int segmentsEach, int limit)
    {
        int passed = 0;
        while (passed < limit && TrackFloodGuard.TryConsume(peerKey, TrackOp(segmentsEach)))
        {
            passed++;
        }
        return passed;
    }

    private static void ResetAll()
    {
        TrackFloodGuard.Reset();
        HostRequestThrottle.Reset();
        HostPeerRegistry.Clear();
        PlayerRegistry.Clear();
        NetSession.PeerSteamIds.Clear();
        _now = 1000f;
    }

    public static int Run()
    {
        _failed = 0;
        Func<float> floodClock = TrackFloodGuard.Clock;
        Func<float> throttleClock = HostRequestThrottle.Clock;
        bool guardSetting = MpSettings.Data.HostTrackFloodGuard;
        TrackFloodGuard.Clock = () => _now;
        HostRequestThrottle.Clock = () => _now;
        try
        {
            MpSettings.Data.HostTrackFloodGuard = true;
            TrackFlood();
            RequestThrottle();
            RepeatedHello();
            FlattenHeights();
            PayloadCaps();
            CompanySnapshotMerge();
            EveryCommandCloses();
        }
        finally
        {
            ResetAll();
            TrackFloodGuard.Clock = floodClock;
            HostRequestThrottle.Clock = throttleClock;
            MpSettings.Data.HostTrackFloodGuard = guardSetting;
        }
        Console.WriteLine("GUARDS: " + _failed + " failures");
        return _failed == 0 ? 0 : 1;
    }

    private static void TrackFlood()
    {
        Console.WriteLine("-- TrackFloodGuard --");

        // Р¤1: Р·Р°РїР°СЃ вЂ” 40 РѕРїРµСЂР°С†РёР№ РїРѕРґСЂСЏРґ, СЃРѕСЂРѕРє РїРµСЂРІР°СЏ РѕС‚РєР»РѕРЅСЏРµС‚СЃСЏ
        ResetAll();
        Check("Р¤1 РїРѕРґСЂСЏРґ РїСЂРѕС…РѕРґРёС‚ СЂРѕРІРЅРѕ 40 РѕРїРµСЂР°С†РёР№", PassedInARow(1, 1, 100) == 40);

        // Р¤2: РїРѕРїРѕР»РЅРµРЅРёРµ 12 РѕРїРµСЂР°С†РёР№ РІ СЃРµРєСѓРЅРґСѓ, РЅРѕ РЅРµ РІС‹С€Рµ Р·Р°РїР°СЃР°
        _now += 1f;
        Check("Р¤2 С‡РµСЂРµР· СЃРµРєСѓРЅРґСѓ РґРѕСЃС‚СѓРїРЅС‹ РµС‰С‘ 12 РѕРїРµСЂР°С†РёР№", PassedInARow(1, 1, 100) == 12);
        _now += 3600f;
        Check("Р¤2 РїРѕСЃР»Рµ РґРѕР»РіРѕРіРѕ РїСЂРѕСЃС‚РѕСЏ Р·Р°РїР°СЃ РЅРµ Р±РѕР»СЊС€Рµ 40", PassedInARow(1, 1, 100) == 40);

        // Р¤3: РІРµРґСЂРѕ СЃРµРіРјРµРЅС‚РѕРІ вЂ” 1500 РІ Р·Р°РїР°СЃРµ, 150 РІ СЃРµРєСѓРЅРґСѓ
        ResetAll();
        Check("Р¤3 Р»РёРЅРёСЏ РІ 1500 СЃРµРіРјРµРЅС‚РѕРІ РїСЂРѕС…РѕРґРёС‚ СЃ РїРѕР»РЅС‹Рј РІРµРґСЂРѕРј", TrackFloodGuard.TryConsume(1, TrackOp(1500)));
        Check("Р¤3 СЃР»РµРґРѕРј РґР°Р¶Рµ 1 СЃРµРіРјРµРЅС‚ РѕС‚РєР»РѕРЅСЏРµС‚СЃСЏ", !TrackFloodGuard.TryConsume(1, TrackOp(1)));
        _now += 1f;
        Check("Р¤3 С‡РµСЂРµР· СЃРµРєСѓРЅРґСѓ 151 СЃРµРіРјРµРЅС‚ вЂ” РµС‰С‘ РЅРµС‚", !TrackFloodGuard.TryConsume(1, TrackOp(151)));
        Check("Р¤3 С‡РµСЂРµР· СЃРµРєСѓРЅРґСѓ 150 СЃРµРіРјРµРЅС‚РѕРІ вЂ” РґР°", TrackFloodGuard.TryConsume(1, TrackOp(150)));

        // Р¤4: РѕРїРµСЂР°С†РёСЏ РєСЂСѓРїРЅРµРµ РІРµРґСЂР° РїСЂРѕС…РѕРґРёС‚ С‚РѕР»СЊРєРѕ СЃ РїРѕР»РЅС‹Рј РІРµРґСЂРѕРј (РёРЅР°С‡Рµ РґР»РёРЅРЅСѓСЋ Р»РёРЅРёСЋ РЅРµ РїРѕСЃС‚СЂРѕРёС‚СЊ РІРѕРІСЃРµ)
        ResetAll();
        Check("Р¤4 3000 СЃРµРіРјРµРЅС‚РѕРІ СЃ РїРѕР»РЅС‹Рј РІРµРґСЂРѕРј РїСЂРѕС…РѕРґСЏС‚", TrackFloodGuard.TryConsume(1, TrackOp(3000)));
        _now += 9f;
        Check("Р¤4 3000 СЃРµРіРјРµРЅС‚РѕРІ СЃ РІРµРґСЂРѕРј РЅР° 1350 вЂ” РѕС‚РєР°Р·", !TrackFloodGuard.TryConsume(1, TrackOp(3000)));
        _now += 1f;
        Check("Р¤4 РїРѕСЃР»Рµ РїРѕР»РЅРѕРіРѕ РїРѕРїРѕР»РЅРµРЅРёСЏ СЃРЅРѕРІР° РїСЂРѕС…РѕРґСЏС‚", TrackFloodGuard.TryConsume(1, TrackOp(3000)));

        // Р¤5: РІ СЃС‡С‘С‚ РёРґСѓС‚ РїРѕСЃС‚СЂРѕРµРЅРЅС‹Рµ, СЃРЅРµСЃС‘РЅРЅС‹Рµ СЃРµРіРјРµРЅС‚С‹ Рё РјРѕСЃС‚С‹ РІРјРµСЃС‚Рµ
        ResetAll();
        Check("Р¤5 1000 РїРѕСЃС‚СЂРѕРµРЅРѕ + 400 СЃРЅРµСЃРµРЅРѕ + 100 РјРѕСЃС‚РѕРІ = РІСЃС‘ РІРµРґСЂРѕ", TrackFloodGuard.TryConsume(1, TrackOp(1000, 0L, 400, 100)));
        Check("Р¤5 РїРѕСЃР»Рµ СЌС‚РѕРіРѕ РІРµРґСЂРѕ РїСѓСЃС‚Рѕ", !TrackFloodGuard.TryConsume(1, TrackOp(0, 0L, 1)));

        // Р¤6: РѕС‚РєР°Р· РЅРёС‡РµРіРѕ РЅРµ СЃРїРёСЃС‹РІР°РµС‚ вЂ” РѕС‚РєР»РѕРЅС‘РЅРЅС‹Рµ РїРѕРїС‹С‚РєРё РЅРµ РѕС‚РѕРґРІРёРіР°СЋС‚ РјРѕРјРµРЅС‚, РєРѕРіРґР° СЃРЅРѕРІР° РјРѕР¶РЅРѕ
        ResetAll();
        PassedInARow(1, 1, 100);
        for (int i = 0; i < 100; i++)
        {
            TrackFloodGuard.TryConsume(1, TrackOp(1));
        }
        _now += 1f;
        Check("Р¤6 СЃС‚Рѕ РѕС‚РєР°Р·РѕРІ РїРѕРґСЂСЏРґ РЅРµ С€С‚СЂР°С„СѓСЋС‚: С‡РµСЂРµР· СЃРµРєСѓРЅРґСѓ СЃРЅРѕРІР° 12 РѕРїРµСЂР°С†РёР№", PassedInARow(1, 1, 100) == 12);

        // Р¤7: РїРѕРІС‚РѕСЂ С‚РѕР№ Р¶Рµ РѕРїРµСЂР°С†РёРё (РѕС‚Р»РѕР¶РµРЅРЅС‹Р№ СЂРµС‚СЂР°Р№ СЃ С‚РµРј Р¶Рµ OpSeq) РЅРµ РїР»Р°С‚РёС‚ РІС‚РѕСЂРѕР№ СЂР°Р·
        ResetAll();
        Check("Р¤7 РїРµСЂРІР°СЏ РїРѕРїС‹С‚РєР° РѕРїРµСЂР°С†РёРё 77 РїСЂРѕС…РѕРґРёС‚", TrackFloodGuard.TryConsume(1, TrackOp(1500, 77L)));
        Check("Р¤7 РїРѕРІС‚РѕСЂ РѕРїРµСЂР°С†РёРё 77 РїСЂРѕС…РѕРґРёС‚ РїСЂРё РїСѓСЃС‚РѕРј РІРµРґСЂРµ", TrackFloodGuard.TryConsume(1, TrackOp(1500, 77L)));
        Check("Р¤7 РґСЂСѓРіР°СЏ РѕРїРµСЂР°С†РёСЏ РїСЂРё РїСѓСЃС‚РѕРј РІРµРґСЂРµ вЂ” РѕС‚РєР°Р·", !TrackFloodGuard.TryConsume(1, TrackOp(1500, 78L)));
        Check("Р¤7 РѕС‚РєР»РѕРЅС‘РЅРЅР°СЏ РѕРїРµСЂР°С†РёСЏ 78 РЅРµ СЃС‡РёС‚Р°РµС‚СЃСЏ РѕРїР»Р°С‡РµРЅРЅРѕР№", !TrackFloodGuard.TryConsume(1, TrackOp(1500, 78L)));

        // Р¤8: РїР°РјСЏС‚СЊ РѕРїР»Р°С‡РµРЅРЅС‹С… РѕРїРµСЂР°С†РёР№ РѕРіСЂР°РЅРёС‡РµРЅР° 64 РїРѕСЃР»РµРґРЅРёРјРё
        ResetAll();
        for (long seq = 1; seq <= 65; seq++)
        {
            _now += 10f;
            TrackFloodGuard.TryConsume(1, TrackOp(1, seq));
        }
        _now += 10f;
        PassedInARow(1, 1, 100);
        Check("Р¤8 РѕРїРµСЂР°С†РёСЏ 65 (СЃРІРµР¶Р°СЏ) РїРѕРјРЅРёС‚СЃСЏ РєР°Рє РѕРїР»Р°С‡РµРЅРЅР°СЏ", TrackFloodGuard.TryConsume(1, TrackOp(1, 65L)));
        Check("Р¤8 РѕРїРµСЂР°С†РёСЏ 1 (РІС‹С‚РµСЃРЅРµРЅР°) РїР»Р°С‚РёС‚ Р·Р°РЅРѕРІРѕ вЂ” РѕС‚РєР°Р· РїСЂРё РїСѓСЃС‚РѕРј РІРµРґСЂРµ", !TrackFloodGuard.TryConsume(1, TrackOp(1, 1L)));

        // Р¤9: Сѓ РєР°Р¶РґРѕРіРѕ РёРіСЂРѕРєР° СЃРІРѕС‘ РІРµРґСЂРѕ
        ResetAll();
        PassedInARow(1, 1, 100);
        Check("Р¤9 РёСЃС‡РµСЂРїР°РЅРЅС‹Р№ Р»РёРјРёС‚ РёРіСЂРѕРєР° 1 РЅРµ С‚СЂРѕРіР°РµС‚ РёРіСЂРѕРєР° 2", PassedInARow(2, 1, 100) == 40);

        // Р¤10: РІРµРґСЂРѕ РїСЂРёРІСЏР·Р°РЅРѕ Рє Р»РёС‡РЅРѕСЃС‚Рё, Р° РЅРµ Рє СЃРѕРµРґРёРЅРµРЅРёСЋ вЂ” РїРµСЂРµРїРѕРґРєР»СЋС‡РµРЅРёРµ РµРіРѕ РЅРµ РѕР±РЅСѓР»СЏРµС‚
        ResetAll();
        PlayerRegistry.HostAddPeer(1, 1, "Alice", "#ffffff", "guid-alice");
        PassedInARow(1, 1, 100);
        PlayerRegistry.HostAddPeer(5, 2, "Alice", "#ffffff", "guid-alice");
        Check("Р¤10 С‚РѕС‚ Р¶Рµ РёРіСЂРѕРє РїРѕРґ РЅРѕРІС‹Рј РЅРѕРјРµСЂРѕРј СЃРѕРµРґРёРЅРµРЅРёСЏ РѕСЃС‚Р°С‘С‚СЃСЏ Р±РµР· Р·Р°РїР°СЃР°", PassedInARow(5, 1, 50) == 0);
        PlayerRegistry.HostAddPeer(6, 3, "Bob", "#ffffff", "guid-bob");
        Check("Р¤10 РґСЂСѓРіРѕР№ РёРіСЂРѕРє РїРѕР»СѓС‡Р°РµС‚ РїРѕР»РЅС‹Р№ Р·Р°РїР°СЃ", PassedInARow(6, 1, 100) == 40);

        // Р¤11: Steam-РёРґРµРЅС‚РёС„РёРєР°С‚РѕСЂ РІР°Р¶РЅРµРµ Р·Р°СЏРІР»РµРЅРЅРѕРіРѕ РєР»РёРµРЅС‚РѕРј guid
        ResetAll();
        PlayerRegistry.HostAddPeer(1, 1, "Alice", "#ffffff", "guid-one");
        NetSession.PeerSteamIds[1] = 76561198000000001uL;
        PassedInARow(1, 1, 100);
        PlayerRegistry.HostAddPeer(2, 2, "Alice", "#ffffff", "guid-two");
        NetSession.PeerSteamIds[2] = 76561198000000001uL;
        Check("Р¤11 СЃРјРµРЅР° guid РїСЂРё С‚РѕРј Р¶Рµ Steam-Р°РєРєР°СѓРЅС‚Рµ РЅРµ РґР°С‘С‚ РЅРѕРІРѕРµ РІРµРґСЂРѕ", PassedInARow(2, 1, 50) == 0);

        // Р¤12: РЅР°СЃС‚СЂРѕР№РєР° С…РѕСЃС‚Р° РІС‹РєР»СЋС‡Р°РµС‚ Р·Р°С‰РёС‚Сѓ С†РµР»РёРєРѕРј
        ResetAll();
        MpSettings.Data.HostTrackFloodGuard = false;
        Check("Р¤12 СЃ РІС‹РєР»СЋС‡РµРЅРЅРѕР№ Р·Р°С‰РёС‚РѕР№ РїСЂРѕС…РѕРґСЏС‚ РІСЃРµ 100 РѕРїРµСЂР°С†РёР№", PassedInARow(1, 1500, 100) == 100);
        MpSettings.Data.HostTrackFloodGuard = true;
        Check("Р¤12 РІРєР»СЋС‡РµРЅРёРµ РІРѕР·РІСЂР°С‰Р°РµС‚ Р»РёРјРёС‚", PassedInARow(1, 1, 100) == 40);

        // Р¤13: СЃР±СЂРѕСЃ РјРµР¶РґСѓ СЃРµСЃСЃРёСЏРјРё Рё РїСѓСЃС‚РѕРµ СЃРѕРѕР±С‰РµРЅРёРµ
        PassedInARow(1, 1, 100);
        TrackFloodGuard.Reset();
        Check("Р¤13 Reset РІРѕР·РІСЂР°С‰Р°РµС‚ РїРѕР»РЅС‹Р№ Р·Р°РїР°СЃ", PassedInARow(1, 1, 100) == 40);
        Check("Р¤13 РїСѓСЃС‚РѕРµ СЃРѕРѕР±С‰РµРЅРёРµ РЅРµ РѕС‚РєР»РѕРЅСЏРµС‚СЃСЏ Рё РЅРµ РїР°РґР°РµС‚", TrackFloodGuard.TryConsume(1, null));
    }

    private static void RequestThrottle()
    {
        Console.WriteLine("-- HostRequestThrottle --");
        Check("ghost: the end of a building preview passes right after its last update, both stay limited",
            HostRequestThrottle.Allow(777, HostRequestThrottle.BuildGhost, 0.05f) && HostRequestThrottle.Allow(777, HostRequestThrottle.BuildGhostEnd, 0.05f)
            && !HostRequestThrottle.Allow(777, HostRequestThrottle.BuildGhost, 0.05f) && !HostRequestThrottle.Allow(777, HostRequestThrottle.BuildGhostEnd, 0.05f));

        // Рў1: РїРµСЂРІС‹Р№ Р·Р°РїСЂРѕСЃ РїСЂРѕС…РѕРґРёС‚, СЃР»РµРґСѓСЋС‰РёР№ СЂР°РЅСЊС€Рµ РёРЅС‚РµСЂРІР°Р»Р° вЂ” РЅРµС‚, РїРѕСЃР»Рµ вЂ” РґР°
        ResetAll();
        Check("Рў1 РїРµСЂРІС‹Р№ Р·Р°РїСЂРѕСЃ РїСЂРѕС…РѕРґРёС‚", HostRequestThrottle.Allow(1, HostRequestThrottle.StatsFull, 10f));
        _now += 9.9f;
        Check("Рў1 С‡РµСЂРµР· 9.9 СЃ РїСЂРё РёРЅС‚РµСЂРІР°Р»Рµ 10 СЃ вЂ” РѕС‚Р±СЂРѕС€РµРЅ", !HostRequestThrottle.Allow(1, HostRequestThrottle.StatsFull, 10f));
        _now += 0.2f;
        Check("Рў1 С‡РµСЂРµР· 10.1 СЃ вЂ” РїСЂРѕС…РѕРґРёС‚", HostRequestThrottle.Allow(1, HostRequestThrottle.StatsFull, 10f));

        // Рў2: РѕС‚Р±СЂРѕС€РµРЅРЅС‹Рµ Р·Р°РїСЂРѕСЃС‹ РЅРµ РїСЂРѕРґР»РµРІР°СЋС‚ РѕРєРЅРѕ вЂ” РёРЅР°С‡Рµ С‡Р°СЃС‚С‹Рµ СЂРµС‚СЂР°Рё РєР»РёРµРЅС‚Р° Р±Р»РѕРєРёСЂРѕРІР°Р»Рё Р±С‹ РµРіРѕ РЅР°РІСЃРµРіРґР°
        ResetAll();
        HostRequestThrottle.Allow(1, HostRequestThrottle.Conveyor, 10f);
        bool anyRetryPassed = false;
        for (int i = 0; i < 19; i++)
        {
            _now += 0.5f;
            anyRetryPassed |= HostRequestThrottle.Allow(1, HostRequestThrottle.Conveyor, 10f);
        }
        Check("Рў2 РІСЃРµ 19 СЂРµС‚СЂР°РµРІ РІРЅСѓС‚СЂРё РѕРєРЅР° РѕС‚Р±СЂРѕС€РµРЅС‹", !anyRetryPassed);
        _now += 0.6f;
        Check("Рў2 С‡РµСЂРµР· 10.1 СЃ РїРѕСЃР»Рµ РїРµСЂРІРѕРіРѕ Р·Р°РїСЂРѕСЃ РїСЂРѕС…РѕРґРёС‚, С…РѕС‚СЏ РїРѕСЃР»РµРґРЅРёР№ СЂРµС‚СЂР°Р№ Р±С‹Р» 0.6 СЃ РЅР°Р·Р°Рґ", HostRequestThrottle.Allow(1, HostRequestThrottle.Conveyor, 10f));

        // Рў3: РІРёРґС‹ Р·Р°РїСЂРѕСЃРѕРІ Рё РїРёСЂС‹ РЅРµР·Р°РІРёСЃРёРјС‹
        ResetAll();
        HostRequestThrottle.Allow(1, HostRequestThrottle.StatsFull, 10f);
        Check("Рў3 РґСЂСѓРіРѕР№ РІРёРґ Р·Р°РїСЂРѕСЃР° С‚РѕРіРѕ Р¶Рµ РїРёСЂР° РїСЂРѕС…РѕРґРёС‚", HostRequestThrottle.Allow(1, HostRequestThrottle.VehicleFleet, 10f));
        Check("Рў3 С‚РѕС‚ Р¶Рµ РІРёРґ РѕС‚ РґСЂСѓРіРѕРіРѕ РїРёСЂР° РїСЂРѕС…РѕРґРёС‚", HostRequestThrottle.Allow(2, HostRequestThrottle.StatsFull, 10f));
        Check("Рў3 РёСЃС…РѕРґРЅС‹Р№ РїРёСЂ Рё РІРёРґ РІСЃС‘ РµС‰С‘ Р·Р°РєСЂС‹С‚С‹", !HostRequestThrottle.Allow(1, HostRequestThrottle.StatsFull, 10f));

        // Рў4: РєР»СЋС‡Рё РїРёСЂР° Рё РІРёРґР° РЅРµ СЃРєР»РµРёРІР°СЋС‚СЃСЏ (РїРёСЂ 1 РІРёРґ 9 в‰  РїРёСЂ 0x109 РІРёРґ 0 Рё С‚.Рї.)
        ResetAll();
        HostRequestThrottle.Allow(1, HostRequestThrottle.Rejoin, 10f);
        Check("Рў4 РїРёСЂ 256 РЅРµ РґРµР»РёС‚ РѕРєРЅРѕ СЃ РїРёСЂРѕРј 1", HostRequestThrottle.Allow(256, HostRequestThrottle.Rejoin, 10f));
        Check("Рў4 РїРёСЂ 265 РІРёРґ 0 РЅРµ РґРµР»РёС‚ РѕРєРЅРѕ СЃ РїРёСЂРѕРј 1 РІРёРґ 9", HostRequestThrottle.Allow(265, 0, 10f));

        // Рў5: СЃР°Рј С…РѕСЃС‚ (peerKey 0) РЅРµ РѕРіСЂР°РЅРёС‡РёРІР°РµС‚СЃСЏ
        ResetAll();
        bool hostAlwaysAllowed = true;
        for (int i = 0; i < 5; i++)
        {
            hostAlwaysAllowed &= HostRequestThrottle.Allow(0, HostRequestThrottle.StatsFull, 10f);
        }
        Check("Рў5 Р·Р°РїСЂРѕСЃС‹ СЃР°РјРѕРіРѕ С…РѕСЃС‚Р° РїСЂРѕС…РѕРґСЏС‚ Р±РµР· РёРЅС‚РµСЂРІР°Р»Р°", hostAlwaysAllowed);

        // Рў6: РёРЅС‚РµСЂРІР°Р» Р·Р°РґР°С‘С‚СЃСЏ РІС‹Р·РѕРІРѕРј вЂ” РєРѕСЂРѕС‚РєРёР№ РґР»СЏ РѕРґРЅРѕР№ РјР°С€РёРЅС‹, РґР»РёРЅРЅС‹Р№ РґР»СЏ РІСЃРµС…
        ResetAll();
        HostRequestThrottle.Allow(1, HostRequestThrottle.Production, 10f);
        _now += 2f;
        Check("Рў6 С‚РѕС‚ Р¶Рµ РІРёРґ СЃ РёРЅС‚РµСЂРІР°Р»РѕРј 1 СЃ РїСЂРѕС…РѕРґРёС‚ С‡РµСЂРµР· 2 СЃ", HostRequestThrottle.Allow(1, HostRequestThrottle.Production, 1f));

        // Рў7: СЃР±СЂРѕСЃ РјРµР¶РґСѓ СЃРµСЃСЃРёСЏРјРё
        ResetAll();
        HostRequestThrottle.Allow(1, HostRequestThrottle.StatsFull, 10f);
        HostRequestThrottle.Reset();
        Check("Рў7 Reset РѕС‚РєСЂС‹РІР°РµС‚ РѕРєРЅРѕ", HostRequestThrottle.Allow(1, HostRequestThrottle.StatsFull, 10f));
    }

    private static void RepeatedHello()
    {
        Console.WriteLine("-- РїРѕРІС‚РѕСЂРЅС‹Р№ Hello --");
        var hello = new NetMessage { Type = MsgType.Hello, JoinNonce = "nonce-1" };

        // РҐ1: РїРµСЂРІС‹Р№ Hello СЃРѕРµРґРёРЅРµРЅРёСЏ вЂ” РѕР±С‹С‡РЅС‹Р№ РІС…РѕРґ
        ResetAll();
        Check("РҐ1 Hello РѕС‚ РЅРµРёР·РІРµСЃС‚РЅРѕРіРѕ СЃРѕРµРґРёРЅРµРЅРёСЏ РЅРµ СЃС‡РёС‚Р°РµС‚СЃСЏ РїРѕРІС‚РѕСЂРѕРј", !AdmissionMessages.IsRepeatedHello(hello, 1, applyRateLimit: true));

        // РҐ2: С‚РѕС‚ Р¶Рµ nonce РїРѕ С‚РѕРјСѓ Р¶Рµ СЃРѕРµРґРёРЅРµРЅРёСЋ вЂ” РґСѓР±Р»СЊ, РІС…РѕРґ РЅРµ РїРµСЂРµР·Р°РїСѓСЃРєР°РµС‚СЃСЏ
        ResetAll();
        HostPeerRegistry.Open(1, "Alice", "nonce-1");
        Check("РҐ2 С‚РѕС‚ Р¶Рµ nonce вЂ” РґСѓР±Р»СЊ (РІ РёРіСЂРµ)", AdmissionMessages.IsRepeatedHello(hello, 1, applyRateLimit: true));
        Check("РҐ2 С‚РѕС‚ Р¶Рµ nonce вЂ” РґСѓР±Р»СЊ (РІРѕ РІСЂРµРјСЏ РІС…РѕРґР°)", AdmissionMessages.IsRepeatedHello(hello, 1, applyRateLimit: false));
        Check("РҐ2 РґСѓР±Р»СЊ РЅРµ С‚СЂР°С‚РёС‚ РѕРєРЅРѕ СЂРµРґР¶РѕР№РЅР°", HostRequestThrottle.Allow(1, HostRequestThrottle.Rejoin, 10f));

        // РҐ3: РїСѓСЃС‚РѕР№ nonce Рё РѕС‚СЃСѓС‚СЃС‚РІСѓСЋС‰РёР№ вЂ” РѕРґРЅРѕ Рё С‚Рѕ Р¶Рµ
        ResetAll();
        HostPeerRegistry.Open(1, "Alice", null);
        Check("РҐ3 Hello Р±РµР· nonce Рє Р·Р°РїРёСЃРё Р±РµР· nonce вЂ” РґСѓР±Р»СЊ", AdmissionMessages.IsRepeatedHello(new NetMessage { Type = MsgType.Hello, JoinNonce = "" }, 1, applyRateLimit: true));

        // РҐ4: РЅРѕРІС‹Р№ nonce вЂ” Р·Р°РєРѕРЅРЅС‹Р№ СЂРµРґР¶РѕР№РЅ, РЅРѕ РЅРµ С‡Р°С‰Рµ СЂР°Р·Р° РІ 10 СЃ
        ResetAll();
        HostPeerRegistry.Open(1, "Alice", "nonce-1");
        Check("РҐ4 РїРµСЂРІС‹Р№ СЂРµРґР¶РѕР№РЅ СЃ РЅРѕРІС‹Рј nonce РїСЂРѕС…РѕРґРёС‚", !AdmissionMessages.IsRepeatedHello(new NetMessage { Type = MsgType.Hello, JoinNonce = "nonce-2" }, 1, applyRateLimit: true));
        _now += 5f;
        Check("РҐ4 РІС‚РѕСЂРѕР№ СЂРµРґР¶РѕР№РЅ С‡РµСЂРµР· 5 СЃ РѕС‚РєР»РѕРЅСЏРµС‚СЃСЏ", AdmissionMessages.IsRepeatedHello(new NetMessage { Type = MsgType.Hello, JoinNonce = "nonce-3" }, 1, applyRateLimit: true));
        _now += 5.1f;
        Check("РҐ4 СЂРµРґР¶РѕР№РЅ С‡РµСЂРµР· 10 СЃ РїРѕСЃР»Рµ РїРµСЂРІРѕРіРѕ РїСЂРѕС…РѕРґРёС‚", !AdmissionMessages.IsRepeatedHello(new NetMessage { Type = MsgType.Hello, JoinNonce = "nonce-4" }, 1, applyRateLimit: true));

        // РҐ5: Р»РёРјРёС‚ СЂРµРґР¶РѕР№РЅР° Сѓ РєР°Р¶РґРѕРіРѕ СЃРѕРµРґРёРЅРµРЅРёСЏ СЃРІРѕР№
        HostPeerRegistry.Open(2, "Bob", "nonce-b1");
        Check("РҐ5 СЂРµРґР¶РѕР№РЅ РґСЂСѓРіРѕРіРѕ РёРіСЂРѕРєР° РЅРµ Р·Р°РґРµС‚ Р»РёРјРёС‚РѕРј РїРµСЂРІРѕРіРѕ", !AdmissionMessages.IsRepeatedHello(new NetMessage { Type = MsgType.Hello, JoinNonce = "nonce-b2" }, 2, applyRateLimit: true));

        // РҐ6: РїСѓС‚СЊ Р±РµР· Р»РёРјРёС‚Р° (РІС…РѕРґ С‡РµСЂРµР· SaveSync) РЅРµ РѕРіСЂР°РЅРёС‡РёРІР°РµС‚ С‡Р°СЃС‚РѕС‚Сѓ, РЅРѕ РґСѓР±Р»СЊ РІСЃС‘ СЂР°РІРЅРѕ Р»РѕРІРёС‚
        ResetAll();
        HostPeerRegistry.Open(1, "Alice", "nonce-1");
        bool allPassed = true;
        for (int i = 2; i < 6; i++)
        {
            allPassed &= !AdmissionMessages.IsRepeatedHello(new NetMessage { Type = MsgType.Hello, JoinNonce = "nonce-" + i }, 1, applyRateLimit: false);
        }
        Check("РҐ6 Р±РµР· Р»РёРјРёС‚Р° РЅРѕРІС‹Рµ nonce РїСЂРѕС…РѕРґСЏС‚ РїРѕРґСЂСЏРґ", allPassed);
    }

    // Р¦РµР»РµРІР°СЏ РІС‹СЃРѕС‚Р° РІС‹СЂР°РІРЅРёРІР°РЅРёСЏ РїСЂРёС…РѕРґРёС‚ РёР· СЃРµС‚Рё С‚СЂРѕР№РєРѕР№ x, h, z: Р·Р° РїСЂРµРґРµР»Р°РјРё РёРіСЂС‹ РѕРЅР°
    // РЅРµ РїСЂРѕРІРµСЂСЏР»Р°СЃСЊ, Рё СЂР°СЃС‡С‘С‚ С†РµРЅС‹ С€С‘Р» С†РёРєР»РѕРј РґРѕ РЅРµС‘ вЂ” РјРёР»Р»РёР°СЂРґС‹ РёС‚РµСЂР°С†РёР№ РІ РіР»Р°РІРЅРѕРј РїРѕС‚РѕРєРµ
    private static void FlattenHeights()
    {
        Console.WriteLine("-- РІС‹СЃРѕС‚Р° РІС‹СЂР°РІРЅРёРІР°РЅРёСЏ --");
        Check("Р’1 РІС‹СЃРѕС‚С‹ РІ РїСЂРµРґРµР»Р°С… РёРіСЂС‹ РїСЂРѕС…РѕРґСЏС‚", BuildCapture.FlattenHeightsInRange(new[] { 10, -64, 20, 11, 0, 21, 12, 64, 22 }));
        Check("Р’2 РІС‹СЃРѕС‚Р° int.MaxValue РЅР°Рґ РґРёР°РїР°Р·РѕРЅРѕРј РѕС‚РєР»РѕРЅРµРЅР°", !BuildCapture.FlattenHeightsInRange(new[] { 10, 0, 20, 11, int.MaxValue, 21 }));
        Check("Р’3 РІС‹СЃРѕС‚Р° int.MinValue РѕС‚РєР»РѕРЅРµРЅР°", !BuildCapture.FlattenHeightsInRange(new[] { 10, int.MinValue, 20 }));
        Check("Р’4 РІС‹СЃРѕС‚Р° РЅР° РµРґРёРЅРёС†Сѓ РІС‹С€Рµ РґРёР°РїР°Р·РѕРЅР° РѕС‚РєР»РѕРЅРµРЅР°", !BuildCapture.FlattenHeightsInRange(new[] { 10, 65, 20 }));
        Check("Р’5 РІС‹СЃРѕС‚Р° РЅР° РµРґРёРЅРёС†Сѓ РЅРёР¶Рµ РґРёР°РїР°Р·РѕРЅР° РѕС‚РєР»РѕРЅРµРЅР°", !BuildCapture.FlattenHeightsInRange(new[] { 10, -65, 20 }));
        Check("Р’6 РїСѓСЃС‚РѕР№ СЃРїРёСЃРѕРє РїСЂРѕС…РѕРґРёС‚", BuildCapture.FlattenHeightsInRange(new int[0]));
    }

    // РљРѕРјР°РЅРґС‹ СЃ РјР°СЃСЃРёРІР°РјРё СЃСЃС‹Р»РѕРє: РґР»РёРЅСѓ РјР°СЃСЃРёРІР° Р·Р°РґР°С‘С‚ РѕС‚РїСЂР°РІРёС‚РµР»СЊ, Р° РєР°Р¶РґР°СЏ СЃСЃС‹Р»РєР° вЂ”
    // СЂР°Р±РѕС‚Р° С…РѕСЃС‚Р° Рё Р·Р°РїРёСЃСЊ РІ Р¶СѓСЂРЅР°Р»Рµ. Р—Р° РїРѕС‚РѕР»РєРѕРј РєРѕРјР°РЅРґСѓ РѕС‚РІРµСЂРіР°СЋС‚ РІРѕСЂРѕС‚Р° С…РѕСЃС‚Р°
    private static void PayloadCaps()
    {
        Console.WriteLine("-- РїРѕС‚РѕР»РєРё РјР°СЃСЃРёРІРѕРІ РєРѕРјР°РЅРґС‹ --");
        int wires = CommandPayloadLimits.MaxWirePairsPerCommand;
        int flips = CommandPayloadLimits.MaxFlipStatesPerIntent;
        int routeTasks = CommandPayloadLimits.MaxRouteTasksPerIntent;
        var wiresAtCap = new NetMessage { Type = MsgType.WireSyncMsg, WireA = new BuildingRefDto[wires], WireB = new BuildingRefDto[wires] };
        Check("Рљ1 РїСЂРѕРІРѕРґР° РІ РїСЂРµРґРµР»Р°С… РїРѕС‚РѕР»РєР° РїСЂРѕС…РѕРґСЏС‚", !CommandPayloadLimits.ReferencePayloadOverCap(wiresAtCap));
        Check("Рљ2 РїРµСЂРІС‹Р№ РјР°СЃСЃРёРІ РїСЂРѕРІРѕРґРѕРІ РЅР°Рґ РїРѕС‚РѕР»РєРѕРј РѕС‚РєР»РѕРЅС‘РЅ", CommandPayloadLimits.ReferencePayloadOverCap(
            new NetMessage { Type = MsgType.WireSyncMsg, WireA = new BuildingRefDto[wires + 1], WireB = new BuildingRefDto[wires] }));
        Check("Рљ3 РІС‚РѕСЂРѕР№ РјР°СЃСЃРёРІ РїСЂРѕРІРѕРґРѕРІ РЅР°Рґ РїРѕС‚РѕР»РєРѕРј РѕС‚РєР»РѕРЅС‘РЅ", CommandPayloadLimits.ReferencePayloadOverCap(
            new NetMessage { Type = MsgType.WireSyncMsg, WireA = new BuildingRefDto[wires], WireB = new BuildingRefDto[wires + 1] }));
        Check("Рљ4 СЂР°Р·РІРѕСЂРѕС‚ РєРѕРЅРІРµР№РµСЂРѕРІ РІ РїСЂРµРґРµР»Р°С… РїРѕС‚РѕР»РєР° РїСЂРѕС…РѕРґРёС‚", !CommandPayloadLimits.ReferencePayloadOverCap(
            new NetMessage { Type = MsgType.ConveyorFlipIntent, FlipStates = new FlipStateDto[flips] }));
        Check("Рљ5 СЂР°Р·РІРѕСЂРѕС‚ РєРѕРЅРІРµР№РµСЂРѕРІ РЅР°Рґ РїРѕС‚РѕР»РєРѕРј РѕС‚РєР»РѕРЅС‘РЅ", CommandPayloadLimits.ReferencePayloadOverCap(
            new NetMessage { Type = MsgType.ConveyorFlipIntent, FlipStates = new FlipStateDto[flips + 1] }));
        Check("Рљ6 СЃРѕРѕР±С‰РµРЅРёРµ Р±РµР· РјР°СЃСЃРёРІРѕРІ РїСЂРѕС…РѕРґРёС‚", !CommandPayloadLimits.ReferencePayloadOverCap(new NetMessage { Type = MsgType.ConveyorFlipIntent })
            && !CommandPayloadLimits.ReferencePayloadOverCap(null));
        Check("Рљ7 С‚РёРї РєРѕРјР°РЅРґС‹ Р±РµР· РїРѕС‚РѕР»РєР° СЃСЃС‹Р»РѕРє РЅРµ Р·Р°С‚СЂРѕРЅСѓС‚", !CommandPayloadLimits.ReferencePayloadOverCap(
            new NetMessage { Type = MsgType.BuildIntent, Obstacles = new BuildingRefDto[wires + 1] }));
        Check("Рљ8 Р·Р°РґР°С‡Рё СЂР°СЃРїРёСЃР°РЅРёСЏ РІ РїСЂРµРґРµР»Р°С… РїРѕС‚РѕР»РєР° РїСЂРѕС…РѕРґСЏС‚", !CommandPayloadLimits.ReferencePayloadOverCap(
            new NetMessage { Type = MsgType.RouteEditIntent, Route = new RouteDto { Tasks = new RouteTaskDto[routeTasks] } }));
        Check("Рљ9 Р·Р°РґР°С‡Рё СЂР°СЃРїРёСЃР°РЅРёСЏ РЅР°Рґ РїРѕС‚РѕР»РєРѕРј РѕС‚РєР»РѕРЅРµРЅС‹", CommandPayloadLimits.ReferencePayloadOverCap(
            new NetMessage { Type = MsgType.RouteEditIntent, Route = new RouteDto { Tasks = new RouteTaskDto[routeTasks + 1] } }));
        Check("Рљ10 РёРЅС‚РµРЅС‚ РјР°СЂС€СЂСѓС‚Р° Р±РµР· СЂР°СЃРїРёСЃР°РЅРёСЏ РїСЂРѕС…РѕРґРёС‚", !CommandPayloadLimits.ReferencePayloadOverCap(new NetMessage { Type = MsgType.RouteEditIntent }));
        int demolitionObstacles = CommandPayloadLimits.MaxObstaclesPerDemolition;
        Check("Рљ11 СЃРЅРѕСЃ РІ РїСЂРµРґРµР»Р°С… РїРѕС‚РѕР»РєР° РїСЂРѕС…РѕРґРёС‚",
            !CommandPayloadLimits.ReferencePayloadOverCap(new NetMessage { Type = MsgType.DemolishConfirmed, Obstacles = new BuildingRefDto[demolitionObstacles] }));
        Check("Рљ12 СЃРЅРѕСЃ РЅР°Рґ РїРѕС‚РѕР»РєРѕРј РѕС‚РєР»РѕРЅС‘РЅ",
            CommandPayloadLimits.ReferencePayloadOverCap(new NetMessage { Type = MsgType.DemolishConfirmed, Obstacles = new BuildingRefDto[demolitionObstacles + 1] }));
    }

    // Р РµРµСЃС‚СЂ РєРѕРјРїР°РЅРёР№, РїСЂРёС€РµРґС€РёР№ РѕР±С‰РёРј СЃРЅРёРјРєРѕРј (РЅРѕРІРѕРјСѓ РёРіСЂРѕРєСѓ РІС‹РґР°Р»Рё РєРѕРјРїР°РЅРёСЋ): Р·Р°РїРёСЃРё
    // Р·Р°РјРµРЅСЏСЋС‚СЃСЏ, СЃРІРѕСЏ РїСЂРёРІСЏР·РєР° В«РёРіСЂРѕРє вЂ” РєРѕРјРїР°РЅРёСЏВ» СЃРѕС…СЂР°РЅСЏРµС‚СЃСЏ вЂ” РІ СЂР°СЃСЃС‹Р»РєРµ РµС‘ РЅРµС‚
    private static void CompanySnapshotMerge()
    {
        Console.WriteLine("-- СЃРЅРёРјРѕРє РєРѕРјРїР°РЅРёР№ --");
        var mine = new CompanyRecord { Guid = "mine", CompanyId = 2, Name = "Mine" };
        CompanyRegistry.LoadFrom(new List<CompanyRecord> { mine },
            new List<PlayerBinding> { new PlayerBinding { PlayerGuid = "player", CompanyGuid = "mine" } }, "separate");
        string json = MpJson.Serialize(new CompanyRegistry.Snapshot
        {
            Mode = "separate",
            Companies = new List<CompanyRecord> { mine, new CompanyRecord { Guid = "new", CompanyId = 3, Name = "New" } },
            Bindings = new List<PlayerBinding>()
        });
        CompanyClient.ApplySnapshot(new NetMessage { Type = MsgType.CompanySnapshot, CompaniesJson = json });
        Check("Рќ1 Р·Р°РїРёСЃРё РѕР±С‰РµРіРѕ СЃРЅРёРјРєР° Р·Р°РјРµРЅРёР»Рё СЂРµРµСЃС‚СЂ", CompanyRegistry.ByGuid("new") != null && CompanyRegistry.Companies.Count == 2);
        Check("Рќ2 СЃРІРѕСЏ РїСЂРёРІСЏР·РєР° РїСЂРё РѕР±С‰РµРј СЃРЅРёРјРєРµ СЃРѕС…СЂР°РЅСЏРµС‚СЃСЏ",
            CompanyRegistry.BindingOf("player") != null && CompanyRegistry.BindingOf("player").CompanyGuid == "mine");
        Check("Рќ3 РїСѓСЃС‚РѕР№ СЃРЅРёРјРѕРє СЂРµРµСЃС‚СЂ РЅРµ С‚СЂРѕРіР°РµС‚", IgnoreSnapshotWithoutCompanies());
        CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
        CompanyClient.Reset();
    }

    // РљР°Р¶РґР°СЏ РєРѕРјР°РЅРґРЅР°СЏ РѕРїРµСЂР°С†РёСЏ РіРѕСЃС‚СЏ Р·Р°РєСЂС‹РІР°РµС‚СЃСЏ: Р»РёР±Рѕ СЃСЂР°Р·Сѓ РїРѕ РѕС‚РІРµС‚Сѓ С…РѕСЃС‚Р° (IsOptimisticKind),
    // Р»РёР±Рѕ СЌС…РѕРј, РєРѕС‚РѕСЂРѕРµ РіРѕСЃС‚СЊ СѓР·РЅР°С‘С‚ РєР°Рє СЃРІРѕС‘. РРЅР°С‡Рµ РѕРЅР° Р¶РґС‘С‚ С‚Р°Р№РјР°СѓС‚Р° Рё С‡РёСЃР»РёС‚СЃСЏ В«РёСЃС…РѕРґ РЅРµРёР·РІРµСЃС‚РµРЅВ».
    // РќРѕРІС‹Р№ РєРѕРјР°РЅРґРЅС‹Р№ С‚РёРї РѕР±СЏР·Р°РЅ РїРѕРїР°СЃС‚СЊ РІ РѕРґРёРЅ РёР· РґРІСѓС… СЃРїРёСЃРєРѕРІ
    private static void EveryCommandCloses()
    {
        Console.WriteLine("-- Р·Р°РєСЂС‹С‚РёРµ РєРѕРјР°РЅРґ РіРѕСЃС‚СЏ --");
        var byEcho = new HashSet<MsgType>
        {
            MsgType.TrackBuildConfirmed, MsgType.DemolishConfirmed, MsgType.VehicleSetEnabledIntent,
            MsgType.VehiclePurchaseIntent, MsgType.SignalSyncMsg, MsgType.RenameIntent
        };
        var optimistic = typeof(PendingCommands).GetMethod("IsOptimisticKind",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var open = new List<MsgType>();
        foreach (var entry in MessageClassification.Entries)
        {
            if (MessageClassification.IsCommand(entry.Key) && !byEcho.Contains(entry.Key)
                && !(bool)optimistic.Invoke(null, new object[] { entry.Key }))
            {
                open.Add(entry.Key);
            }
        }
        Check("Р—1 Сѓ РєР°Р¶РґРѕР№ РєРѕРјР°РЅРґС‹ РµСЃС‚СЊ СЃРїРѕСЃРѕР± Р·Р°РєСЂС‹С‚РёСЏ; Р±РµР· РЅРµРіРѕ: " + string.Join(", ", open), open.Count == 0);
    }

    private static bool IgnoreSnapshotWithoutCompanies()
    {
        CompanyClient.ApplySnapshot(new NetMessage { Type = MsgType.CompanySnapshot, CompaniesJson = null });
        return CompanyRegistry.Companies.Count == 2;
    }
}
