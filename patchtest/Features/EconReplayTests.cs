using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using VoxelTycoon;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// E-03: краш-реплей экономики не должен перепроверять предусловия/цены по
// откатанному состоянию сейва. Контрактные сценарии детерминированы (NowProvider,
// LoadFromJson, ReplayingJournal + записанные время/цена операции); остальные
// обработчики (заём, HQ, город, регион) проверяются по исходникам, т.к. требуют
// Unity-менеджеры игры.
internal static class EconReplayTests
{
    private static int _failed;

    private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;

    private const int Item = 7;

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- econ crash replay (E-03) --");
        try
        {
            ContractReplay_FirstRight();
            ContractReplay_Ban();
            ContractReplay_RenewSatisfaction();
            ContractReplay_DelivererAfterSave();
            ContractReplay_ExpiredActiveContract();
            ContractReplay_StructuralGuards();
            ContractReplay_TerminateTimeAndPenalty();
            JournalMetadata_RoundTrip();
            JournalMetadata_LegacyMissing();
            ContextMetadata_RestoreAndClear();
            ReplayHelpers_Runtime();
            SourceGuards();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  econ replay suite crashed: " + ex);
            return 1;
        }
        finally
        {
            CleanupWorld();
        }
    }

    private static void Check(string name, bool ok, string detail = null)
    {
        if (ok)
        {
            Console.WriteLine("  PASS  " + name + (detail != null ? " :: " + detail : ""));
        }
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name + (detail != null ? " :: " + detail : ""));
        }
    }

    private static void SetupCompanies(params string[] guids)
    {
        var records = new List<CompanyRecord>();
        for (int i = 0; i < guids.Length; i++)
        {
            records.Add(new CompanyRecord
            {
                Guid = guids[i],
                CompanyId = (byte)(i + 1),
                Name = guids[i],
                IsMain = i == 0
            });
        }
        CompanyRegistry.LoadFrom(records, new List<PlayerBinding>(), "separate");
    }

    private static void CleanupWorld()
    {
        try
        {
            ModEntry.ReplayingJournal = false;
            MpOpContext.EndOp();
            ContractRegistry.ResetForTest();
            CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
        }
        catch (Exception ex)
        {
            Console.WriteLine("cleanup: " + ex.Message);
        }
    }

    // Вход в реплей: время/цена операции — из заголовка журнальной записи.
    private static void EnterReplay(double timeDays, double? price = null)
    {
        MpOpContext.EndOp();
        ModEntry.ReplayingJournal = true;
        MpOpContext.NoteJournalOpTime(timeDays);
        if (price.HasValue)
        {
            MpOpContext.NoteJournalOpPrice(price.Value);
        }
    }

    private static void LeaveReplay()
    {
        ModEntry.ReplayingJournal = false;
        MpOpContext.EndOp();
    }

    private static bool Near(double actual, double expected)
    {
        return Math.Abs(actual - expected) < 1e-9;
    }

    private static string EmptyContractState()
    {
        return "{\"Contracts\":[],\"NextId\":1,\"Deliverers\":{},\"FirstRights\":{},"
            + "\"BanUntil\":{},\"CityClaims\":{}}";
    }

    // До сейва A первым поставил cus на 100 (право первого до 107), B тоже deliverer.
    // Живьём на 108 право A истекло -> B подписал. В реплее время сейва 101.5, но
    // записанное время операции 108: подпись должна пройти, срок — от 108.
    private static void ContractReplay_FirstRight()
    {
        CleanupWorld();
        try
        {
            SetupCompanies("cus", "A", "B");
            double now = 100.0;
            ContractRegistry.NowProvider = () => now;
            ContractRegistry.OnDelivery("A", "cus", Item, 1.0, 1f);
            now = 101.0;
            ContractRegistry.OnDelivery("B", "cus", Item, 1.0, 1f);
            now = 101.5;
            string saved = ContractRegistry.SnapshotJson();

            now = 108.0;
            bool liveOk = ContractRegistry.TrySign("B", "cus", Item, out string liveReason);
            var live = ContractRegistry.ActiveFor("cus", Item);
            Check("replay/first-right: live sign at 108 passes after first-right expiry",
                liveOk && liveReason == null && live != null && Near(live.SignedAt, 108.0),
                $"ok={liveOk} reason={liveReason ?? "<null>"} signed={live?.SignedAt}");

            ContractRegistry.LoadFromJson(saved);
            now = 101.5;
            bool liveRejected = ContractRegistry.TrySign("B", "cus", Item, out string liveRejectReason);
            Check("live anti-cheat: before 107 the same sign is still contract_first_right",
                !liveRejected && liveRejectReason == "contract_first_right",
                $"ok={liveRejected} reason={liveRejectReason ?? "<null>"}");

            ContractRegistry.LoadFromJson(saved);
            now = 101.5;
            EnterReplay(108.0);
            bool replayOk = ContractRegistry.TrySign("B", "cus", Item, out string replayReason);
            var replayed = ContractRegistry.ActiveFor("cus", Item);
            Check("replay/first-right: confirmed sign passes in replay despite stale first-right",
                replayOk && replayReason == null && replayed != null,
                $"ok={replayOk} reason={replayReason ?? "<null>"}");
            Check("replay/first-right: SignedAt/ExpiresAt use recorded op time 108, not save time 101.5",
                replayed != null && Near(replayed.SignedAt, 108.0) && Near(replayed.ExpiresAt, 168.0),
                $"signed={replayed?.SignedAt} exp={replayed?.ExpiresAt}");
        }
        finally
        {
            CleanupWorld();
        }
    }

    // До сейва A|cus в бане до 130. Живьём на 131 бан истёк и A подписал; в реплее
    // время сейва 100, записанное время операции 131 -> подпись должна пройти.
    private static void ContractReplay_Ban()
    {
        CleanupWorld();
        try
        {
            SetupCompanies("cus", "A");
            const string banState = "{\"Contracts\":[],\"NextId\":1,\"Deliverers\":{\"cus|7\":{\"A\":100}},"
                + "\"FirstRights\":{},\"BanUntil\":{\"A|cus\":130},\"CityClaims\":{}}";
            double now = 100.0;
            ContractRegistry.NowProvider = () => now;

            ContractRegistry.LoadFromJson(banState);
            bool liveRejected = ContractRegistry.TrySign("A", "cus", Item, out string liveRejectReason);
            Check("live anti-cheat: ban until 130 rejects sign at 100 (contract_banned)",
                !liveRejected && liveRejectReason == "contract_banned",
                $"ok={liveRejected} reason={liveRejectReason ?? "<null>"}");

            now = 131.0;
            bool liveOk = ContractRegistry.TrySign("A", "cus", Item, out string liveReason);
            Check("replay/ban: live sign at 131 passes after ban expiry",
                liveOk && liveReason == null, $"ok={liveOk} reason={liveReason ?? "<null>"}");

            ContractRegistry.LoadFromJson(banState);
            now = 100.0;
            EnterReplay(131.0);
            bool replayOk = ContractRegistry.TrySign("A", "cus", Item, out string replayReason);
            var replayed = ContractRegistry.ActiveFor("cus", Item);
            Check("replay/ban: confirmed sign passes in replay despite stale ban",
                replayOk && replayReason == null && replayed != null,
                $"ok={replayOk} reason={replayReason ?? "<null>"}");
            Check("replay/ban: sign times use recorded op time 131",
                replayed != null && Near(replayed.SignedAt, 131.0) && Near(replayed.ExpiresAt, 191.0),
                $"signed={replayed?.SignedAt} exp={replayed?.ExpiresAt}");
        }
        finally
        {
            CleanupWorld();
        }
    }

    // До сейва satisfaction=59.9 (ниже порога 60). После сейва поставка подняла до
    // 60.7, продление на 101 прошло (ExpiresAt=161). В реплее satisfaction откатан,
    // но продление подтверждено и должно примениться со сроком от записанного 101.
    private static void ContractReplay_RenewSatisfaction()
    {
        CleanupWorld();
        try
        {
            SetupCompanies("cus", "A");
            const string lowState = "{\"Contracts\":[{\"Id\":1,\"ItemId\":7,\"CustomerGuid\":\"cus\","
                + "\"SupplierGuid\":\"A\",\"SignedAt\":100,\"ExpiresAt\":160,\"Satisfaction\":59.9,"
                + "\"LastDeliveryAt\":100,\"LastEvalAt\":100,\"Active\":true}],\"NextId\":2,"
                + "\"Deliverers\":{\"cus|7\":{\"A\":100}},\"FirstRights\":{},\"BanUntil\":{},\"CityClaims\":{}}";
            double now = 100.0;
            ContractRegistry.NowProvider = () => now;
            ContractRegistry.LoadFromJson(lowState);
            string saved = ContractRegistry.SnapshotJson();

            now = 101.0;
            ContractRegistry.OnDelivery("A", "cus", Item, 1.0, 1f);
            var liveContract = ContractRegistry.Snapshot()[0];
            Check("replay/renew: live delivery raises satisfaction above 60",
                liveContract.Satisfaction >= ContractRegistry.RenewMinSatisfaction,
                liveContract.Satisfaction.ToString("0.##"));
            bool liveOk = ContractRegistry.TryRenew(1, "A", out string liveReason);
            Check("replay/renew: live renewal at 101 succeeds with ExpiresAt=161",
                liveOk && liveReason == null && Near(liveContract.ExpiresAt, 161.0),
                $"ok={liveOk} reason={liveReason ?? "<null>"} exp={liveContract.ExpiresAt}");

            ContractRegistry.LoadFromJson(saved);
            now = 101.0;
            bool liveRejected = ContractRegistry.TryRenew(1, "A", out string liveRejectReason);
            var untouched = ContractRegistry.Snapshot()[0];
            Check("live anti-cheat: renewal still requires satisfaction >= 60",
                !liveRejected && liveRejectReason == "contract_satisfaction_low" && Near(untouched.ExpiresAt, 160.0),
                $"ok={liveRejected} reason={liveRejectReason ?? "<null>"} exp={untouched.ExpiresAt}");

            ContractRegistry.LoadFromJson(saved);
            now = 100.0;
            EnterReplay(101.0);
            bool replayOk = ContractRegistry.TryRenew(1, "A", out string replayReason);
            var replayed = ContractRegistry.Snapshot()[0];
            Check("replay/renew: confirmed renewal passes despite rolled-back satisfaction",
                replayOk && replayReason == null, $"ok={replayOk} reason={replayReason ?? "<null>"}");
            Check("replay/renew: ExpiresAt=161 from recorded op time 101, not 160 from save time",
                Near(replayed.ExpiresAt, 161.0), $"exp={replayed.ExpiresAt}");
        }
        finally
        {
            CleanupWorld();
        }
    }

    // До сейва доставки не было. После сейва поставка открыла право подписи, и sup
    // подписал. В реплее deliverer из сейва отсутствует — подтверждённая подпись
    // должна пройти, а живая проверка на том же сейве всё ещё должна отказывать.
    private static void ContractReplay_DelivererAfterSave()
    {
        CleanupWorld();
        try
        {
            SetupCompanies("cus", "A");
            double now = 99.0;
            ContractRegistry.NowProvider = () => now;
            ContractRegistry.LoadFromJson(EmptyContractState());
            string saved = ContractRegistry.SnapshotJson();

            now = 100.0;
            ContractRegistry.OnDelivery("A", "cus", Item, 1.0, 1f);
            bool liveOk = ContractRegistry.TrySign("A", "cus", Item, out string liveReason);
            Check("replay/deliverer: live sign after delivery at 100 passes",
                liveOk && liveReason == null, $"ok={liveOk} reason={liveReason ?? "<null>"}");

            ContractRegistry.LoadFromJson(saved);
            now = 99.5;
            bool liveRejected = ContractRegistry.TrySign("A", "cus", Item, out string liveRejectReason);
            Check("live anti-cheat: sign without delivery is still contract_not_deliverer",
                !liveRejected && liveRejectReason == "contract_not_deliverer",
                $"ok={liveRejected} reason={liveRejectReason ?? "<null>"}");

            ContractRegistry.LoadFromJson(saved);
            now = 99.5;
            EnterReplay(100.0);
            bool replayOk = ContractRegistry.TrySign("A", "cus", Item, out string replayReason);
            var replayed = ContractRegistry.ActiveFor("cus", Item);
            Check("replay/deliverer: confirmed sign passes although delivery is not in save",
                replayOk && replayReason == null && replayed != null,
                $"ok={replayOk} reason={replayReason ?? "<null>"}");
            Check("replay/deliverer: sign times use recorded op time 100",
                replayed != null && Near(replayed.SignedAt, 100.0) && Near(replayed.ExpiresAt, 160.0),
                $"signed={replayed?.SignedAt} exp={replayed?.ExpiresAt}");
        }
        finally
        {
            CleanupWorld();
        }
    }

    // В сейве активный контракт A до 105; живьём TickHost на 106 его снял (expired),
    // после чего B подписал. В реплее TickHost не идёт, но записанное время 106
    // показывает, что старый контракт уже истёк: он снимается, подпись B проходит.
    private static void ContractReplay_ExpiredActiveContract()
    {
        CleanupWorld();
        try
        {
            SetupCompanies("cus", "A", "B");
            const string state = "{\"Contracts\":[{\"Id\":1,\"ItemId\":7,\"CustomerGuid\":\"cus\","
                + "\"SupplierGuid\":\"A\",\"SignedAt\":90,\"ExpiresAt\":105,\"Satisfaction\":80,"
                + "\"LastDeliveryAt\":100,\"LastEvalAt\":100,\"Active\":true}],\"NextId\":2,"
                + "\"Deliverers\":{\"cus|7\":{\"A\":100,\"B\":100}},\"FirstRights\":{},\"BanUntil\":{},\"CityClaims\":{}}";
            double now = 100.0;
            ContractRegistry.NowProvider = () => now;
            ContractRegistry.LoadFromJson(state);
            now = 106.0;
            ContractRegistry.TickHost();
            bool liveSign = ContractRegistry.TrySign("B", "cus", Item, out string liveReason);
            Check("replay/expired: live tick at 106 expires old contract and B signs",
                liveSign && liveReason == null && !ContractRegistry.Snapshot()[0].Active,
                $"ok={liveSign} reason={liveReason ?? "<null>"}");

            ContractRegistry.LoadFromJson(state);
            now = 100.0;
            EnterReplay(106.0);
            bool replaySign = ContractRegistry.TrySign("B", "cus", Item, out string replayReason);
            var contracts = ContractRegistry.Snapshot();
            var old = contracts.Find(c => c.Id == 1);
            var signed = contracts.Find(c => c.Id == 2);
            Check("replay/expired: replay sign succeeds after expiring overdue contract at recorded time",
                replaySign && replayReason == null && old != null && !old.Active && old.EndReason == "expired"
                && Near(old.EndedAt, 106.0) && signed != null && signed.Active,
                $"ok={replaySign} reason={replayReason ?? "<null>"} old={old?.EndReason}/{old?.EndedAt} new={signed?.Active}");
            Check("replay/expired: new contract uses recorded op time 106",
                signed != null && Near(signed.SignedAt, 106.0) && Near(signed.ExpiresAt, 166.0),
                $"signed={signed?.SignedAt} exp={signed?.ExpiresAt}");
        }
        finally
        {
            CleanupWorld();
        }
    }

    // Реплей не отключает структурные проверки: существующий (не истёкший) контракт,
    // отсутствующий заказчик, не-сторона продления/расторжения по-прежнему отказ.
    private static void ContractReplay_StructuralGuards()
    {
        CleanupWorld();
        try
        {
            SetupCompanies("cus", "A", "B");
            double now = 100.0;
            ContractRegistry.NowProvider = () => now;

            const string activeState = "{\"Contracts\":[{\"Id\":1,\"ItemId\":7,\"CustomerGuid\":\"cus\","
                + "\"SupplierGuid\":\"A\",\"SignedAt\":90,\"ExpiresAt\":200,\"Satisfaction\":80,"
                + "\"LastDeliveryAt\":100,\"LastEvalAt\":100,\"Active\":true}],\"NextId\":2,"
                + "\"Deliverers\":{\"cus|7\":{\"A\":100,\"B\":100}},\"FirstRights\":{},\"BanUntil\":{},\"CityClaims\":{}}";
            ContractRegistry.LoadFromJson(activeState);
            EnterReplay(120.0);
            bool exists = ContractRegistry.TrySign("B", "cus", Item, out string existsReason);
            Check("replay/structure: active non-expired contract still blocks sign (contract_exists)",
                !exists && existsReason == "contract_exists", $"ok={exists} reason={existsReason ?? "<null>"}");
            LeaveReplay();

            ContractRegistry.LoadFromJson(EmptyContractState());
            EnterReplay(120.0);
            bool ghost = ContractRegistry.TrySign("A", "ghost", Item, out string ghostReason);
            Check("replay/structure: unknown customer still refused (contract_not_deliverer)",
                !ghost && ghostReason == "contract_not_deliverer", $"ok={ghost} reason={ghostReason ?? "<null>"}");
            bool self = ContractRegistry.TrySign("A", "A", Item, out string selfReason);
            Check("replay/structure: self-contract still refused (contract_not_party)",
                !self && selfReason == "contract_not_party", $"ok={self} reason={selfReason ?? "<null>"}");
            bool missingRenew = ContractRegistry.TryRenew(99, "A", out string missingReason);
            Check("replay/structure: missing contract renewal still contract_not_found",
                !missingRenew && missingReason == "contract_not_found",
                $"ok={missingRenew} reason={missingReason ?? "<null>"}");
            LeaveReplay();

            ContractRegistry.LoadFromJson(activeState);
            EnterReplay(120.0);
            bool wrongParty = ContractRegistry.TryRenew(1, "B", out string wrongPartyReason);
            Check("replay/structure: renewal by non-supplier still contract_not_party",
                !wrongParty && wrongPartyReason == "contract_not_party",
                $"ok={wrongParty} reason={wrongPartyReason ?? "<null>"}");
            bool wrongTerminate = ContractRegistry.TryTerminate(1, "stranger", out string wrongTermReason);
            Check("replay/structure: terminate by non-party still contract_not_party",
                !wrongTerminate && wrongTermReason == "contract_not_party",
                $"ok={wrongTerminate} reason={wrongTermReason ?? "<null>"}");
        }
        finally
        {
            CleanupWorld();
        }
    }

    // Расторжение в реплее: EndedAt — записанное время операции, штраф — записанная
    // живая сумма (а не пересчёт по откатанной инфляции сейва).
    private static void ContractReplay_TerminateTimeAndPenalty()
    {
        CleanupWorld();
        try
        {
            SetupCompanies("sup", "cus");
            const string state = "{\"Contracts\":[{\"Id\":1,\"ItemId\":7,\"CustomerGuid\":\"cus\","
                + "\"SupplierGuid\":\"sup\",\"SignedAt\":90,\"ExpiresAt\":150,\"Satisfaction\":80,"
                + "\"LastDeliveryAt\":100,\"LastEvalAt\":100,\"Active\":true}],\"NextId\":2,"
                + "\"Deliverers\":{},\"FirstRights\":{},\"BanUntil\":{},\"CityClaims\":{}}";
            double now = 100.0;
            ContractRegistry.NowProvider = () => now;
            ContractRegistry.LoadFromJson(state);
            EnterReplay(120.0, 777777.0);
            bool ok = ContractRegistry.TryTerminate(1, "sup", out string reason);
            var ended = ContractRegistry.Snapshot()[0];
            Check("replay/terminate: confirmed terminate passes in replay",
                ok && reason == null && !ended.Active && ended.EndReason == "manual",
                $"ok={ok} reason={reason ?? "<null>"} end={ended.EndReason ?? "<null>"}");
            Check("replay/terminate: EndedAt uses recorded op time 120, not save time 100",
                Near(ended.EndedAt, 120.0), $"endedAt={ended.EndedAt}");
            var penaltyMethod = typeof(ContractRegistry).GetMethod("ResolvePenalty", StaticPrivate);
            double penalty = penaltyMethod == null ? -1.0 : (double)penaltyMethod.Invoke(null, null);
            Check("replay/terminate: penalty uses recorded live amount 777777, not rolled-back inflation",
                penaltyMethod != null && Near(penalty, 777777.0), $"penalty={penalty}");
        }
        finally
        {
            CleanupWorld();
        }
    }

    // Заголовок локального журнала: время/цена операции пишутся и читаются обратно;
    // старые записи без этих полей остаются валидными с метаданными -1.
    private static void JournalMetadata_RoundTrip()
    {
        string journalPath = Path.Combine(Path.GetTempPath(), "vtmp-econ-replay-" + Guid.NewGuid().ToString("N") + ".log");
        FieldInfo runningField = typeof(OpJournal).GetField("_running", StaticPrivate);
        FieldInfo pathField = typeof(OpJournal).GetField("_journalPath", StaticPrivate);
        FieldInfo committedField = typeof(OpJournal).GetField("_committed", StaticPrivate);
        FieldInfo retainedField = typeof(OpJournal).GetField("_retainedChars", StaticPrivate);
        FieldInfo flushedField = typeof(OpJournal).GetField("_flushedThroughSeq", StaticPrivate);
        FieldInfo pendingField = typeof(OpJournal).GetField("_pendingTruncateSeq", StaticPrivate);
        FieldInfo generationField = typeof(OpJournal).GetField("_writerGeneration", StaticPrivate);
        MethodInfo flushMethod = typeof(OpJournal).GetMethod("FlushToDisk", StaticPrivate);
        Check("journal-meta: OpJournal hooks found", runningField != null && pathField != null
            && committedField != null && retainedField != null && flushedField != null && pendingField != null
            && generationField != null && flushMethod != null);
        if (runningField == null || pathField == null || committedField == null || retainedField == null
            || flushedField == null || pendingField == null || generationField == null || flushMethod == null)
        {
            return;
        }
        int oldRunning = (int)runningField.GetValue(null);
        string oldPath = (string)pathField.GetValue(null);
        long oldRetained = (long)retainedField.GetValue(null);
        long oldFlushed = (long)flushedField.GetValue(null);
        long oldPending = (long)pendingField.GetValue(null);
        var committed = (IList)committedField.GetValue(null);
        var oldEntries = new ArrayList();
        foreach (object entry in committed)
        {
            oldEntries.Add(entry);
        }
        try
        {
            committed.Clear();
            retainedField.SetValue(null, 0L);
            flushedField.SetValue(null, 0L);
            pendingField.SetValue(null, 0L);
            pathField.SetValue(null, journalPath);
            runningField.SetValue(null, 1);
            ModEntry.ReplayingJournal = false;
            MpOpContext.EndOp();
            OpJournal.Append(20, "{\"a\":1}", new MpOpContext.JournalActor(3, "company", "nonce", false, (108.5, 1234.5)));
            OpJournal.Append(21, "{\"b\":2}", new MpOpContext.JournalActor(0, "main", "", true));
            int generation = (int)generationField.GetValue(null);
            flushMethod.Invoke(null, new object[] { generation });
            var entries = OpJournal.LoadDiskReplayEntriesAfter(0);
            Check("journal-meta: two entries round-trip", entries.Count == 2);
            if (entries.Count == 2)
            {
                Check("journal-meta: live entry persists time 108.5 and price 1234.5",
                    Near(entries[0].TimeDays, 108.5) && Near(entries[0].Price, 1234.5)
                    && entries[0].HasHeader && entries[0].ActorCompanyGuid == "company",
                    $"t={entries[0].TimeDays} p={entries[0].Price}");
                Check("journal-meta: entry without metadata keeps -1/-1",
                    Near(entries[1].TimeDays, -1.0) && Near(entries[1].Price, -1.0) && entries[1].HostLocal,
                    $"t={entries[1].TimeDays} p={entries[1].Price}");
            }
            string text = File.Exists(journalPath) ? File.ReadAllText(journalPath, Encoding.UTF8) : "";
            Check("journal-meta: on-disk header contains t and p before h/j",
                text.Contains("\"t\":108.5,\"p\":1234.5,\"h\":0,\"j\":\""),
                text);
        }
        finally
        {
            committed.Clear();
            foreach (object entry in oldEntries)
            {
                committed.Add(entry);
            }
            runningField.SetValue(null, oldRunning);
            pathField.SetValue(null, oldPath);
            retainedField.SetValue(null, oldRetained);
            flushedField.SetValue(null, oldFlushed);
            pendingField.SetValue(null, oldPending);
            ModEntry.ReplayingJournal = false;
            MpOpContext.EndOp();
            try { if (File.Exists(journalPath)) File.Delete(journalPath); } catch (Exception) { }
        }
    }

    private static void JournalMetadata_LegacyMissing()
    {
        string journalPath = Path.Combine(Path.GetTempPath(), "vtmp-econ-legacy-" + Guid.NewGuid().ToString("N") + ".log");
        FieldInfo pathField = typeof(OpJournal).GetField("_journalPath", StaticPrivate);
        Check("journal-meta: journal path hook found", pathField != null);
        if (pathField == null)
        {
            return;
        }
        string oldPath = (string)pathField.GetValue(null);
        try
        {
            File.WriteAllLines(journalPath, new[]
            {
                "{\"s\":5,\"j\":\"{\\\"legacy\\\":1}\"}",
                "{\"s\":6,\"a\":7,\"c\":\"guid\",\"n\":\"nonce\",\"h\":0,\"j\":\"{}\"}"
            });
            pathField.SetValue(null, journalPath);
            var entries = OpJournal.LoadDiskReplayEntriesAfter(0);
            Check("journal-meta: legacy lines without t/p still load",
                entries.Count == 2 && !entries[0].HasHeader && entries[1].HasHeader,
                $"count={entries.Count}");
            if (entries.Count == 2)
            {
                Check("journal-meta: absent header metadata is -1, not a fake op time 0",
                    Near(entries[0].TimeDays, -1.0) && Near(entries[0].Price, -1.0)
                    && Near(entries[1].TimeDays, -1.0) && Near(entries[1].Price, -1.0)
                    && entries[1].ActorCompanyGuid == "guid" && entries[1].Nonce == "nonce",
                    $"t0={entries[0].TimeDays} p0={entries[0].Price} t1={entries[1].TimeDays} p1={entries[1].Price}");
            }
        }
        finally
        {
            pathField.SetValue(null, oldPath);
            try { if (File.Exists(journalPath)) File.Delete(journalPath); } catch (Exception) { }
        }
    }

    // Связка журнал -> MpOpContext -> обработчик: живая операция записывает метаданные,
    // BeginReplay восстанавливает их из заголовка, EndOp очищает.
    private static void ContextMetadata_RestoreAndClear()
    {
        CleanupWorld();
        try
        {
            MpOpContext.BeginOp(42, 0, 7, "", 0);
            MpOpContext.NoteJournalOpTime(108.5);
            MpOpContext.NoteJournalOpPrice(1234.5);
            var actor = MpOpContext.CaptureJournalActor();
            Check("journal-meta: live actor carries recorded op time/price",
                Near(actor.TimeDays, 108.5) && Near(actor.Price, 1234.5),
                $"t={actor.TimeDays} p={actor.Price}");
            MpOpContext.EndOp();
            Check("journal-meta: EndOp clears recorded time/price",
                MpOpContext.JournalOpTimeDaysOrNull == null && MpOpContext.JournalOpPriceOrNull == null);

            ModEntry.ReplayingJournal = true;
            var entry = new OpJournal.ReplayEntry
            {
                Seq = 9,
                Json = "{}",
                HasHeader = true,
                ActorPlayerId = 7,
                ActorCompanyGuid = "cus",
                Nonce = "nonce",
                TimeDays = 131.25,
                Price = 999.5
            };
            MpOpContext.BeginReplay(new NetMessage { Type = MsgType.ContractIntent, OpSeq = 9 }, entry);
            Check("journal-meta: BeginReplay restores recorded op time/price for handlers",
                MpOpContext.JournalOpTimeDaysOrNull.HasValue && Near(MpOpContext.JournalOpTimeDaysOrNull.Value, 131.25)
                && MpOpContext.JournalOpPriceOrNull.HasValue && Near(MpOpContext.JournalOpPriceOrNull.Value, 999.5));
            MpOpContext.EndOp();
            ModEntry.ReplayingJournal = false;
            Check("journal-meta: replay EndOp clears metadata",
                MpOpContext.JournalOpTimeDaysOrNull == null && MpOpContext.JournalOpPriceOrNull == null);
        }
        finally
        {
            CleanupWorld();
        }
    }

    private static void SourceGuards()
    {
        string contracts = ReadSource("src", "VoxelTycoonMP", "Contracts", "ContractRegistry.cs");
        string intents = ReadSource("src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs");
        string economy = ReadSource("src", "VoxelTycoonMP", "Economy", "EconomyIntents.cs");
        string journal = ReadSource("src", "VoxelTycoonMP", "Core", "Journal", "OpJournal.cs");
        string context = ReadSource("src", "VoxelTycoonMP", "Core", "Pipeline", "MpOpContext.cs");

        int existsAt = contracts.IndexOf("reason = \"contract_exists\"", StringComparison.Ordinal);
        int replayGateAt = contracts.IndexOf("if (replay)", StringComparison.Ordinal);
        int banAt = contracts.IndexOf("reason = \"contract_banned\"", StringComparison.Ordinal);
        int rightAt = contracts.IndexOf("reason = \"contract_first_right\"", StringComparison.Ordinal);
        Check("SOURCE: contract sign keeps structural checks before the replay return",
            existsAt >= 0 && replayGateAt > existsAt && banAt > replayGateAt && rightAt > replayGateAt
            && contracts.Contains("OperationNow()")
            && contracts.Contains("MpOpContext.JournalOpTimeDaysOrNull"),
            $"exists={existsAt} replay={replayGateAt} ban={banAt} right={rightAt}");
        Check("SOURCE: contract replay skips only time/state gates; live satisfaction gate remains",
            contracts.Contains("if (!replay && contract.Satisfaction < RenewMinSatisfaction)")
            && contracts.Contains("ExpireOverdueReplayContracts(customerGuid, itemId, replayNow.Value)")
            && contracts.Contains("ResolvePenalty()")
            && contracts.Contains("MpOpContext.JournalOpPriceOrNull"));
        Check("SOURCE: loan replay skips CanBorrow/CanRepay only when ReplayingJournal",
            intents.Contains("if (!ReplayingJournal)")
            && intents.Contains("LoanRules.ValidateBorrow(count, company.LoanCount, company.MaxLoanCount)")
            && intents.Contains("LoanRules.ValidateRepay(count, company.LoanCount, company.Money, company.LoanStep)"));
        Check("SOURCE: HQ replay bypasses CanUpgrade via SetLevel while live uses Upgrade",
            intents.Contains("!ReplayingJournal && !headquarters.CanUpgrade()")
            && intents.Contains("headquarters.SetLevel(headquarters.Level + 1)")
            && intents.Contains("headquarters.Upgrade()"));
        Check("SOURCE: city fund replay skips AcceptsFunding and uses recorded price",
            intents.Contains("FundingPriceOf(replay, recordedPrice, () => selectedDemand.FundPrice)")
            && intents.Contains("FundingGateOpen(replay, selectedDemand.AcceptsFunding)")
            && intents.Contains("FundingGateOpen(replay, city.AcceptsFunding)")
            && intents.Contains("NoteFundingPrice(replay, fundingCost)")
            && intents.Contains("MpOpContext.JournalOpPriceOrNull"));
        Check("SOURCE: region unlock/extra license use recorded price instead of re-inflating",
            economy.Contains("RegionPriceForOperation(region)")
            && economy.Contains("ApplyExtraLicense(msg, regionPrice)")
            && economy.Contains("ChargeRegionPrice(msg, regionPrice)")
            && economy.Contains("MpOpContext.JournalOpPriceOrNull ?? region.Price")
            && !economy.Contains("HasEnoughMoney(region.Price)")
            && !economy.Contains("AddMoney(0.0 - region.Price"));
        Check("SOURCE: local journal header persists op time/price and parses them back",
            journal.Contains("TimeDays = actor.TimeDays")
            && journal.Contains("Price = actor.Price")
            && journal.Contains("TryExtractHeaderNumbers")
            && journal.Contains("TimeDays = loaded.TimeDays")
            && journal.Contains("Price = loaded.Price")
            && context.Contains("NoteJournalOpTime")
            && context.Contains("JournalOpTimeDaysOrNull")
            && context.Contains("JournalOpPriceOrNull")
            && context.Contains("ResetJournalMeta"));
    }

    // Runtime-проверка чистых хелперов: цена/гейт города и цена региона берут
    // записанное значение в реплее и живое — вне реплея; пустой Region не должен
    // трогаться, если цена уже записана.
    private static void ReplayHelpers_Runtime()
    {
        CleanupWorld();
        try
        {
            var gate = typeof(ModEntry).GetMethod("FundingGateOpen", StaticPrivate);
            var price = typeof(ModEntry).GetMethod("FundingPriceOf", StaticPrivate);
            var note = typeof(ModEntry).GetMethod("NoteFundingPrice", StaticPrivate);
            var regionPrice = typeof(EconomyIntents).GetMethod("RegionPriceForOperation", StaticPrivate);
            Check("helpers: city/region helper methods found",
                gate != null && price != null && note != null && regionPrice != null);
            if (gate == null || price == null || note == null || regionPrice == null)
            {
                return;
            }
            Check("helpers: funding gate open only in replay or when live AcceptsFunding",
                (bool)gate.Invoke(null, new object[] { true, false })
                && !(bool)gate.Invoke(null, new object[] { false, false })
                && (bool)gate.Invoke(null, new object[] { false, true }));
            Check("helpers: replay funding price uses recorded value, live computes current",
                Near((double)price.Invoke(null, new object[] { true, 123.0, (Func<double>)(() => 999.0) }), 123.0)
                && Near((double)price.Invoke(null, new object[] { false, 123.0, (Func<double>)(() => 999.0) }), 999.0)
                && Near((double)price.Invoke(null, new object[] { true, null, (Func<double>)(() => 999.0) }), 999.0),
                "recorded=123, live=999, legacy fallback=999");

            MpOpContext.EndOp();
            ModEntry.ReplayingJournal = false;
            MpOpContext.BeginOp(7, 0, 1, "", 0);
            note.Invoke(null, new object[] { false, 321.5 });
            Check("helpers: live funding price is noted into journal metadata",
                MpOpContext.JournalOpPriceOrNull.HasValue && Near(MpOpContext.JournalOpPriceOrNull.Value, 321.5));
            MpOpContext.EndOp();

            ModEntry.ReplayingJournal = true;
            MpOpContext.NoteJournalOpPrice(555.5);
            var region = RuntimeHelpers.GetUninitializedObject(typeof(Region));
            double replayPrice = (double)regionPrice.Invoke(null, new object[] { region });
            Check("helpers: region replay price uses recorded value without touching Region.Price",
                Near(replayPrice, 555.5), $"price={replayPrice}");
            MpOpContext.EndOp();
            ModEntry.ReplayingJournal = false;
        }
        finally
        {
            CleanupWorld();
        }
    }

    private static string ReadSource(params string[] parts)
    {
        string path = Path.Combine(FindRoot(), Path.Combine(parts));
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    private static string FindRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "src", "VoxelTycoonMP.csproj")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir);
        }
        return Directory.GetCurrentDirectory();
    }
}
