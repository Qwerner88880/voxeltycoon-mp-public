using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using VoxelTycoon.Serialization;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// VT205-11/12/22: детерминированные поведенческие тесты без Unity —
// ремонт оборванного хвоста OpJournal без потери истории >4096 записей,
// вытеснение сфлешенных записей по символьному пределу без ResetWorld,
// отказ от многомегабайтного неиспользуемого Reason команды и
// коллизия имён TransferCopies с пользовательским <slot>_nettx<N>.sav.
internal static class JournalRepairTests
{
    private static int _failed;

    private const BindingFlags NonPublicStatic = BindingFlags.Static | BindingFlags.NonPublic;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Journal repair / retained cap / transfer copies (VT205-11/12/22) --");
        try
        {
            CheckRepairKeepsAllValidEntries();
            CheckRetainedCapEvictsFlushedEntries();
            CheckOversizedCommandReason();
            CheckTransferCopyCollision();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  journal repair suite crashed: " + ex);
            return 1;
        }
        finally
        {
            try
            {
                ResetJournalState(null);
            }
            catch (Exception ex)
            {
                Console.WriteLine("  note: journal state cleanup failed: " + ex.Message);
            }
        }
    }

    private static string EncodeLine(long seq, string json)
    {
        string escaped = json.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        return "{\"s\":" + seq + ",\"j\":\"" + escaped + "\"}";
    }

    private static void ResetJournalState(string journalPath)
    {
        SetField("_running", 0);
        SetField("_writerGeneration", GetField<int>("_writerGeneration") + 1);
        SetField("_journalPath", journalPath);
        SetField("_flushedThroughSeq", 0L);
        SetField("_pendingTruncateSeq", 0L);
        SetField("_retainedChars", 0L);
        ((IList)GetRawField("_committed")).Clear();
        var signal = (AutoResetEvent)GetRawField("_flushSignal");
        signal.Reset();
    }

    private static FieldInfo Field(string name)
    {
        FieldInfo field = typeof(OpJournal).GetField(name, NonPublicStatic);
        if (field == null)
        {
            throw new MissingFieldException("OpJournal." + name);
        }
        return field;
    }

    private static object GetRawField(string name) => Field(name).GetValue(null);

    private static T GetField<T>(string name) => (T)GetRawField(name);

    private static void SetField(string name, object value) => Field(name).SetValue(null, value);

    private static void CheckRepairKeepsAllValidEntries()
    {
        string path = Path.Combine(Path.GetTempPath(), "vtmp-journal-repair-" + Guid.NewGuid().ToString("N") + ".opsjournal");
        try
        {
            const int validCount = 5000;
            var lines = new List<string>(validCount + 1);
            for (int seq = 1; seq <= validCount; seq++)
            {
                lines.Add(EncodeLine(seq, "{\"a\":" + seq + "}"));
            }
            File.WriteAllLines(path, lines, new UTF8Encoding(false));
            // оборванная крашем последняя строка без '\n' (seq 5001 так и не дописан)
            using (var append = new FileStream(path, FileMode.Append, FileAccess.Write))
            {
                byte[] torn = Encoding.UTF8.GetBytes("{\"s\":5001,\"j\":\"{\\\"a\\\":5001");
                append.Write(torn, 0, torn.Length);
            }
            Check("VT205-11: prepared 5000 valid entries + torn tail (" + new FileInfo(path).Length + " bytes)",
                new FileInfo(path).Length > 0);

            ResetJournalState(path);
            MethodInfo loadTail = typeof(OpJournal).GetMethod("LoadTailFromDiskLocked", NonPublicStatic);
            Check("VT205-11: LoadTailFromDiskLocked hook found", loadTail != null);
            if (loadTail == null)
            {
                return;
            }
            try
            {
                loadTail.Invoke(null, new object[] { path });
            }
            catch (TargetInvocationException tie)
            {
                throw tie.InnerException;
            }

            string[] afterRepair = File.ReadAllLines(path);
            Check("VT205-11: repair keeps ALL 5000 valid records on disk (torn tail only truncated)",
                afterRepair.Length == validCount);
            Check("VT205-11: disk prefix is byte-identical, first/last seq preserved",
                afterRepair.Length == validCount && afterRepair[0] == lines[0] && afterRepair[validCount - 1] == lines[validCount - 1]);
            Check("VT205-11: ring holds the last 4096 entries (seq 905..5000)",
                OpJournal.FirstCommittedSeq == 905 && OpJournal.LastCommittedSeq == validCount);
            Check("VT205-11: ReplayCoversFrom(0) is true after repair (early history not lost)",
                OpJournal.ReplayCoversFrom(0));
            Check("VT205-11: ReplayCoversFrom(904) is true (boundary continues at 905)",
                OpJournal.ReplayCoversFrom(904));

            List<string> afterSaved = OpJournal.LoadDiskEntriesAfter(0);
            Check("VT205-11: LoadDiskEntriesAfter(0) returns all 5000 valid operations",
                afterSaved.Count == validCount && afterSaved[0] == "{\"a\":1}" && afterSaved[validCount - 1] == "{\"a\":5000}");
            List<string> afterMid = OpJournal.LoadDiskEntriesAfter(100);
            Check("VT205-11: replay after a mid-save seq returns the remaining 4900 operations",
                afterMid.Count == validCount - 100 && afterMid[0] == "{\"a\":101}");
            List<string> afterLast = OpJournal.LoadDiskEntriesAfter(validCount - 1);
            Check("VT205-11: replay after 4999 returns only seq 5000",
                afterLast.Count == 1 && afterLast[0] == "{\"a\":5000}");
            Check("VT205-11: no torn line survives the repair (file ends with newline)",
                File.ReadAllBytes(path)[File.ReadAllBytes(path).Length - 1] == (byte)'\n');
        }
        finally
        {
            try { ResetJournalState(null); } catch (Exception) { }
            try { File.Delete(path); } catch (Exception) { }
        }
    }

    private static void CheckRetainedCapEvictsFlushedEntries()
    {
        string path = Path.Combine(Path.GetTempPath(), "vtmp-journal-cap-" + Guid.NewGuid().ToString("N") + ".opsjournal");
        try
        {
            File.WriteAllText(path, string.Empty);
            ResetJournalState(path);
            SetField("_running", 1);
            string payload = new string('x', 3_500_000);
            const int count = 12;
            for (int seq = 1; seq <= count; seq++)
            {
                string json = "{\"Type\":1,\"Reason\":\"" + payload + "\"}";
                OpJournal.Append(seq, json);
                // писатель успел сфлешить запись (в тесте его нет — отмечаем вручную)
                SetField("_flushedThroughSeq", (long)seq);
            }
            Check("VT205-12: 12 x ~3.5 MiB appends keep journal running (no ResetWorld)",
                GetField<int>("_running") == 1);
            Check("VT205-12: journal file survives the retained-cap pressure", File.Exists(path));
            Check("VT205-12: tail is still committed (LastCommittedSeq == 12)",
                OpJournal.LastCommittedSeq == count);
            long first = OpJournal.FirstCommittedSeq;
            Check("VT205-12: oldest FLUSHED entries were evicted, ring stays contiguous (first == 4)",
                first == 4);
            long retained = GetField<long>("_retainedChars");
            Check("VT205-12: retained chars stay within the 32 MiB cap (" + retained + ")",
                retained <= 32L * 1024 * 1024 && retained > 0);
            var entries = (IList)GetRawField("_committed");
            bool contiguous = entries.Count == count - 4 + 1;
            long seqCheck = first;
            for (int i = 0; contiguous && i < entries.Count; i++, seqCheck++)
            {
                object entry = entries[i];
                long seq = (long)entry.GetType().GetField("Seq").GetValue(entry);
                contiguous = seq == seqCheck;
            }
            Check("VT205-12: committed ring has no seq hole after eviction", contiguous);
        }
        finally
        {
            try { ResetJournalState(null); } catch (Exception) { }
            try { File.Delete(path); } catch (Exception) { }
        }
    }

    private static void CheckOversizedCommandReason()
    {
        var oversized = new NetMessage
        {
            Type = MsgType.RenameIntent,
            RenameName = "ok",
            Reason = new string('x', ModEntry.MaxCommandReasonChars + 1)
        };
        Check("VT205-12: RenameIntent with Reason over the cap is refused by the dispatch predicate",
            ModEntry.HasOversizedCommandReason(oversized));
        var atCap = new NetMessage
        {
            Type = MsgType.RenameIntent,
            RenameName = "ok",
            Reason = new string('x', ModEntry.MaxCommandReasonChars)
        };
        Check("VT205-12: RenameIntent with Reason at the cap is still accepted",
            !ModEntry.HasOversizedCommandReason(atCap));
        var noReason = new NetMessage
        {
            Type = MsgType.RenameIntent,
            RenameName = "ok"
        };
        Check("VT205-12: RenameIntent without Reason is accepted",
            !ModEntry.HasOversizedCommandReason(noReason));
        var nonCommand = new NetMessage
        {
            Type = MsgType.AdmissionDenied,
            Reason = new string('x', ModEntry.MaxCommandReasonChars + 1)
        };
        Check("VT205-12: non-command service messages are outside the command Reason cap",
            !ModEntry.HasOversizedCommandReason(nonCommand));
        Check("VT205-12: dispatch cap constant is bounded (<= 4096 chars)",
            ModEntry.MaxCommandReasonChars > 0 && ModEntry.MaxCommandReasonChars <= 4096);
    }

    private static void ClearTransferCopiesState()
    {
        Type type = typeof(TransferCopies);
        foreach (string name in new[] { "_byFilename", "_transferRefs" })
        {
            object dict = type.GetField(name, NonPublicStatic).GetValue(null);
            dict.GetType().GetMethod("Clear").Invoke(dict, null);
        }
        ((IList)type.GetField("_created", NonPublicStatic).GetValue(null)).Clear();
        type.GetField("_counter", NonPublicStatic).SetValue(null, 0);
    }

    private static void CheckTransferCopyCollision()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vtmp_transfercopy_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Func<string> previousHook = NetCopyMarker.SavesDirectory;
        try
        {
            NetCopyMarker.SavesDirectory = () => folder;
            ClearTransferCopiesState();
            string slotName = "world.sav";
            string userCopyName = "world_nettx1.sav";
            string slotPath = Path.Combine(folder, slotName);
            string userCopyPath = Path.Combine(folder, userCopyName);
            File.WriteAllText(slotPath, "HOST-SAVE");
            File.WriteAllText(userCopyPath, "USER-COPY");

            var metadata = new ExtendedSaveMetadata { Filename = slotName };
            string created = TransferCopies.CreateWithWriter(metadata,
                (s, name) => File.WriteAllText(Path.Combine(folder, name), "HOST-SAVE"));
            Check("VT205-22: Create skips the occupied user copy name and returns a unique name",
                created == "world_nettx2.sav");
            Check("VT205-22: existing user <slot>_nettx1.sav is not overwritten",
                File.ReadAllText(userCopyPath) == "USER-COPY");
            string createdPath = Path.Combine(folder, created ?? "");
            Check("VT205-22: the new copy has the host save contents",
                created != null && File.Exists(createdPath) && File.ReadAllText(createdPath) == "HOST-SAVE");
            Check("VT205-22: only our copy is registered in NetCopyMarker (user copy not marked)",
                created != null && NetCopyMarker.IsMarked(created) && !NetCopyMarker.IsMarked(userCopyName));

            string pathForSlot = TransferCopies.PathFor(slotName);
            Check("VT205-22: PathFor resolves to our created copy",
                pathForSlot == createdPath);
            TransferCopies.Release(pathForSlot);
            Check("VT205-22: Release deletes our own copy only",
                !File.Exists(createdPath) && File.Exists(userCopyPath) && File.ReadAllText(userCopyPath) == "USER-COPY");
            Check("VT205-22: our marker entry is gone, user copy still unmarked",
                created != null && !NetCopyMarker.IsMarked(created) && !NetCopyMarker.IsMarked(userCopyName));

            // прямой Release по пути пользовательской копии не должен её удалять
            TransferCopies.Release(userCopyPath);
            Check("VT205-22: Release on a non-owned _nettx path leaves the user file intact",
                File.Exists(userCopyPath) && File.ReadAllText(userCopyPath) == "USER-COPY");

            // следующий Create снова обходит занятое имя и создаёт новую собственную копию
            string created2 = TransferCopies.CreateWithWriter(metadata,
                (s, name) => File.WriteAllText(Path.Combine(folder, name), "HOST-SAVE"));
            string created2Path = Path.Combine(folder, created2 ?? "");
            Check("VT205-22: subsequent Create still picks a fresh unique name",
                created2 != null && created2 != userCopyName && created2 != created
                && File.Exists(created2Path) && File.ReadAllText(created2Path) == "HOST-SAVE");
            TransferCopies.Release(created2Path);
            Check("VT205-22: after second Release the user copy is still intact",
                File.Exists(userCopyPath) && File.ReadAllText(userCopyPath) == "USER-COPY"
                && !File.Exists(created2Path));
        }
        finally
        {
            NetCopyMarker.SavesDirectory = previousHook;
            try { ClearTransferCopiesState(); } catch (Exception) { }
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }
    }
}
