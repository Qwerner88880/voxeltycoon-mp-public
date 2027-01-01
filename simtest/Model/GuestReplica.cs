using System.Collections.Generic;

namespace SimTest;

/// <summary>Гость: свои номера команд, свои ожидания и своя копия мира, собранная только из сообщений хоста.</summary>
internal sealed class GuestReplica(string name, int company)
{
    public readonly Dictionary<string, long> Values = new();

    public readonly SortedDictionary<long, Command> Waiting = new();

    public string Name => name;

    public int Company => company;

    public int Peer;

    public string Session;

    public string Owner;

    public int Connection;

    public long DelayMs;

    public long LastOpSeq;

    public long WorldSeq;

    public bool HasWorld;

    public void TakeBaseline(SimFrame frame)
    {
        Values.Clear();
        Take(frame);
        HasWorld = true;
    }

    public void TakeChange(SimFrame frame)
    {
        if (frame.WorldSeq <= WorldSeq)
        {
            throw new SimFailure("WORLD_SEQ_BACK", name, $"{frame.WorldSeq} after {WorldSeq}");
        }
        Take(frame);
    }

    private void Take(SimFrame frame)
    {
        foreach (var change in frame.Changes)
        {
            Values[change.Key] = change.Value;
        }
        WorldSeq = frame.WorldSeq;
    }
}
