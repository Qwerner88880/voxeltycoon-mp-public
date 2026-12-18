using System;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json;
using VoxelTycoonMP.Net;

namespace PatchTest;

// РљРѕРјРїР°РєС‚РЅР°СЏ СЃРµСЂРёР°Р»РёР·Р°С†РёСЏ MpJson: РїРѕР»Рµ РѕРїСѓСЃРєР°РµС‚СЃСЏ, С‚РѕР»СЊРєРѕ РµСЃР»Рё СЃРѕРІРїР°РґР°РµС‚ СЃ РёРЅРёС†РёР°Р»РёР·Р°С‚РѕСЂРѕРј
// СЃРІРѕРµРіРѕ РєР»Р°СЃСЃР°. РџСЂРѕРІРµСЂСЏРµРј РєСЂСѓРіРѕРІРѕР№ РїСЂРѕС…РѕРґ РґР»СЏ РљРђР–Р”РћР“Рћ РїРѕР»СЏ-Р·РЅР°С‡РµРЅРёСЏ NetMessage РІ РґРІСѓС…
// РѕРїР°СЃРЅС‹С… СЃРѕСЃС‚РѕСЏРЅРёСЏС… (== РёРЅРёС†РёР°Р»РёР·Р°С‚РѕСЂСѓ, == default(T)) Рё РІС‹Р±РѕСЂРѕС‡РЅС‹С… DTO.
internal static class JsonCompactTests
{
    private static int _failures;

    public static int Run()
    {
        RoundTripEveryValueField();
        CriticalCases();
        TypeAlwaysPresent();
        SizeReport();
        Console.WriteLine(_failures == 0 ? "JSON COMPACT: ALL OK" : ("JSON COMPACT: FAILURES " + _failures));
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            _failures++;
            Console.WriteLine("FAIL: " + what);
        }
    }

    private static void RoundTripEveryValueField()
    {
        NetMessage fresh = new NetMessage();
        int tested = 0;
        foreach (FieldInfo f in typeof(NetMessage).GetFields(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!f.FieldType.IsValueType)
            {
                continue;
            }
            object initial = f.GetValue(fresh);
            object zero = Activator.CreateInstance(Nullable.GetUnderlyingType(f.FieldType) ?? f.FieldType);
            foreach (object v in new[] { initial, zero, Sample(f.FieldType) })
            {
                if (v == null && Nullable.GetUnderlyingType(f.FieldType) == null)
                {
                    continue;
                }
                NetMessage m = new NetMessage();
                f.SetValue(m, v);
                string json = MpJson.Serialize(m);
                NetMessage back = MpJson.Deserialize<NetMessage>(json);
                object got = f.GetValue(back);
                Check(Equals(got, v), "NetMessage." + f.Name + " sent=" + (v ?? "null") + " got=" + (got ?? "null") + " json=" + json);
                // Рё С‡СѓР¶РёРј РґРµСЃРµСЂРёР°Р»РёР·Р°С‚РѕСЂРѕРј Р±РµР· РЅР°С€РёС… РЅР°СЃС‚СЂРѕРµРє (РЅРµРєРѕС‚РѕСЂС‹Рµ РїСѓС‚Рё С‚Р°Рє С‡РёС‚Р°СЋС‚)
                NetMessage back2 = JsonConvert.DeserializeObject<NetMessage>(json);
                Check(Equals(f.GetValue(back2), v), "NetMessage." + f.Name + " via plain JsonConvert");
                tested++;
            }
        }
        Console.WriteLine("round-trips: " + tested);
    }

    private static object Sample(Type t)
    {
        Type u = Nullable.GetUnderlyingType(t) ?? t;
        if (u == typeof(bool)) return true;
        if (u == typeof(int)) return 12345;
        if (u == typeof(long)) return 9876543210L;
        if (u == typeof(float)) return 3.5f;
        if (u == typeof(double)) return 2.25;
        if (u == typeof(byte)) return (byte)7;
        if (u == typeof(short)) return (short)77;
        if (u == typeof(ulong)) return 76561198000000017UL;
        if (u == typeof(uint)) return 42u;
        if (u.IsEnum)
        {
            Array values = Enum.GetValues(u);
            return values.GetValue(values.Length - 1);
        }
        return Activator.CreateInstance(u);
    }

    private static void CriticalCases()
    {
        NetMessage m = new NetMessage
        {
            Type = MsgType.PermissionSync,
            PermBuildings = false,
            PermTracks = false,
            PermDemolish = false,
            PermVehicles = false,
            PermTerrain = false,
            LoanCount = 0
        };
        NetMessage back = MpJson.Deserialize<NetMessage>(MpJson.Serialize(m));
        Check(!back.PermBuildings && !back.PermTracks && !back.PermDemolish && !back.PermVehicles && !back.PermTerrain, "revoked permissions survive");
        Check(back.LoanCount == 0, "LoanCount 0 survives (initializer -1)");

        BuildingExtraDto extra = new BuildingExtraDto { CityId = 0 };
        BuildingExtraDto extraBack = MpJson.Deserialize<BuildingExtraDto>(MpJson.Serialize(extra));
        Check(extraBack.CityId == 0, "BuildingExtraDto zero CityId survives (initializer -1)");
        BuildingExtraDto extraDefault = MpJson.Deserialize<BuildingExtraDto>(MpJson.Serialize(new BuildingExtraDto()));
        Check(extraDefault.CityId == -1, "BuildingExtraDto initializers survive");

        VehicleTaskStateDto task = new VehicleTaskStateDto { SubTaskIndex = 0, SubTaskState = 0 };
        VehicleTaskStateDto taskBack = MpJson.Deserialize<VehicleTaskStateDto>(MpJson.Serialize(task));
        Check(taskBack.SubTaskIndex == 0 && taskBack.SubTaskState == 0, "VehicleTaskStateDto zero survives (initializer -1)");

        VoxelTycoonMP.RemovalFlow.ReportView report = new VoxelTycoonMP.RemovalFlow.ReportView { IsComplete = false };
        VoxelTycoonMP.RemovalFlow.ReportView reportBack = MpJson.Deserialize<VoxelTycoonMP.RemovalFlow.ReportView>(MpJson.Serialize(report));
        Check(!reportBack.IsComplete, "ReportView.IsComplete=false survives (initializer true)");
    }

    private static void TypeAlwaysPresent()
    {
        NetMessage hello = new NetMessage { Type = (MsgType)0 };
        string json = MpJson.Serialize(hello);
        Check(json.Contains("\"Type\":0"), "Type=0 is written: " + json);
        // С‚РёРї РґРѕСЃС‚Р°СЋС‚ РёР· С‚РµРєСЃС‚Р° РїРѕРёСЃРєРѕРј РџР•Р Р’РћР“Рћ "Type": вЂ” РїРѕР»Рµ РѕР±СЏР·Р°РЅРѕ РёРґС‚Рё РїРµСЂРІС‹Рј РІ NetMessage
        Check(MpJson.Serialize(new NetMessage { Type = MsgType.BuildConfirmed, Extra = new BuildingExtraDto(), X = 5 }).StartsWith("{\"Type\":"), "Type is the first JSON property");
        NetMessage cam = new NetMessage { Type = MsgType.CameraPosition, ActionX = 10f };
        Check(NetSession.ExtractTypePublic(MpJson.Serialize(cam)) == MsgType.CameraPosition, "ExtractType on compact json");
    }

    private static void SizeReport()
    {
        JsonSerializerSettings legacy = new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore,
            DefaultValueHandling = DefaultValueHandling.Include
        };
        NetMessage cam = new NetMessage { Type = MsgType.CameraPosition, ActionX = 120.5f, ActionY = 3f, ActionZ = 88.25f, CameraDistance = 60f, ActorPlayerId = 2, JoinAttemptId = "a1b2c3d4" };
        NetMessage time = new NetMessage { Type = MsgType.TimeSync, TimeScale = 1, WorldTime = 12345.5 };
        foreach (KeyValuePair<string, NetMessage> kv in new Dictionary<string, NetMessage> { { "CameraPosition", cam }, { "TimeSync", time } })
        {
            int before = JsonConvert.SerializeObject(kv.Value, Formatting.None, legacy).Length;
            int after = MpJson.Serialize(kv.Value).Length;
            Console.WriteLine(kv.Key + ": " + before + " -> " + after + " chars");
        }
    }
}
