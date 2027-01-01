namespace SimTest;

/// <summary>Свой генератор (SplitMix64): System.Random в разных версиях .NET выдаёт разное.
/// Меняете порядок или алгоритм — поднимите Version, старые записи тогда не сравниваются.</summary>
internal sealed class SimRandom(ulong seed)
{
    public const int Version = 1;

    private ulong _state = seed;

    /// <summary>Целое от 0 до max - 1.</summary>
    public int Next(int max)
    {
        _state += 0x9E3779B97F4A7C15UL;
        ulong mixed = _state;
        mixed = (mixed ^ (mixed >> 30)) * 0xBF58476D1CE4E5B9UL;
        mixed = (mixed ^ (mixed >> 27)) * 0x94D049BB133111EBUL;
        return (int)((mixed ^ (mixed >> 31)) % (ulong)max);
    }
}
