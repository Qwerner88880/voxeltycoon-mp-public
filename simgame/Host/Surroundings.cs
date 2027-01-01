using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Unity.Services.Analytics;
using VoxelTycoon.AssetManagement;

namespace SimGame;

// Что у каждого прогона своё: папка модов. Папка самой игры только читается
internal static class Surroundings
{
    // Игра берёт моды из своей папки Content — там стоит мод игрока, а проверяется другой
    public static void UseMods(string folder)
    {
        var field = typeof(PackFetcher).GetFields(BindingFlags.Static | BindingFlags.NonPublic).Single(f => f.FieldType == typeof(DirectoryInfo));
        field.SetValue(null, new DirectoryInfo(folder));
    }

    // Steam и статистика издателя в прогонах выключены: первому не с чем говорить, второй нечего отправлять.
    // Загружая мир, игра снимает все правки Harmony, поэтому вызывается перед каждой сценой
    public static void Silence()
    {
        var harmony = new Harmony("simgame.silence");
        var game = typeof(VoxelTycoon.Company).Assembly;
        foreach (string name in new[] { "VoxelTycoon.Analytics.AnalyticsManager", "VoxelTycoon.Integrations.Steam.SteamManager", "VoxelTycoon.AssetManagement.SteamWorkshopHelper" })
        {
            // игра 0.89 зовёт Steam каждый кадр и на выходе, не глядя, поднялся ли он
            foreach (string step in new[] { "OnInitialize", "OnUpdate", "OnDeinitialize", "StartPlaytimeTracking", "StopPlaytimeTracking" })
            {
                var method = AccessTools.DeclaredMethod(game.GetType(name, true), step);
                if (method != null)
                {
                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(Surroundings), nameof(Skip)));
                }
            }
        }
        // игра обращается к службе без проверок, поэтому она есть, но не включена: записи она пропускает
        var instance = AccessTools.Field(typeof(AnalyticsService), "m_Instance");
        var empty = FormatterServices.GetUninitializedObject(instance.FieldType);
        GC.SuppressFinalize(empty);
        instance.SetValue(null, empty);
    }

    private static bool Skip() => false;
}
