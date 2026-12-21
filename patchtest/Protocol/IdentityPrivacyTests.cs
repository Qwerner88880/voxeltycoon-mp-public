using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using VoxelTycoon.Serialization;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace PatchTest;

// VT205-01: сейв, передаваемый гостю, не должен нести сырые PlayerIdentityGuid
// (CompanyRegistry.Bindings), а клиентский фильтр при загрузке должен оставлять
// только собственную личность, а не сравнивать PlayerGuid с GUID компании.
internal static class IdentityPrivacyTests
{
    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    private static string NewGuid() => Guid.NewGuid().ToString("N");

    private static byte[] WriteExtension()
    {
        using var ms = new MemoryStream();
        using (var writer = new StateBinaryWriter(ms, leaveOpen: true))
        {
            WorldExtension.Write(writer);
        }
        return ms.ToArray();
    }

    private static bool ReadExtension(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var reader = new StateBinaryReader(ms, leaveOpen: true);
        WorldExtension.Read(reader);
        return WorldExtension.Pending.HasData;
    }

    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static bool HasBinding(string playerGuid)
    {
        var bindings = CompanyRegistry.Bindings;
        for (int i = 0; i < bindings.Count; i++)
        {
            if (bindings[i] != null && bindings[i].PlayerGuid == playerGuid) return true;
        }
        return false;
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Identity privacy (VT205-01) --");
        string savedWorldId = MultiplayerState.WorldInstanceId;
        long savedCheckpoint = MultiplayerState.LastCheckpointId;
        long savedWorldSeq = MultiplayerState.LastSavedWorldSeq;
        string savedMode = CompanyRegistry.Mode;
        var savedCompanies = new List<CompanyRecord>(CompanyRegistry.Companies);
        var savedBindings = new List<PlayerBinding>(CompanyRegistry.Bindings);
        SessionRole savedRole = SessionController.Role;
        SessionState savedState = SessionController.State;
        string savedPlayerGuid = MpSettings.Data.PlayerGuid;
        try
        {
            string alice = NewGuid();
            string bob = NewGuid();
            string aliceCompany = NewGuid();
            string bobCompany = NewGuid();
            string worldId = "privacy" + NewGuid() + NewGuid();
            var bindings = new List<PlayerBinding>
            {
                new() { PlayerGuid = alice, CompanyGuid = aliceCompany, LastDisplayName = "Alice" },
                new() { PlayerGuid = bob, CompanyGuid = bobCompany, LastDisplayName = "Bob" }
            };
            CompanyRegistry.LoadFrom(
                new List<CompanyRecord> { new() { Guid = aliceCompany, CompanyId = 1, Name = "Alice Co", IsMain = true } },
                new List<PlayerBinding>(bindings),
                "coop");
            MultiplayerState.WorldInstanceId = worldId;

            // 1) Обычный (хост-)слот по-прежнему содержит привязки — хост должен
            //    восстанавливать их после рестарта.
            byte[] hostSlot = WriteExtension();
            bool hostRead = ReadExtension(hostSlot);
            Check("host slot round-trips bindings",
                hostRead && WorldExtension.Pending.Bindings != null
                && WorldExtension.Pending.Bindings.Count == 2
                && WorldExtension.Pending.Bindings.Exists(pb => pb.PlayerGuid == alice)
                && WorldExtension.Pending.Bindings.Exists(pb => pb.PlayerGuid == bob));

            // 2) Гостевой снимок (TransferPrivacy.Active) не содержит ни одной привязки
            //    и ни одного сырого GUID в байтах.
            byte[] guestSlot;
            using (TransferPrivacy.Begin())
            {
                Check("TransferPrivacy.Active is on inside the scope", TransferPrivacy.Active);
                guestSlot = WriteExtension();
            }
            Check("TransferPrivacy.Active is cleared after the scope", !TransferPrivacy.Active);
            bool guestRead = ReadExtension(guestSlot);
            Check("guest transfer snapshot has no player bindings",
                guestRead && WorldExtension.Pending.Bindings != null
                && WorldExtension.Pending.Bindings.Count == 0);
            string guestText = Utf8(guestSlot);
            Check("guest transfer snapshot bytes contain no raw PlayerIdentityGuid",
                !guestText.Contains(alice, StringComparison.Ordinal)
                && !guestText.Contains(bob, StringComparison.Ordinal));
            Check("host registry bindings are untouched by the scrubbed write",
                CompanyRegistry.Bindings.Count == 2 && HasBinding(alice) && HasBinding(bob));

            // 3) Клиентский фильтр: сейв со ДВУМЯ привязками (как старый/чужой)
            //    оставляет только собственную личность по локальной заявке.
            CompanyClient.Reset();
            SessionController.Transition(SessionRole.Client, SessionState.Ready, "identity-privacy-test");
            MpSettings.Data.PlayerGuid = alice;
            ReadExtension(hostSlot);
            WorldExtension.ApplyOnGameStarted();
            Check("client filter keeps exactly its own binding (not all, not none)",
                CompanyRegistry.Bindings.Count == 1 && HasBinding(alice));
            Check("client filter drops the foreign binding", !HasBinding(bob));

            // 4) Личность, назначенная хостом (PlayerIdentityGuid из CompanyAssignment),
            //    важнее локальной заявки: фильтр идёт по ней.
            CompanyClient.Reset();
            string localClaim = NewGuid();
            MpSettings.Data.PlayerGuid = localClaim;
            string snapshotJson = MpJson.Serialize(new CompanyRegistry.Snapshot
            {
                Mode = "coop",
                Companies = new List<CompanyRecord>
                {
                    new() { Guid = aliceCompany, CompanyId = 1, Name = "Alice Co", IsMain = true },
                    new() { Guid = bobCompany, CompanyId = 2, Name = "Bob Co" }
                },
                Bindings = new List<PlayerBinding>(bindings)
            });
            CompanyClient.ApplyAssignment(new NetMessage
            {
                Type = MsgType.CompanyAssignment,
                PlayerIdentityGuid = alice,
                AssignedCompanyGuid = aliceCompany,
                CompaniesJson = snapshotJson
            });
            Check("CompanyAssignment adopts host-resolved identity", CompanyClient.MyIdentityGuid == alice);
            Check("CompanyAssignment snapshot keeps only own binding",
                CompanyRegistry.Bindings.Count == 1 && HasBinding(alice) && !HasBinding(bob));
            ReadExtension(hostSlot);
            WorldExtension.ApplyOnGameStarted();
            Check("client filter follows host-assigned identity, not the local claim",
                CompanyRegistry.Bindings.Count == 1 && HasBinding(alice) && !HasBinding(bob));

            // 5) Сейв только с чужой привязкой: у клиента не остаётся ничего.
            CompanyClient.Reset();
            MpSettings.Data.PlayerGuid = alice;
            var foreignOnly = new List<PlayerBinding>
            {
                new() { PlayerGuid = bob, CompanyGuid = bobCompany, LastDisplayName = "Bob" }
            };
            CompanyRegistry.LoadFrom(
                new List<CompanyRecord> { new() { Guid = bobCompany, CompanyId = 2, Name = "Bob Co", IsMain = true } },
                foreignOnly,
                "coop");
            byte[] foreignBytes = WriteExtension();
            ReadExtension(foreignBytes);
            WorldExtension.ApplyOnGameStarted();
            Check("client filter drops a save that only has a foreign binding",
                CompanyRegistry.Bindings.Count == 0);
        }
        catch (Exception ex)
        {
            Check("identity privacy suite crashed: " + ex, false);
        }
        finally
        {
            WorldExtension.ResetPending();
            TransferPrivacy.Reset();
            CompanyClient.Reset();
            CompanyRegistry.LoadFrom(savedCompanies, savedBindings, savedMode);
            SessionController.Transition(savedRole, savedState, "identity-privacy-test-restore");
            MultiplayerState.WorldInstanceId = savedWorldId;
            MultiplayerState.LastCheckpointId = savedCheckpoint;
            MultiplayerState.LastSavedWorldSeq = savedWorldSeq;
            MpSettings.Data.PlayerGuid = savedPlayerGuid;
        }
        Console.WriteLine(_failed == 0 ? "IDENTITY-PRIVACY: ALL OK" : $"IDENTITY-PRIVACY: FAILURES {_failed}");
        return _failed == 0 ? 0 : 1;
    }
}
