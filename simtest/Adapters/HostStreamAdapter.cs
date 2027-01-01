using VoxelTycoonMP;

namespace SimTest;

/// <summary>Вызывает настоящие методы OperationStreams и записывает их ответы. Сам ничего не решает.</summary>
internal sealed class HostStreamAdapter(Trace trace)
{
    public bool Register(int peer, string nonce, string owner)
    {
        bool ok = OperationStreams.RegisterPeer(peer, nonce, 0, owner);
        trace.Write("register", ("peer", peer), ("session", nonce), ("ok", ok));
        return ok;
    }

    public OperationStreams.Verdict Begin(int peer, string nonce, long opSeq, string content, out long worldSeq)
    {
        var verdict = OperationStreams.Begin(peer, nonce, opSeq, OperationStreams.HashOf(content), out worldSeq);
        trace.Write("begin", ("session", nonce), ("opSeq", opSeq), ("verdict", verdict.ToString()), ("worldSeq", worldSeq));
        return verdict;
    }

    public long Complete(int peer, string nonce, long opSeq, bool applied, int reason)
    {
        OperationStreams.Complete(peer, nonce, opSeq, applied, out long worldSeq, reason);
        trace.Write("complete", ("session", nonce), ("opSeq", opSeq), ("applied", applied), ("worldSeq", worldSeq));
        return worldSeq;
    }
}
