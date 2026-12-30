using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Детерминированные проверки городских claim'ов в UI, чистки claim'ов при смене состава
// компаний, перевязки журнала после результата миграции и одиночного тика контрактов.
internal static class EconUiLifecycleTests
{
    private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;

    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        UiCityClaimUsesHostCityId();
        CityClaimsDropVanishedCompanies();
        MigrationJournalRebind();
        SoloContractsTick();
        Console.WriteLine(_failed == 0 ? "ECON-UI-LIFECYCLE: ALL OK" : $"ECON-UI-LIFECYCLE: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    // UI-чтения городских claim'ов обязаны переводить локальный City.Id в нумерацию хоста:
    // claim'ы записаны хостом по его City.Id, а после открытия региона номера расходятся.
    private static void UiCityClaimUsesHostCityId()
    {
        try
        {
            string root = FindRoot();
            string dir = Path.Combine(root, "src", "VoxelTycoonMP.Ui");
            Check("городские claim'ы: каталог UI найден", Directory.Exists(dir), dir);
            if (!Directory.Exists(dir))
            {
                return;
            }

            var callRegex = new Regex(@"ContractRegistry\.CityClaimCompany\(");
            var hostRegex = new Regex(@"ContractRegistry\.CityClaimCompany\(\s*CityIdMap\.ToHost\(");
            int calls = 0;
            int mapped = 0;
            var raw = new List<string>();
            foreach (string file in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                string text = File.ReadAllText(file);
                int fileCalls = callRegex.Matches(text).Count;
                if (fileCalls == 0)
                {
                    continue;
                }
                calls += fileCalls;
                mapped += hostRegex.Matches(text).Count;
                if (hostRegex.Matches(text).Count != fileCalls)
                {
                    raw.Add(Path.GetFileName(file));
                }
            }
            Check("городские claim'ы: UI читает CityClaimCompany в трёх местах", calls == 3, $"calls={calls}");
            Check("городские claim'ы: все чтения передают CityIdMap.ToHost(localId) первым аргументом",
                raw.Count == 0 && mapped == calls,
                $"mapped={mapped} raw files: {string.Join(", ", raw)}");

            CityIdMap.Reset();
            var holder = typeof(CityIdMap).GetField("Session", StaticPrivate)?.GetValue(null);
            object state = holder?.GetType().GetProperty("Current").GetValue(holder);
            var map = state?.GetType().GetField("LocalToHost", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(state) as Dictionary<int, int>;
            Check("городские claim'ы: карта ToHost доступна", map != null);
            Check("городские claim'ы: на хосте (пустая карта) ToHost — identity", CityIdMap.ToHost(42) == 42);
            if (map != null)
            {
                map[5] = 42;
                Check("городские claim'ы: ToHost переводит локальный id 5 в host-id 42", CityIdMap.ToHost(5) == 42);
            }
        }
        finally
        {
            CityIdMap.Reset();
        }
    }

    // Merge/разделение убирает компании-доноры: их claim'ы не должны навсегда оставаться
    // «Взято · компания неизвестна»; claim'ы живых компаний сохраняются.
    private static void CityClaimsDropVanishedCompanies()
    {
        ContractRegistry.ResetForTest();
        try
        {
            const string cleanState = "{\"Contracts\":[],\"NextId\":1,\"Deliverers\":{},\"FirstRights\":{},\"BanUntil\":{},"
                + "\"CityClaims\":{\"1|8\":\"alive\",\"2|9\":\"alive\"}}";
            const string staleState = "{\"Contracts\":[],\"NextId\":1,\"Deliverers\":{},\"FirstRights\":{},\"BanUntil\":{},"
                + "\"CityClaims\":{\"0|7\":\"gone\",\"1|8\":\"alive\",\"2|9\":\"alive\"}}";

            ContractRegistry.LoadFromJson(cleanState);
            long cleanFingerprint = ContractRegistry.Fingerprint();
            ContractRegistry.LoadFromJson(staleState);
            Check("claim'ы: claim исчезнувшей компании загружен",
                ContractRegistry.CityClaimCompany(0, 7) == "gone",
                ContractRegistry.CityClaimCompany(0, 7) ?? "<null>");

            CompanyRegistry.LoadFrom(new List<CompanyRecord>
            {
                new CompanyRecord { Guid = "alive", IsMain = true }
            }, new List<PlayerBinding>(), "separate");
            ContractRegistry.TakeDirty();
            int annulled = ContractRegistry.AnnulForVanishedCompanies();

            Check("claim'ы: claim исчезнувшей компании удалён", annulled == 0 && ContractRegistry.CityClaimCompany(0, 7) == null,
                $"annulled={annulled} claim={ContractRegistry.CityClaimCompany(0, 7) ?? "<null>"}");
            Check("claim'ы: claim'ы живых компаний сохранены",
                ContractRegistry.CityClaimCompany(1, 8) == "alive" && ContractRegistry.CityClaimCompany(2, 9) == "alive");
            string json = ContractRegistry.SnapshotJson();
            Check("claim'ы: SnapshotJson не содержит исчезнувшую компанию", !json.Contains("\"gone\""), json);
            Check("claim'ы: SnapshotJson сохраняет живые claim'ы",
                json.Contains("\"1|8\":\"alive\"") && json.Contains("\"2|9\":\"alive\""), json);
            Check("claim'ы: Fingerprint совпадает с чистым снимком",
                ContractRegistry.Fingerprint() == cleanFingerprint,
                $"fp={ContractRegistry.Fingerprint()} clean={cleanFingerprint}");
            Check("claim'ы: очистка выставляет dirty для рассылки нового снимка", ContractRegistry.TakeDirty());
            Check("claim'ы: повторная чистка идемпотентна и не выставляет dirty",
                ContractRegistry.AnnulForVanishedCompanies() == 0
                && ContractRegistry.CityClaimCompany(0, 7) == null
                && !ContractRegistry.TakeDirty());
        }
        finally
        {
            ContractRegistry.ResetForTest();
            CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
        }
    }

    // После результата миграции журнал обязан принадлежать его слоту: новый слот получает
    // собственный <slot>.opsjournal, и краш-реплей читает операции после миграции.
    private static void MigrationJournalRebind()
    {
        Check("журнал миграции: Done — единственная стадия, где журнал перевязывается",
            ModeMigration.ShouldRebindJournalAfterMigration(ModeMigration.MigrationState.Done)
            && !ModeMigration.ShouldRebindJournalAfterMigration(ModeMigration.MigrationState.Idle)
            && !ModeMigration.ShouldRebindJournalAfterMigration(ModeMigration.MigrationState.Preparing)
            && !ModeMigration.ShouldRebindJournalAfterMigration(ModeMigration.MigrationState.Checkpointing)
            && !ModeMigration.ShouldRebindJournalAfterMigration(ModeMigration.MigrationState.Transforming)
            && !ModeMigration.ShouldRebindJournalAfterMigration(ModeMigration.MigrationState.Validating)
            && !ModeMigration.ShouldRebindJournalAfterMigration(ModeMigration.MigrationState.Activating)
            && !ModeMigration.ShouldRebindJournalAfterMigration(ModeMigration.MigrationState.Failed));

        FieldInfo runningField = typeof(OpJournal).GetField("_running", StaticPrivate);
        FieldInfo pathField = typeof(OpJournal).GetField("_journalPath", StaticPrivate);
        FieldInfo committedField = typeof(OpJournal).GetField("_committed", StaticPrivate);
        FieldInfo retainedField = typeof(OpJournal).GetField("_retainedChars", StaticPrivate);
        FieldInfo flushedField = typeof(OpJournal).GetField("_flushedThroughSeq", StaticPrivate);
        FieldInfo pendingField = typeof(OpJournal).GetField("_pendingTruncateSeq", StaticPrivate);
        FieldInfo generationField = typeof(OpJournal).GetField("_writerGeneration", StaticPrivate);
        FieldInfo writerField = typeof(OpJournal).GetField("_writer", StaticPrivate);
        bool hooks = runningField != null && pathField != null && committedField != null && retainedField != null
            && flushedField != null && pendingField != null && generationField != null && writerField != null;
        Check("журнал миграции: хуки OpJournal найдены", hooks);
        if (!hooks)
        {
            return;
        }

        string dir = Path.Combine(Path.GetTempPath(), "vtmp-econ-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        int oldRunning = (int)runningField.GetValue(null);
        string oldPath = (string)pathField.GetValue(null);
        var oldEntries = new ArrayList();
        foreach (object entry in (IList)committedField.GetValue(null))
        {
            oldEntries.Add(entry);
        }
        long oldRetained = (long)retainedField.GetValue(null);
        long oldFlushed = (long)flushedField.GetValue(null);
        long oldPending = (long)pendingField.GetValue(null);
        int oldGeneration = (int)generationField.GetValue(null);
        object oldWriter = writerField.GetValue(null);
        try
        {
            // изолируем состояние журнала от предыдущих наборов
            ((IList)committedField.GetValue(null)).Clear();
            retainedField.SetValue(null, 0L);
            flushedField.SetValue(null, 0L);
            pendingField.SetValue(null, 0L);
            pathField.SetValue(null, null);
            writerField.SetValue(null, null);
            runningField.SetValue(null, 0);
            generationField.SetValue(null, oldGeneration + 1);

            // мир без слота: стартовый журнал — общий mp.opsjournal (как OnGameStarted при null слоте)
            OpJournal.StartWorld("mp", dir);
            OpJournal.Append(5, "{\"old\":1}");
            FlushJournal();
            Check("журнал миграции: до миграции ops пишутся в общий mp.opsjournal",
                File.Exists(Path.Combine(dir, "mp.opsjournal")) && OpJournal.IsForSave("mp.sav", dir));

            // SaveMigrationResult завёл слот; Begin на стадии Done перевязывает журнал (AfterSave)
            const string newSlot = "mp_abcd1234.sav";
            OpJournal.AfterSave(newSlot, dir);
            string newJournal = Path.Combine(dir, "mp_abcd1234.opsjournal");
            string currentPath = (string)pathField.GetValue(null);
            Check("журнал миграции: журнал перевязан на новый слот",
                OpJournal.IsForSave(newSlot, dir)
                && string.Equals(currentPath, newJournal, StringComparison.OrdinalIgnoreCase),
                currentPath ?? "<null>");
            Check("журнал миграции: прежний общий mp.opsjournal удалён",
                !File.Exists(Path.Combine(dir, "mp.opsjournal")));

            // операции после миграции: seq продолжает сейв (5) и читается краш-реплеем нового слота
            OpJournal.Append(6, "{\"after\":2}");
            FlushJournal();
            var replay = OpJournal.LoadDiskEntriesAfter(5);
            Check("журнал миграции: краш-реплей нового слота видит операции после миграции",
                replay.Count == 1 && replay[0] == "{\"after\":2}"
                && OpJournal.ReplayCoversFrom(5) && File.Exists(newJournal),
                $"replay={replay.Count} first={OpJournal.FirstCommittedSeq} last={OpJournal.LastCommittedSeq}");
        }
        finally
        {
            try
            {
                OpJournal.Stop();
            }
            catch (Exception)
            {
                // остановка тестового писателя не должна маскировать результат проверок
            }
            ((IList)committedField.GetValue(null)).Clear();
            foreach (object entry in oldEntries)
            {
                ((IList)committedField.GetValue(null)).Add(entry);
            }
            retainedField.SetValue(null, oldRetained);
            flushedField.SetValue(null, oldFlushed);
            pendingField.SetValue(null, oldPending);
            pathField.SetValue(null, oldPath);
            runningField.SetValue(null, oldRunning);
            generationField.SetValue(null, oldGeneration);
            writerField.SetValue(null, oldWriter);
            try
            {
                Directory.Delete(dir, true);
            }
            catch (Exception)
            {
                // тестовая папка
            }
        }

        string root = FindRoot();
        string migration = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Session", "ModeMigration.cs"));
        int saveIdx = migration.IndexOf("migrationSlot = SaveMigrationResult();", StringComparison.Ordinal);
        int doneIdx = saveIdx < 0 ? -1 : migration.IndexOf("_current.State = MigrationState.Done;", saveIdx, StringComparison.Ordinal);
        int rebindIdx = doneIdx < 0 ? -1 : migration.IndexOf("RebindJournalAfterMigration(migrationSlot);", doneIdx, StringComparison.Ordinal);
        int unblockIdx = rebindIdx < 0 ? -1 : migration.IndexOf("_mutationsBlocked = false;", rebindIdx, StringComparison.Ordinal);
        Check("журнал миграции: Begin перевязывает журнал после Done и до снятия блока мутаций",
            saveIdx >= 0 && doneIdx > saveIdx && rebindIdx > doneIdx && unblockIdx > rebindIdx
            && migration.Contains("OpJournal.AfterSave(slotFilename);"));
        string savePatch = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Save", "SaveManager_Save_Patch.cs"));
        Check("журнал миграции: сейв чекпоинта (ModeMigration.IsRunning) журнал по-прежнему не трогает",
            savePatch.Contains("ModeMigration.IsRunning") && savePatch.Contains("OpJournal.AfterSave(filename)"));
    }

    // В одиночной игре мира separate нет ни TickWorldSyncs, ни сети: контракты должны не
    // только тикать (TickHost), но и давать тосты (NotifyChanges); значки зовутся рядом.
    private static void SoloContractsTick()
    {
        ContractRegistry.ResetForTest();
        ContractSync.ResetNotifier();
        CompanyClient.Reset();
        try
        {
            double now = 10.0;
            ContractRegistry.NowProvider = () => now;
            CompanyRegistry.LoadFrom(new List<CompanyRecord>
            {
                new CompanyRecord { Guid = "cus", IsMain = true, CompanyId = 1, Name = "Customer" },
                new CompanyRecord { Guid = "sup", CompanyId = 2, Name = "Supplier" }
            }, new List<PlayerBinding>(), "separate");
            ContractRegistry.LoadFromJson("{\"Contracts\":[{\"Id\":1,\"ItemId\":7,\"CustomerGuid\":\"cus\","
                + "\"SupplierGuid\":\"sup\",\"SignedAt\":0,\"ExpiresAt\":1000,\"Satisfaction\":50,"
                + "\"LastDeliveryAt\":0,\"LastEvalAt\":0,\"Active\":true}],"
                + "\"NextId\":2,\"Deliverers\":{},\"FirstRights\":{},\"BanUntil\":{},\"CityClaims\":{}}");
            Check("одиночные контракты: мир separate активен", ContractRegistry.Active);

            ModEntry.TickSoloContracts();
            var contract = ContractRegistry.Snapshot()[0];
            Check("одиночные контракты: TickSoloContracts вызывает TickHost (удовлетворённость снизилась)",
                contract.Satisfaction < 50f, contract.Satisfaction.ToString());

            object party = typeof(ContractSync).GetField("Party", StaticPrivate)?.GetValue(null);
            object state = party?.GetType().GetProperty("Current")?.GetValue(party);
            var seen = state?.GetType().GetField("SeenActive")?.GetValue(state) as Dictionary<int, bool>;
            Check("одиночные контракты: TickSoloContracts вызывает NotifyChanges (снимок запомнен для тостов)",
                seen != null && (bool)state.GetType().GetField("SeenInitialized").GetValue(state)
                && seen.TryGetValue(1, out bool wasActive) && wasActive);
        }
        finally
        {
            ContractRegistry.ResetForTest();
            ContractSync.ResetNotifier();
            CompanyClient.Reset();
            CompanyRegistry.LoadFrom(new List<CompanyRecord>(), new List<PlayerBinding>(), "coop");
        }

        string root = FindRoot();
        string update = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs"));
        int guard = update.IndexOf("if (SessionController.Role == SessionRole.Off && CompanyRegistry.IsSeparate)", StringComparison.Ordinal);
        int mapTick = guard < 0 ? -1 : update.IndexOf("MapOverlayController.Tick(", guard, StringComparison.Ordinal);
        string soloBranch = guard >= 0 && mapTick > guard ? update.Substring(guard, mapTick - guard) : "";
        Check("одиночные контракты: solo-ветка TickOutsideSession зовёт TickSoloContracts и ContractBadges.Tick",
            soloBranch.Contains("TickSoloContracts();") && soloBranch.Contains("ContractBadges.Tick();"));
        int helperIdx = update.IndexOf("internal static void TickSoloContracts()", StringComparison.Ordinal);
        string helper = helperIdx < 0 ? "" : update.Substring(helperIdx, Math.Min(500, update.Length - helperIdx));
        Check("одиночные контракты: TickSoloContracts вызывает TickHost и NotifyChanges",
            helper.Contains("ContractRegistry.TickHost();") && helper.Contains("ContractSync.NotifyChanges();"));
        int hostIdx = update.IndexOf("private void TickWorldSyncs()", StringComparison.Ordinal);
        string hostBranch = hostIdx < 0 ? "" : update.Substring(hostIdx, Math.Min(2000, update.Length - hostIdx));
        Check("одиночные контракты: хостовая ветка TickWorldSyncs не потеряла ContractSync и значки",
            hostBranch.Contains("ContractSync.FlushIfDirty();") && hostBranch.Contains("ContractBadges.Tick();"));
    }

    private static void FlushJournal()
    {
        FieldInfo generationField = typeof(OpJournal).GetField("_writerGeneration", StaticPrivate);
        MethodInfo flush = typeof(OpJournal).GetMethod("FlushToDisk", StaticPrivate);
        if (generationField == null || flush == null)
        {
            return;
        }
        int generation = (int)generationField.GetValue(null);
        try
        {
            flush.Invoke(null, new object[] { generation });
        }
        catch (TargetInvocationException tie)
        {
            throw tie.InnerException;
        }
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

    private static void Check(string name, bool passed, string detail = null)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name + (detail == null ? "" : " [" + detail + "]"));
        if (!passed)
        {
            _failed++;
        }
    }
}
