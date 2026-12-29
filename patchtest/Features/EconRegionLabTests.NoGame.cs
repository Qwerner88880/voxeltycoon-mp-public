using System;
using System.IO;

namespace PatchTest;

// Проверки, которым не нужны файлы игры: их же собирает hosttest и запускает GitHub.
internal static partial class EconRegionLabTests
{
    /// <summary>Только проверки этого файла; полный набор — Run().</summary>
    public static int RunWithoutGame()
    {
        _failed = 0;
        Region_SourceGuardOrder();
        Lab_SourceGuardAndUncoveredOrder();
        return _failed;
    }

    private static int _failed;

    private static void Check(string name, bool passed, string detail = null)
    {
        Console.WriteLine((passed ? "PASS " : "FAIL ") + name + (detail != null ? " :: " + detail : ""));
        if (!passed) _failed++;
    }

    // Source-level: State != Visible стоит после ветки Unlocked и ДО ChargeRegionPrice/UnlockRegion.
    private static void Region_SourceGuardOrder()
    {
        string economy = ReadSource("src", "VoxelTycoonMP", "Economy", "EconomyIntents.cs");
        string body = Slice(economy,
            "private static void ApplyRegionUnlock(NetMessage msg)",
            "private static Region FindRegion(");
        int unlockedBranch = body.IndexOf("if (region.State == RegionState.Unlocked)", StringComparison.Ordinal);
        int visibleGuard = body.IndexOf("region.State != RegionState.Visible", StringComparison.Ordinal);
        int reject = visibleGuard >= 0
            ? body.IndexOf("MpOpContext.Reject(\"no_region\")", visibleGuard, StringComparison.Ordinal)
            : -1;
        int price = body.IndexOf("ChargeRegionPrice(", StringComparison.Ordinal);
        int unlock = body.IndexOf("regionManager.UnlockRegion(region)", StringComparison.Ordinal);
        Console.WriteLine($"E-09 source order: unlocked={unlockedBranch} guard={visibleGuard} reject={reject} price={price} unlock={unlock}");
        Check("E-09 source: ветка Unlocked (вторая лицензия) остаётся ДО проверки Visible",
            unlockedBranch >= 0 && visibleGuard > unlockedBranch);
        Check("E-09 source: State != Visible -> Reject(\"no_region\") ДО ChargeRegionPrice и UnlockRegion",
            visibleGuard > 0 && reject > visibleGuard && reject < price && price < unlock);
    }

    // Source-level: 0 отклоняется до поиска/сеттера; null никогда не уходит в Lab.Research;
    // необратимая мутация помечена NoteUncovered ДО сеттера (Failed -> taint, не пустой откат).
    private static void Lab_SourceGuardAndUncoveredOrder()
    {
        string economy = ReadSource("src", "VoxelTycoonMP", "Economy", "EconomyIntents.cs");
        string body = Slice(economy,
            "private static void ApplyLabResearch(NetMessage msg)",
            "public static void SendAllLabResearch()");
        int zero = body.IndexOf("if (msg.ResearchId == 0)", StringComparison.Ordinal);
        int zeroReject = body.IndexOf("MpOpContext.Reject(\"research_not_unlocked\")", StringComparison.Ordinal);
        int lookup = body.IndexOf("Research research = null;", StringComparison.Ordinal);
        int nullGuard = body.IndexOf("if (research == null)", StringComparison.Ordinal);
        int uncovered = body.IndexOf("MutationJournal.NoteUncovered(\"lab research; not invertible\")", StringComparison.Ordinal);
        int setter = body.IndexOf("lab.Research = research;", StringComparison.Ordinal);
        Console.WriteLine($"E-10 source order: zero={zero} reject={zeroReject} lookup={lookup} nullGuard={nullGuard} uncovered={uncovered} setter={setter}");
        Check("E-10 source: ResearchId==0 обрабатывается ДО поиска исследования и сеттера",
            zero >= 0 && zeroReject > zero && zeroReject < lookup && lookup < setter);
        Check("E-10 source: null не уходит в Lab.Research (guard research == null перед сеттером)",
            nullGuard > lookup && nullGuard < setter);
        Check("E-10 source: NoteUncovered(\"lab research; not invertible\") стоит ДО lab.Research = research",
            uncovered >= 0 && uncovered < setter);
    }

    // ================= helpers =================

    private static string ReadSource(params string[] parts)
    {
        string root = FindRoot();
        foreach (string part in parts)
        {
            root = Path.Combine(root, part);
        }
        return File.ReadAllText(root).Replace("\r\n", "\n");
    }

    private static string Slice(string text, string startMarker, string endMarker)
    {
        int start = text.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        int end = text.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
        return end < 0 ? text.Substring(start) : text.Substring(start, end - start);
    }

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd"))) return folder;
            folder = Directory.GetParent(folder)?.FullName;
        }
        throw new InvalidOperationException("repo root not found");
    }
}
