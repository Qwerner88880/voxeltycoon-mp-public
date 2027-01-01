using System.Collections.Generic;

namespace SimTest;

/// <summary>Сообщение между хостом и гостем. Меняемых данных внутри нет: стороны не видят памяти друг друга.
/// Attempt различает доставки; команда при повторе сохраняет OpSeq и содержание.</summary>
internal sealed record SimFrame(string Kind, bool ToHost, string Guest, int Connection, string Session, long OpSeq)
{
    public long Attempt { get; init; }

    public string Content { get; init; }

    public Command Command { get; init; }

    public long WorldSeq { get; init; }

    public string Result { get; init; }

    public int Reason { get; init; }

    public IReadOnlyList<KeyValuePair<string, long>> Changes { get; init; }

    /// <summary>Двоичный пакет мода; сеть отправляет его копию.</summary>
    public byte[] Bytes { get; init; }
}

/// <summary>Что игрок просит сделать в маленькой модели мира.</summary>
internal sealed record Command(string Op, long Amount, int Cell)
{
    public string Text => $"{Op}:{Amount}:{Cell}";
}
