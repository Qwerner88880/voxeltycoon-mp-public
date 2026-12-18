using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// F031 (аудит v2): GUID личности — единственный креденшал привязки компании/авторства.
// Раньше хост рассылал его всем в PlayersSync, и скопировавший чужой GUID гость получал
// компанию жертвы. Здесь проверяется поведение провода и разрешения заявок личности:
//  A) PlayersSync: чужие GUID (и GUID хоста) не покидают хост, свой — настоящий,
//     сведение ростер↔авторство идёт одним стабильным wire-ключом;
//  B) AuthorshipSync: AuthorGuid на проводе переведён теми же ключами, надгробия не ломаются;
//  C) заявки личности: закреплённый за SteamId GUID не выдаётся постороннему ни в живой
//     сессии, ни после рестарта хоста (персистентность MpMeta), владелец получает свой;
//  D) мета мира: схема 3 читает старые файлы без поля Identities.
// На дереве ДО фикса набор красный: HostToMessage/ResolvedIdentityGuid имели другие
// сигнатуры, а поведение отдавало чужой GUID заявителю и всем клиентам.
internal static class IdentityWireTests
{
    private static int _failures;

    public static int Run()
    {
        string hostGuid = MpSettings.IdentityGuid;
        string aliceGuid = NewGuid();
        string bobGuid = NewGuid();
        string victimGuid = NewGuid();
        const ulong victimSteamId = 777UL;

        PlayerRegistry.Clear();
        SteamIdentityRegistry.Clear();
        OperationStreams.OnWorldStarted();

        // ── A. PlayersSync: чужие GUID не покидают хост ─────────────────────────
        PlayerRegistry.HostAddPeer(11, 1, "Alice", null, aliceGuid);
        PlayerRegistry.HostAddPeer(22, 2, "Bob", null, bobGuid);

        NetMessage forAlice = PlayerRegistry.HostToMessage(11);
        Check(Contains(forAlice.PlayerIdentityGuids, aliceGuid), "A: своя запись несёт настоящий GUID получателя");
        Check(!Contains(forAlice.PlayerIdentityGuids, bobGuid), "A: чужой GUID (Bob) не покидает хост в PlayersSync");
        Check(!Contains(forAlice.PlayerIdentityGuids, hostGuid), "A: GUID хоста не покидает хост в PlayersSync");
        string bobWireKey = KeyOfPlayer(forAlice, 2);
        Check(PlayerRegistry.IsWireKeyShape(bobWireKey), "A: чужая запись несёт публичный wire-ключ (w+32hex)");
        Check(Contains(forAlice.PlayerIdentityGuids, PlayerRegistry.WireKeyOf(bobGuid)), "A: wire-ключ FOREIGN-записи выдаётся WireKeyOf");

        NetMessage forBob = PlayerRegistry.HostToMessage(22);
        Check(Contains(forBob.PlayerIdentityGuids, bobGuid), "A: получатель Bob видит свой настоящий GUID");
        Check(!Contains(forBob.PlayerIdentityGuids, aliceGuid), "A: чужой GUID (Alice) не покидает хост в PlayersSync");
        Check(KeyOfPlayer(forBob, 1) == PlayerRegistry.WireKeyOf(aliceGuid),
            "A: wire-ключ личности одинаков для всех получателей (клиент сводит ростер и авторство одной величиной)");
        Check(KeyOfPlayer(PlayerRegistry.HostToMessage(11), 2) == bobWireKey, "A: wire-ключ стабилен между рассылками сессии");

        // клиентская копия ростера: чужие личности видны только ключами
        PlayerRegistry.ApplyOnClient(forAlice);
        var bobOnClient = PlayerRegistry.Find(2);
        Check(bobOnClient != null && bobOnClient.IdentityGuid == bobWireKey, "A: ApplyOnClient хранит чужую личность wire-ключом");
        var aliceOnClient = PlayerRegistry.Find(1);
        Check(aliceOnClient != null && aliceOnClient.IdentityGuid == aliceGuid, "A: ApplyOnClient хранит свою личность настоящим GUID");

        // ── B. Авторство: тот же ключ, надгробия целы ───────────────────────────
        var records = new List<AuthorshipRegistry.AuthorRecord>
        {
            new() { ObjectKey = "asset:1:0:0:0:0", AuthorGuid = bobGuid, AtUtcTicks = 1 },
            new() { ObjectKey = "asset:2:0:0:0:0", AuthorGuid = aliceGuid, AtUtcTicks = 2 },
            new() { ObjectKey = "asset:3:0:0:0:0", AuthorGuid = null, AtUtcTicks = 3 }
        };
        List<AuthorshipRegistry.AuthorRecord> forAliceAuthors = AuthorshipSync.TranslateForPeer(records, aliceGuid);
        Check(forAliceAuthors[0].AuthorGuid == bobWireKey, "B: чужой AuthorGuid переведён в wire-ключ");
        Check(forAliceAuthors[1].AuthorGuid == aliceGuid, "B: свой AuthorGuid остаётся настоящим");
        Check(forAliceAuthors[2].AuthorGuid == null, "B: надгробие (null) не превращается в запись");
        List<AuthorshipRegistry.AuthorRecord> forBobAuthors = AuthorshipSync.TranslateForPeer(records, bobGuid);
        Check(forBobAuthors[0].AuthorGuid == bobGuid, "B: автор-получатель видит свой AuthorGuid настоящим");
        Check(forBobAuthors[1].AuthorGuid == PlayerRegistry.WireKeyOf(aliceGuid),
            "B: AuthorGuid чужого автора = wire-ключ той же личности из ростера (сведение сходится)");

        // ── C. Заявки личности ──────────────────────────────────────────────────
        // персистентная привязка жертвы (схема 3), восстановленная после рестарта хоста
        SteamIdentityRegistry.LoadPersisted(new List<MpMeta.IdentityEntry>
        {
            new() { Guid = victimGuid, SteamId = victimSteamId, Name = "Victim" }
        });
        string impostor = SteamIdentityRegistry.ResolvedIdentityGuid(
            new NetMessage { PlayerIdentityGuid = victimGuid }, 33);
        Check(impostor != victimGuid, "C: закреплённый за SteamId GUID не выдаётся непроверенному заявителю (рестарт хоста)");
        Check(!string.IsNullOrEmpty(impostor) && impostor != victimGuid, "C: заявителю выдана свежая личность");

        // владелец: Bind по подтверждённому SteamId возвращает закреплённый GUID
        OperationStreams.RegisterPeer(44, "identity-test-nonce");
        var ownerHello = new NetMessage { PlayerIdentityGuid = victimGuid, PlayerName = "Victim" };
        SteamIdentityRegistry.Bind(44, victimSteamId, ownerHello);
        Check(SteamIdentityRegistry.ResolvedIdentityGuid(ownerHello, 44) == victimGuid,
            "C: подтверждённый владелец получает свой закреплённый GUID");
        Check(PlayerRegistry.IdentityGuidOfPeer(44) == victimGuid,
            "C: ростер пира после Bind несёт закреплённый GUID (свежая заявка перезаписана)");

        // чужой подтверждённый SteamId не получает GUID, закреплённый за другим
        OperationStreams.RegisterPeer(55, "identity-test-nonce-2");
        var otherAccount = new NetMessage { PlayerIdentityGuid = victimGuid, PlayerName = "Other" };
        SteamIdentityRegistry.Bind(55, 888UL, otherAccount);
        Check(SteamIdentityRegistry.ResolvedIdentityGuid(otherAccount, 55) != victimGuid,
            "C: другой подтверждённый SteamId не занимает чужой закреплённый GUID");

        // эксклюзивность живой сессии: GUID держит Playing-пир
        PlayerRegistry.HostAddPeer(66, 3, "Holder", null, aliceGuid);
        PlayerRegistry.HostSetState(66, PlayerRegistry.PlayerState.Playing);
        string lateClaim = SteamIdentityRegistry.ResolvedIdentityGuid(
            new NetMessage { PlayerIdentityGuid = aliceGuid }, 77);
        Check(lateClaim != aliceGuid, "C: вторая одновременная заявка GUID живого игрока отклоняется");

        // GUID хоста и wire-ключи заявками не проходят
        string hostClaim = SteamIdentityRegistry.ResolvedIdentityGuid(
            new NetMessage { PlayerIdentityGuid = hostGuid }, 77);
        Check(hostClaim != hostGuid, "C: заявка GUID хоста отклоняется");
        string wireClaim = SteamIdentityRegistry.ResolvedIdentityGuid(
            new NetMessage { PlayerIdentityGuid = bobWireKey }, 77);
        Check(wireClaim != bobWireKey, "C: заявка wire-ключа (скопирован с провода) отклоняется");

        // снимок персистентных привязок для меты
        List<MpMeta.IdentityEntry> snapshot = SteamIdentityRegistry.PersistedSnapshot();
        Check(snapshot.Any(e => e.SteamId == victimSteamId && e.Guid == victimGuid),
            "C: PersistedSnapshot содержит подтверждённую привязку владельца");

        // ── D. Мета мира: схема 3 читает старые файлы ───────────────────────────
        string legacyJson = "{\"Schema\":2,\"SessionId\":\"s\",\"Rules\":{},\"Whitelist\":{\"Entries\":[]},"
            + "\"Authorship\":{\"Entries\":[]},\"ChronicleEvents\":[]}";
        MpMeta.MetaData legacy = JsonConvert.DeserializeObject<MpMeta.MetaData>(legacyJson);
        Check(legacy != null && legacy.Identities != null && legacy.Identities.Entries.Count == 0,
            "D: мета без Identities (схема 2) читается, привязки пусты");
        string modernJson = JsonConvert.SerializeObject(new MpMeta.MetaData
        {
            Schema = 3,
            Identities = new MpMeta.IdentitiesData
            {
                Entries = new List<MpMeta.IdentityEntry> { new() { Guid = victimGuid, SteamId = victimSteamId } }
            }
        });
        MpMeta.MetaData modern = JsonConvert.DeserializeObject<MpMeta.MetaData>(modernJson);
        Check(modern?.Identities?.Entries?.Any(e => e.Guid == victimGuid && e.SteamId == victimSteamId) == true,
            "D: привязки личности переживают сериализацию меты");

        Console.WriteLine(_failures == 0 ? "IDENTITY: ALL OK" : $"IDENTITY: FAILURES {_failures}");
        return _failures == 0 ? 0 : 1;
    }

    private static string NewGuid()
    {
        return Guid.NewGuid().ToString("N");
    }

    private static bool Contains(string[] values, string value)
    {
        return values != null && values.Contains(value);
    }

    private static string KeyOfPlayer(NetMessage msg, int playerId)
    {
        if (msg?.PlayerIds == null || msg.PlayerIdentityGuids == null)
        {
            return null;
        }
        for (int i = 0; i < msg.PlayerIds.Length; i++)
        {
            if (msg.PlayerIds[i] == playerId && i < msg.PlayerIdentityGuids.Length)
            {
                return msg.PlayerIdentityGuids[i];
            }
        }
        return null;
    }

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            _failures++;
            Console.WriteLine("FAIL: " + what);
        }
    }
}
