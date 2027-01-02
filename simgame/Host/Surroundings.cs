using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Unity.Services.Analytics;
using VoxelTycoon;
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
    // Накладываются один раз: наша копия Harmony снимает вместе с миром только чужие правки (Patcher, Hasten)
    public static void Silence()
    {
        if (_silenced) return;
        _silenced = true;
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
        foreach (string name in Timed)
        {
            int dot = name.LastIndexOf('.');
            foreach (var method in AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name.Substring(0, dot))).Where(t => t != null)
                .SelectMany(t => t.GetMethods(AccessTools.all | BindingFlags.DeclaredOnly)).Where(m => m.Name == name.Substring(dot + 1) && !m.ContainsGenericParameters && m.GetMethodBody() != null).ToArray())
            {
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(Surroundings), nameof(Enter)), finalizer: new HarmonyMethod(typeof(Surroundings), nameof(Exit)));
            }
        }
        Smaller.Patch(harmony);
        Models.Shorten(harmony, new HarmonyMethod(typeof(Surroundings), nameof(Skip)));
        // рисует готовый интерфейс на экран; сами окна и их раскладка от этого не зависят
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.UI.UIRenderer), "Render"), prefix: new HarmonyMethod(typeof(Surroundings), nameof(Skip)));
        Unseen.Skip(harmony, new HarmonyMethod(typeof(Surroundings), nameof(Skip)));
        // в меню игра заранее открывает все картинки и звуки; каждую всё равно открывает и тот, кому она понадобилась
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.Utils.RHelper), "LoadAll", Type.EmptyTypes), prefix: new HarmonyMethod(typeof(Surroundings), nameof(Skip)));
        foreach (var texts in new[] { typeof(VoxelTycoon.AssetLoading.Handlers.JsonAssetHandler), typeof(VoxelTycoon.Localization.AssetLoading.StringsAssetHandler) })
        {
            harmony.Patch(AccessTools.DeclaredMethod(texts, "Import"), prefix: new HarmonyMethod(typeof(Surroundings), nameof(Spoken)));
        }
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.Serialization.SaveSerializer), "ReadBodyData"), prefix: new HarmonyMethod(typeof(Surroundings), nameof(ReadsBody)), postfix: new HarmonyMethod(typeof(Surroundings), nameof(HasRead)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.Serialization.SaveSerializer), "WriteBodyData"), transpiler: new HarmonyMethod(typeof(Surroundings), nameof(SmallBuffer)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(WorldManager), "Read"), prefix: new HarmonyMethod(typeof(Surroundings), nameof(SizeWorld)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(CoverManager), "Read"), prefix: new HarmonyMethod(typeof(Surroundings), nameof(SizeCover)));
        harmony.Patch(AccessTools.DeclaredConstructor(typeof(VoxelTycoon.Serialization.StateBinaryReader), new[] { typeof(Stream), typeof(bool) }), prefix: new HarmonyMethod(typeof(Surroundings), nameof(Whole)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.AssetLoading.Handlers.NamesAssetHandler), "Import"), prefix: new HarmonyMethod(typeof(Surroundings), nameof(Named)));
        harmony.Patch(AccessTools.DeclaredMethod(typeof(VoxelTycoon.Buildings.StorageNetworkBuilding), "RegisterConnector"), postfix: new HarmonyMethod(typeof(Engine.Loop), nameof(Engine.Loop.Rouse)));
        // игра обращается к службе без проверок, поэтому она есть, но не включена: записи она пропускает
        var instance = AccessTools.Field(typeof(AnalyticsService), "m_Instance");
        var empty = FormatterServices.GetUninitializedObject(instance.FieldType);
        GC.SuppressFinalize(empty);
        instance.SetValue(null, empty);
    }

    private static bool Skip() => false;

    // Поиск пути у игры один на все миры и помнит последнюю дорогу, а та — весь прежний мир. Новый такой же не помнит ничего:
    // перед каждым поиском игра и сама начинает с чистого
    public static void Forget()
    {
        Engine.Loop.Forget();
        foreach (var finder in new[] { typeof(VoxelTycoon.Tracks.Roads.CarPathfinder), typeof(VoxelTycoon.Tracks.Rails.TrainPathfinder), typeof(VoxelTycoon.Tracks.RoutePathfinder) })
        {
            AccessTools.PropertySetter(finder, "Current").Invoke(null, new[] { Activator.CreateInstance(finder, true) });
        }
    }

    // Списки имён городов и людей на трёх десятках языков: игра сортирует каждый по правилам языка, а оставляет себе только
    // название списка. Выбранный язык она читает ещё раз, когда имя понадобилось
    private static bool Named(VoxelTycoon.AssetLoading.AssetInfo assetInfo, ref object __result)
    {
        var list = VoxelTycoon.AssetLoading.AssetHandler.LoadData<Newtonsoft.Json.Linq.JObject>(assetInfo);
        Newtonsoft.Json.Linq.JToken Of(string name) => list.GetValue(name, StringComparison.OrdinalIgnoreCase);
        // такому списку место в разборе самой игры: она о нём предупредит
        if (Of("DisplayName") == null || Of("StationDirectionSuffixes") is not Newtonsoft.Json.Linq.JArray { Count: 8 }) return true;
        __result = new NamesProvider.Names(assetInfo.Id, assetInfo.FilePath, (string)Of("DisplayName")) { Hidden = (bool?)Of("Hidden") ?? false };
        return false;
    }

    // Игра держит в памяти тексты всех двадцати с лишним языков, а показывает один; недостающее берёт из английского.
    // Список языков остаётся полным, пустыми у чужих становятся только сами тексты
    private static bool Spoken(VoxelTycoon.AssetLoading.AssetInfo assetInfo, ref object __result)
    {
        // тексты самой игры лежат в fr.strings.json, тексты мода — в mp-fr.strings
        string language = Path.GetFileName(assetInfo.FilePath);
        int dot = language.IndexOf(".strings", StringComparison.Ordinal);
        if (dot < 0 || UnityEngine.Application.systemLanguage != UnityEngine.SystemLanguage.English) return true;
        language = language.Substring(0, dot);
        if (language.StartsWith("mp-", StringComparison.Ordinal)) language = language.Substring(3);
        if (language.StartsWith("en", StringComparison.Ordinal) || Manager<Settings>.Current.LocaleOverride.Value is { } chosen && chosen.EndsWith("/" + language + ".locale", StringComparison.Ordinal)) return true;
        __result = assetInfo.FilePath.EndsWith(".json", StringComparison.Ordinal) ? new Newtonsoft.Json.Linq.JObject() : null;
        return false;
    }

    // Сжатое сохранение игра читает по байту, и каждый байт проходит через распаковщик. Здесь оно распаковано сразу
    private static bool _packed, _whole, _silenced;

    private static void Whole(ref Stream input)
    {
        if (!_packed || input is not K4os.Compression.LZ4.Streams.LZ4DecoderStream) return;
        _packed = false;
        // распакованное копится вне памяти игры: там от растущего вдвое буфера навсегда оставалось место под три таких мира
        int size = 0, room = 8 << 20;
        var memory = Marshal.AllocHGlobal(room);
        var part = new byte[1 << 16];
        for (int got; (got = input.Read(part, 0, part.Length)) > 0; size += got)
        {
            if (size + got > room) memory = Marshal.ReAllocHGlobal(memory, (IntPtr)(room *= 2));
            Marshal.Copy(part, 0, memory + size, got);
        }
        var whole = new byte[size];
        Marshal.Copy(memory, whole, 0, size);
        Marshal.FreeHGlobal(memory);
        input = new MemoryStream(whole, 0, size, false, true);
        _whole = true;
    }

    // Таблицы земли растут при чтении вдвое, и старая половина остаётся мусором. Сколько в них будет строк, в сохранении написано
    private static void Sized(object dictionary, int count)
    {
        var table = (System.Collections.IDictionary)dictionary;
        if (table.Count == 0 && count > 0) AccessTools.Method(dictionary.GetType(), "Initialize").Invoke(dictionary, new object[] { count });
    }

    private static void SizeWorld(VoxelTycoon.Serialization.StateBinaryReader reader, object ____heights, object ____voxels)
    {
        if (reader.Stream is not MemoryStream whole) return;
        long start = whole.Position;
        int columns = reader.ReadInt();
        for (int i = 0; i < columns * 3; i++) reader.ReadInt();
        int voxels = reader.ReadInt();
        whole.Position = start;
        // с запасом: при первой же новой строке полная таблица выросла бы вдвое
        Sized(____heights, columns + columns / 4);
        Sized(____voxels, voxels + voxels / 4);
    }

    private static void SizeCover(VoxelTycoon.Serialization.StateBinaryReader reader, object ____patches)
    {
        if (reader.Stream is not MemoryStream whole) return;
        long start = whole.Position;
        Sized(____patches, reader.ReadInt());
        whole.Position = start;
    }

    // Сохранение игра пишет через буфер в 50 МБ, хотя само оно — несколько: память после этого обратно не отдаётся
    private static IEnumerable<CodeInstruction> SmallBuffer(IEnumerable<CodeInstruction> code)
    {
        foreach (var step in code)
        {
            if (step.operand is 52428800) step.operand = 1 << 20;
            yield return step;
        }
    }

    private static void ReadsBody()
    {
        _packed = true;
        _whole = false;
    }

    // распаковщик дошёл до самого конца и забрал метку конца в четыре байта, которую игра пропускает сама
    private static void HasRead(Stream stream)
    {
        if (_whole) stream.Seek(-4, SeekOrigin.Current);
        _packed = _whole = false;
    }

    // какие методы игры замерить отдельно: --time Тип.Метод,Тип.Метод (вместе с --costs)
    public static string[] Timed = new string[0];

    private static void Enter() => Engine.Costs.Enter();

    private static void Exit(MethodBase __originalMethod) => Engine.Costs.Exit($"  {__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}");
}
