using System;
using System.Collections.Generic;
using System.Linq;

namespace SimTest;

/// <summary>Полное сравнение двух копий мира по ключам, а не по суммам: сразу видно, что именно разошлось.</summary>
internal static class CanonicalState
{
    internal sealed record Difference(string Key, string Host, string Guest);

    public static Difference FirstDifference(IReadOnlyDictionary<string, long> host, IReadOnlyDictionary<string, long> guest)
    {
        foreach (string key in host.Keys.Union(guest.Keys).OrderBy(key => key, StringComparer.Ordinal))
        {
            bool onHost = host.TryGetValue(key, out long right);
            bool onGuest = guest.TryGetValue(key, out long mine);
            if (onHost != onGuest || right != mine)
            {
                return new Difference(key, onHost ? right.ToString() : "nothing", onGuest ? mine.ToString() : "nothing");
            }
        }
        return null;
    }
}
