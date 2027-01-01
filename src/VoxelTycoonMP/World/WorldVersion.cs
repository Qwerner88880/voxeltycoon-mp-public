using System;
using Newtonsoft.Json;
using UnityEngine;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>На какой версии игры был этот мир. Игра пишет в сейв версию последнего сохранения; мод
/// добавляет самую раннюю известную, иначе после первого сохранения на новой версии след
/// старой пропадал бы.</summary>
internal static class WorldVersion
{
	/// <summary>Хвост данных мода в сейве.</summary>
	internal sealed class Origin
	{
		public string Game;

		public string Mod;
	}

	private const string SlotOrigin = "VTMP.WorldVersion.Origin";

	private const string SlotSaved = "VTMP.WorldVersion.Saved";

	/// <summary>Самая ранняя известная версия игры этого мира.</summary>
	internal static string OriginGame => ReadOrigin(SharedState.Get<string>(SlotOrigin))?.Game ?? "";

	/// <summary>Перед загрузкой мира: игра ещё помнит, какой сейв открывает (null — новый мир).</summary>
	internal static void BeginWorld()
	{
		string saved = SaveManager.LoadingMetadata?.BuildVersion;
		Begin(SaveManager.LoadingMetadata == null, saved, Application.version);
	}

	internal static void Begin(bool newWorld, string savedGame, string currentGame)
	{
		SharedState.Set(SlotSaved, newWorld ? currentGame : savedGame);
		string origin = JsonConvert.SerializeObject(new Origin
		{
			Game = newWorld ? currentGame : savedGame,
			Mod = newWorld ? MpLog.ModVersion : null
		});
		SharedState.Set(SlotOrigin, origin);
	}

	internal static string ToSave()
	{
		return SharedState.Get<string>(SlotOrigin) ?? "";
	}

	internal static void FromSave(string text)
	{
		var origin = ReadOrigin(text);
		if (!string.IsNullOrEmpty(origin?.Game))
		{
			SharedState.Set(SlotOrigin, text);
		}
		MpLog.Info($"WORLD-VERSION: мир из игры {OriginGame}, сохранён на {SharedState.Get<string>(SlotSaved) ?? "?"}");
	}

	private static Origin ReadOrigin(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return null;
		}
		try
		{
			return JsonConvert.DeserializeObject<Origin>(text);
		}
		catch (JsonException ex)
		{
			MpLog.Error($"WORLD-VERSION: запись о версии мира не прочитана: {ex.Message}");
			return null;
		}
	}

	/// <summary>Мир начинали на другой версии игры — показывать, пока он открыт.</summary>
	internal static bool FromOtherGame(string currentGame)
	{
		return Differs(OriginGame, currentGame);
	}

	/// <summary>Мир впервые открыт на этой версии: прошлое сохранение сделала другая. Второй раз за
	/// один мир не отвечает — окно показывается однажды. null — предупреждать не о чем.</summary>
	internal static string TakeFirstOpening(string currentGame)
	{
		string saved = SharedState.Get<string>(SlotSaved);
		SharedState.Set(SlotSaved, currentGame);
		return Differs(saved, currentGame) ? saved : null;
	}

	private static bool Differs(string world, string currentGame)
	{
		return !string.IsNullOrEmpty(world) && !string.IsNullOrEmpty(currentGame) && world != currentGame;
	}

	// Мир начинали на другой версии игры. Первое открытие на новой версии — окно; дальше о том же
	// напоминают уведомление и строка в комнате хоста
	internal static void Warn()
	{
		string current = ModCompatibility.GameVersion();
		string saved = TakeFirstOpening(current);
		if (saved != null)
		{
			MpLog.Info($"WORLD-VERSION: мир сохранён на игре {saved}, открыт на {current}");
			if (!LiveTest.Active)
			{
				MpConfirmDialogs.ShowWorldVersion(saved, current);
			}
		}
		else
		{
			Remind();
		}
	}
	// и хосту, и гостю: гость узнаёт версию мира из скачанного сейва
	internal static void Remind()
	{
		string current = ModCompatibility.GameVersion();
		if (FromOtherGame(current))
		{
			ModEntry.NotifyStatic(MpStrings.Get("mp_world_version_line", OriginGame, current));
		}
	}}
