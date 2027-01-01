using System.Collections.Generic;
using System.Linq;

namespace SimTest;

/// <summary>Какие сообщения потеряет приложение. Обязательное правило, которое ни разу не сработало, — провал:
/// иначе случай «прошёл» без своего сбоя.</summary>
internal sealed class FaultPlan
{
    private sealed class Rule
    {
        public string Kind;

        public string Guest;

        public long OpSeq;

        public int Occurrence;

        public bool Optional;

        public int Seen;

        public bool Fired;
    }

    private readonly List<Rule> _rules = new();

    public int Fired { get; private set; }

    public void Drop(string kind, string guest, long opSeq, int occurrence, bool optional)
    {
        _rules.Add(new Rule { Kind = kind, Guest = guest, OpSeq = opSeq, Occurrence = occurrence, Optional = optional });
    }

    public bool Takes(SimFrame frame)
    {
        foreach (var rule in _rules)
        {
            if (rule.Kind != frame.Kind || rule.Guest != frame.Guest || rule.OpSeq != frame.OpSeq || ++rule.Seen != rule.Occurrence)
            {
                continue;
            }
            rule.Fired = true;
            Fired++;
            _rules.Remove(rule);
            return true;
        }
        return false;
    }

    public void CheckAllFired()
    {
        var idle = _rules.FirstOrDefault(rule => !rule.Optional && !rule.Fired);
        if (idle != null)
        {
            throw new SimFailure("FAULT_NOT_FIRED", $"{idle.Guest}:{idle.Kind}:{idle.OpSeq}", $"seen {idle.Seen} of {idle.Occurrence}");
        }
    }
}
