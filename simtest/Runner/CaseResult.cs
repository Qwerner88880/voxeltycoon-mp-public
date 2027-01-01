using System.Collections.Generic;

namespace SimTest;

/// <summary>Итог одного случая. Времени компьютера здесь нет, оно в timing.json.</summary>
internal sealed class CaseResult
{
    public string Case { get; init; }

    public long Seed { get; init; }

    /// <summary>passed, failed или stopped (дошли до --stop-at).</summary>
    public string Status { get; set; }

    public string Code { get; set; }

    public string Key { get; set; }

    public string Details { get; set; }

    public long FailedAtEvent { get; set; }

    public long Events { get; set; }

    public long VirtualMs { get; set; }

    public long Checks { get; set; }

    public long Inputs { get; set; }

    public SortedDictionary<string, long> Counters { get; set; }

    public string TraceSha256 { get; set; }

    public string Replay { get; set; }

    public IReadOnlyCollection<string> LastActions { get; set; }
}
