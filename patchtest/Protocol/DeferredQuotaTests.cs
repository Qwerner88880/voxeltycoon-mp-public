using System;
using System.Collections;
using System.Reflection;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// T-16: общий cap защищает хост, а per-peer cap не даёт одному пиру
// занять всю очередь deferred-команд и заблокировать остальных.
internal static class DeferredQuotaTests
{
    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- Deferred per-peer quota --");
        try
        {
            CheckQuota();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  deferred quota suite crashed: " + ex);
            return 1;
        }
    }

    private static bool Enqueue(int peerKey, long seq, float at)
    {
        var msg = new NetMessage
        {
            Type = MsgType.Hello,
            JoinNonce = "deferred-quota-" + peerKey,
            OpSeq = seq
        };
        return ModEntry.EnqueueDeferredCommand("{\"quota\":" + seq + "}", msg, peerKey, at);
    }

    private static int CountFor(IList list, int peerKey)
    {
        int count = 0;
        foreach (object command in list)
        {
            FieldInfo peerField = command.GetType().GetField("PeerKey",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (peerField != null && (int)peerField.GetValue(command) == peerKey)
            {
                count++;
            }
        }
        return count;
    }

    private static void CheckQuota()
    {
        const int peerA = 88011;
        const int peerB = 88012;
        FieldInfo listField = typeof(ModEntry).GetField("_deferredCommands",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check("QUOTA: deferred queue field found", listField != null);
        if (listField == null)
        {
            return;
        }
        var list = (IList)listField.GetValue(null);
        var saved = new ArrayList();
        foreach (object item in list)
        {
            saved.Add(item);
        }
        try
        {
            list.Clear();
            Check("QUOTA: per-peer cap is 16 (within 8..16)",
                ModEntry.DeferredCommandPeerCap == 16);
            for (int i = 0; i < ModEntry.DeferredCommandPeerCap; i++)
            {
                Check("QUOTA: peer A command " + (i + 1) + " accepted",
                    Enqueue(peerA, 1000 + i, 10f + i));
            }
            Check("QUOTA: peer A filled exactly its quota",
                list.Count == ModEntry.DeferredCommandPeerCap
                && CountFor(list, peerA) == ModEntry.DeferredCommandPeerCap);

            Check("QUOTA: next command from full peer A is rejected",
                !Enqueue(peerA, 1100, 30f));
            Check("QUOTA: rejected command did not enter queue",
                list.Count == ModEntry.DeferredCommandPeerCap
                && CountFor(list, peerA) == ModEntry.DeferredCommandPeerCap);

            Check("QUOTA: peer B is still accepted while A is full",
                Enqueue(peerB, 2000, 31f));
            Check("QUOTA: B has its own slot",
                list.Count == ModEntry.DeferredCommandPeerCap + 1
                && CountFor(list, peerB) == 1);

            // Завершение/TTL/ретрай удаляют запись из того же списка; после
            // удаления одной A-записи её слот должен снова приниматься.
            int removed = -1;
            for (int i = 0; i < list.Count; i++)
            {
                object command = list[i];
                FieldInfo peerField = command.GetType().GetField("PeerKey",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (peerField != null && (int)peerField.GetValue(command) == peerA)
                {
                    removed = i;
                    break;
                }
            }
            Check("QUOTA: pending A entry found for slot release", removed >= 0);
            if (removed >= 0)
            {
                list.RemoveAt(removed);
            }
            Check("QUOTA: completed/expired A entry freed a slot",
                Enqueue(peerA, 1200, 40f));
            Check("QUOTA: A is at cap again and B still has its own entry",
                list.Count == ModEntry.DeferredCommandPeerCap + 1
                && CountFor(list, peerA) == ModEntry.DeferredCommandPeerCap
                && CountFor(list, peerB) == 1);
        }
        finally
        {
            list.Clear();
            foreach (object item in saved)
            {
                list.Add(item);
            }
        }
    }
}
