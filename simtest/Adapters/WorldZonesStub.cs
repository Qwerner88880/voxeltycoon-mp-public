namespace VoxelTycoonMP;

/// <summary>Замена участков мира: TouchedCells здесь проверяется только по высотам, поэтому участок один, а сумма
/// не считается. Настоящие отпечатки проверяет patchtest --link-check.</summary>
internal static class WorldZones
{
    public struct Acc
    {
        public ulong Sum;

        public int Count;
    }

    public static int ZoneKey(int x, int z) => 0;
}

internal sealed class LinkDigest
{
    public static ulong Chain(ulong hash, long value) => 0;

    public void AddPart(int part, WorldZones.Acc sum)
    {
    }
}
