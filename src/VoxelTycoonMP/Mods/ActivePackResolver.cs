using System;
using System.Collections.Generic;
using System.IO;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoon.Modding;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using Steamworks;

namespace VoxelTycoonMP;

// Определяет, из какого пака (локального или Workshop) загружен мод, и вписывает этот пак в сейв.
public static class ActivePackResolver
{
	private static readonly string SlotKind = "VTMP.ActivePack.Kind";

	private static readonly string SlotId = "VTMP.ActivePack.Id";

	private static readonly string LocalModPackName = "multiplayer_poc";

	private static readonly string ModAssemblyName = "VoxelTycoonMP.dll";

	public static string StoredKind => SharedState.Get<string>(SlotKind);

	public static string StoredId => SharedState.Get<string>(SlotId);

	public static bool HasStored
	{
		get
		{
			if (StoredKind != null)
			{
				return StoredId != null;
			}
			return false;
		}
	}

	public static bool Resolve(out string kind, out string id, out string duplicateInfo)
	{
		kind = null;
		id = null;
		duplicateInfo = null;
		try
		{
			var assembly = typeof(ActivePackResolver).Assembly;
			var assemblyPacks = new List<Pack>();
			var dllPacks = new List<Pack>();
			foreach (var pack in LazyManager<PackManager>.Current.GetPacks(0))
			{
				if (ReferenceEquals(pack?.Id, null) || pack.Directory == null)
				{
					continue;
				}
				bool hasDll = false;
				try
				{
					hasDll = File.Exists(Path.Combine(pack.Directory.FullName, ModAssemblyName));
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ActivePackResolver.Resolve: File.Exists failed: {ex.Message}");
				}
				if (hasDll)
				{
					dllPacks.Add(pack);
				}
				ImmutableList<MainMenuMod> mods = default;
				bool modsLoaded = false;
				try
				{
					mods = LazyManager<MainMenuModManager>.Current.GetModsForPack(pack.Id);
					modsLoaded = true;
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ActivePackResolver.Resolve failed: {ex.Message}");
				}
				if (!modsLoaded)
				{
					continue;
				}
				for (int i = 0; i < mods.Count; i++)
				{
					if (mods[i] != null && (object)mods[i].GetType().Assembly == assembly)
					{
						assemblyPacks.Add(pack);
						break;
					}
				}
			}
			if (assemblyPacks.Count > 1)
			{
				duplicateInfo = Describe(assemblyPacks);
				return false;
			}
			// Дубль включённых копий мода ловим по общему списку паков с нашей DLL и ДО веток
			// успеха: игра грузит DLL каждого пака отдельной сборкой (ModLoader → Assembly.Load),
			// поэтому каждая копия в assemblyPacks видит только свой пак, а dllPacks у всех
			// копий одинаковый — иначе две включённые копии молча работают вдвоём
			if (dllPacks.Count > 1)
			{
				duplicateInfo = Describe(dllPacks);
				return false;
			}
			if (assemblyPacks.Count == 1)
			{
				var assemblyPack = assemblyPacks[0];
				kind = (assemblyPack is SteamPack) ? "steam" : "local";
				id = PackIdToSlotString(assemblyPack.Id);
				Store(kind, id);
				return true;
			}
			if (dllPacks.Count == 1)
			{
				var dllPack = dllPacks[0];
				kind = (dllPack is SteamPack) ? "steam" : "local";
				id = PackIdToSlotString(dllPack.Id);
				Store(kind, id);
				return true;
			}
			// сюда попадаем только без паков с DLL: менеджеры ещё не готовы, ретрай
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"ActivePackResolver.Resolve failed: {ex}");
			return false;
		}
	}

	private static string Describe(List<Pack> packs)
	{
		var packIds = new List<string>();
		foreach (var pack in packs)
		{
			packIds.Add(PackIdToSlotString(pack.Id));
		}
		return string.Join(", ", packIds.ToArray());
	}

	private static void Store(string kind, string id)
	{
		SharedState.Set(SlotKind, kind);
		SharedState.Set(SlotId, id);
		MpLog.Info($"Active multiplayer pack: {kind}:{id}, build:{MpLog.BuildId}");
	}

	private static PackId Restore()
	{
		string storedKind = StoredKind;
		string storedId = StoredId;
		if (storedKind == null || storedId == null)
		{
			return null;
		}
		if (storedKind == "steam" && ulong.TryParse(storedId, out var workshopId))
		{
			return new SteamPackId(workshopId);
		}
		return new LocalPackId(storedId);
	}

	private static bool IsOtherMultiplayerInstall(PackId packId, PackId activeId)
	{
		// ReferenceEquals: операторы ==/!= игровых PackId падают на null (тот же класс бага,
		// что PackIdToSlotString — уже чинили, а здесь осталось второе место)
		if (ReferenceEquals(packId, null) || ReferenceEquals(activeId, null) || packId.Equals(activeId))
		{
			return false;
		}
		var localPack = packId as LocalPackId;
		if (!ReferenceEquals(localPack, null) && localPack.PackName == LocalModPackName)
		{
			return true;
		}
		// установленные паки распознаём по тому же признаку, что и Resolve, — наличию
		// DLL: иначе переименованная локальная копия мода не вычищается из паков сейва
		// и остаётся дубликатом/«missing pack» (L-154)
		foreach (var pack in LazyManager<PackManager>.Current.GetPacks(new PackId[] { packId }))
		{
			if ((pack?.Directory) == null)
			{
				continue;
			}
			try
			{
				if (File.Exists(Path.Combine(pack.Directory.FullName, ModAssemblyName)))
				{
					return true;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ActivePackResolver.IsOtherMultiplayerInstall failed: {ex.Message}");
			}
		}
		return false;
	}

	public static bool ApplyToSave(List<PackId> packs, List<ExtendedSaveMetadata.SaveMetadataPack> missingPacks)
	{
		var packId = Restore();
		if (ReferenceEquals(packId, null))
		{
			return false;
		}
		bool changed = false;
		for (int packIndex = packs.Count - 1; packIndex >= 0; packIndex--)
		{
			if (IsOtherMultiplayerInstall(packs[packIndex], packId))
			{
				packs.RemoveAt(packIndex);
				changed = true;
			}
		}
		if (!packs.Contains(packId))
		{
			packs.Add(packId);
			changed = true;
		}
		if (missingPacks != null)
		{
			for (int missingPackIndex = missingPacks.Count - 1; missingPackIndex >= 0; missingPackIndex--)
			{
				var missingPack = missingPacks[missingPackIndex];
				var missingId = missingPack?.Id;
				if (!ReferenceEquals(missingId, null) && (IsOtherMultiplayerInstall(missingId, packId) || missingId.Equals(packId)))
				{
					missingPacks.RemoveAt(missingPackIndex);
					changed = true;
				}
			}
		}
		if (changed)
		{
			MpLog.Info($"Network save packs resolved: multiplayer source replaced -> {StoredKind}:{StoredId}");
		}
		return true;
	}

	/// <summary>Ключ пака для манифеста модов (одинаков у хоста и клиента).</summary>
	internal static string SlotKeyOf(PackId packId)
	{
		return PackIdToSlotString(packId);
	}

	/// <summary>Это пак самого мультиплеер-мода (локальная копия или Workshop): в манифест модов
	/// не входит, его версию сверяет рукопожатие.</summary>
	internal static bool IsMultiplayerPack(Pack pack)
	{
		try
		{
			if (pack?.Directory == null)
			{
				return false;
			}
			if (pack.Id is LocalPackId localPack && localPack.PackName == LocalModPackName)
			{
				return true;
			}
			return File.Exists(Path.Combine(pack.Directory.FullName, ModAssemblyName));
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ActivePackResolver.IsMultiplayerPack", swallowed);
			return false;
		}
	}

	private static string PackIdToSlotString(PackId packId)
	{
		// Сравнения с null — ТОЛЬКО ReferenceEquals: операторы ==/!= игровых
		// PackId не переживают null-операндов (NRE, поймано живым стеком).
		var steamPack = packId as SteamPackId;
		if (!ReferenceEquals(steamPack, null))
		{
			return ((PublishedFileId_t)steamPack).ToString();
		}
		var localPack = packId as LocalPackId;
		if (!ReferenceEquals(localPack, null))
		{
			return localPack.PackName;
		}
		return packId.ToString();
	}
}
