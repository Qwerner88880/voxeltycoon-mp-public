using System;
using System.Collections.Generic;
using VoxelTycoonMP;

namespace SimTest;

/// <summary>Независимый учёт: что игроки просили, что выполнено и сколько денег должно остаться. Считает по самим
/// просьбам, а не по модели мира.</summary>
internal sealed class Invariants
{
    private sealed class Operation
    {
        public string Who;

        public int Company;

        public Command Command;

        public int Effects;

        public string Result;

        public long WorldSeq;
    }

    private readonly Dictionary<(string Session, long OpSeq), Operation> _operations = new();

    private readonly SortedDictionary<int, long> _money = new();

    private readonly SortedDictionary<int, long> _loans = new();

    private long _lastWorldSeq;

    private SimFailure _pending;

    public long Checks { get; private set; }

    public long Applied { get; private set; }

    public void Start(int company, long money)
    {
        _money[company] = money;
        _loans[company] = 0;
    }

    public void Asked(string session, long opSeq, string who, int company, Command command)
    {
        _operations[(session, opSeq)] = new Operation { Who = who, Company = company, Command = command };
    }

    public void Done(string session, long opSeq)
    {
        var operation = _operations[(session, opSeq)];
        if (++operation.Effects > 1)
        {
            _pending ??= new SimFailure("DOUBLE_EFFECT", $"{operation.Who}:{opSeq}", $"done {operation.Effects} times");
            return;
        }
        Applied++;
        long amount = operation.Command.Amount;
        switch (operation.Command.Op)
        {
            case "earn": _money[operation.Company] += amount; break;
            case "spend" or "spendLater": _money[operation.Company] -= amount; break;
            case "borrow": _money[operation.Company] += amount * 100; _loans[operation.Company] += amount; break;
            case "repay": _money[operation.Company] -= amount * 100; _loans[operation.Company] -= amount; break;
        }
    }

    public void Answered(string session, long opSeq, string result, long worldSeq)
    {
        Checks++;
        if (!_operations.TryGetValue((session, opSeq), out var operation) || result is not ("ok" or "rejected"))
        {
            return;
        }
        string key = $"{operation.Who}:{opSeq}";
        if (operation.Effects != (result == "ok" ? 1 : 0))
        {
            _pending ??= operation.Effects > 1 ? null : new SimFailure("WRONG_ANSWER", key, $"'{result}' after {operation.Effects} effect(s)");
        }
        if (operation.Result != null && (operation.Result != result || result == "ok" && operation.WorldSeq != worldSeq))
        {
            _pending ??= new SimFailure("ANSWER_CHANGED", key, $"{operation.Result} {operation.WorldSeq} became {result} {worldSeq}");
        }
        (operation.Result, operation.WorldSeq) = (result, worldSeq);
    }

    public void AfterEvent(MinimalWorld host)
    {
        Checks++;
        if (_pending != null)
        {
            throw _pending;
        }
        long worldSeq = OperationStreams.WorldSeq;
        if (worldSeq < _lastWorldSeq)
        {
            throw new SimFailure("WORLD_SEQ_BACK", "host", $"{worldSeq} after {_lastWorldSeq}");
        }
        _lastWorldSeq = worldSeq;
        foreach (var (company, money) in _money)
        {
            Same(MinimalWorld.Money(company), money, host);
            Same(MinimalWorld.Loans(company), _loans[company], host);
        }
    }

    public void AtTheEnd(int stillOpen)
    {
        // в модели мировой номер растёт только от выполненных команд
        if (OperationStreams.WorldSeq != Applied)
        {
            throw new SimFailure("WORLD_SEQ_COUNT", "host", $"{OperationStreams.WorldSeq} for {Applied} command(s)");
        }
        if (stillOpen != 0)
        {
            throw new SimFailure("LEFT_OPEN", "host", $"{stillOpen} command(s)");
        }
    }

    private static void Same(string key, long expected, MinimalWorld host)
    {
        long actual = host.Get(key);
        if (actual != expected || actual < 0)
        {
            throw new SimFailure("BALANCE", key, $"{actual} instead of {expected}");
        }
    }
}
