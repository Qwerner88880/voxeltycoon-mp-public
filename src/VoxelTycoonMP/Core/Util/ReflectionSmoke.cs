using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>громкая проверка КРИТИЧНЫХ reflection-целей при старте мира.
/// Мод читает приватные члены игры; после обновления игры их пропажа раньше
/// означала ТИХУЮ деградацию (конвейер-синк молча переставал работать, мировые
/// часы не синхронизировались — никто не узнавал до разбора чужих логов).
/// Здесь — один отчёт: всё нашлось / список потерь. Список ведётся вручную
/// и осознанно короткий: только члены, деградация которых НЕ видна в логах
/// сама по себе (лестница грузов, часы, шахты, деньги, флот).</summary>
public static class ReflectionSmoke
{
	private sealed class Target
	{
		public string Owner;
		public string Member;
		public MemberTypes Kind;
		public string Why;

		public Target(string owner, string member, MemberTypes kind, string why)
		{
			Owner = owner;
			Member = member;
			Kind = kind;
			Why = why;
		}
	}

	private static readonly List<Target> Targets = new()
	{
		// типы игры — из известных использований (grep "reflection" в src).
		// Виды членов выверены по коду-потребителю: лестница грузов — ПОЛЯ
		new Target("VoxelTycoon.Tracks.Conveyors.ConveyorCargoManager", "FirstMaster", MemberTypes.Field,
			"обход цепочки грузов: пропажа = конвейер-синк тихо мёртв"),
		new Target("VoxelTycoon.Tracks.Conveyors.ConveyorCargo", "NextMaster", MemberTypes.Field, "—//—"),
		new Target("VoxelTycoon.Tracks.Conveyors.ConveyorCargo", "NextSlave", MemberTypes.Field, "—//—"),
		new Target("VoxelTycoon.TimeManager", "_offset", MemberTypes.Field, "мировые часы: пропасть = синхронизация времени тихо неточна"),
		new Target("VoxelTycoon.Company", "SetMoney", MemberTypes.Method, "абсолютная установка баланса (∞-ветка MoneySync)"),
		new Target("VoxelTycoon.Company", "set_LoanCount", MemberTypes.Method, "запись числа займов у клиента (геттер читается напрямую в MoneySync — сломается на компиляции)"),
		new Target("VoxelTycoon.Tracks.TrackUnitManager", "_trackUnits", MemberTypes.Field, "реестр юнитов (fleet/поиск машин)"),
		new Target("VoxelTycoon.Tracks.TrackUnitManager", "_lastId", MemberTypes.Field, "монотонный id машин (EnsureIdAbove)"),
		new Target("VoxelTycoon.StorageNetworkManager", "_idToNode", MemberTypes.Field, "storage-сеть: линки/узлы"),
		new Target("VoxelTycoon.Researches.ResearchManager", "ResearchDayCompleted", MemberTypes.Field,
			"событие завершения дня исследований"),
		new Target("VoxelTycoon.Buildings.Mine", "_elapsedTime", MemberTypes.Field, "плавная полоска добычи у клиента"),
		new Target("VoxelTycoon.Buildings.Mine", "Initialize", MemberTypes.Method, "доинициализация шахты, построенной по сети"),
		new Target("VoxelTycoon.Buildings.Device", "_elapsedTime", MemberTypes.Field, "плавная полоска устройства у клиента"),
		new Target("VoxelTycoon.Tracks.Vehicle", "CalcAcceleration", MemberTypes.Method, "мощность машин у клиента: дым, звук, окно машины"),
		new Target("VoxelTycoon.Cities.City", "GetSatisfaction", MemberTypes.Method, "оценка роста города у клиента"),
		new Target("VoxelTycoon.Cities.City", "InvalidateGrowIntervalDays", MemberTypes.Method, "срок роста города у клиента"),
		new Target("VoxelTycoon.Cities.City", "InvalidateStatus", MemberTypes.Method, "статус города у клиента")
	};

	/// <summary>Раз в мир (OnGameStarted). Ошибки — Error-уровнем: тихая деградация
	/// ровно тот случай, когда шум полезен. Возвращает число ненайденных целей
	/// (0 = всё на месте; patchtest гоняет ту же проверку против установленной DLL).</summary>
	public static int Run()
	{
			try
			{
				List<string> missed = null;
			foreach (var target in Targets)
			{
				try
				{
					var type = AccessTools.TypeByName(target.Owner);
					if (type == null)
					{
						(missed ??= new List<string>()).Add($"{target.Owner}.{target.Member} (тип не найден — переименован?)");
						continue;
					}
					// ищем РОВНО как потребители: Get*(name, Instance|NonPublic) на точном
					// типе-владельце, без Public и без базовых классов. AccessTools ищет
					// и публичные, и унаследованные — smoke «находил» цель, которую
					// потребитель не видит (тихая деградация, от которой чек создан)
					var info = target.Kind switch
					{
						MemberTypes.Method => (MemberInfo)type.GetMethod(target.Member,
							BindingFlags.Instance | BindingFlags.NonPublic),
						MemberTypes.Field => type.GetField(target.Member, BindingFlags.Instance | BindingFlags.NonPublic),
						_ => null
					};
					if (info == null)
					{
						(missed ??= new List<string>()).Add($"{target.Owner}.{target.Member} ({target.Why})");
					}
				}
				catch (Exception ex)
				{
					(missed ??= new List<string>()).Add($"{target.Owner}.{target.Member} (ошибка проверки: {ex.Message})");
				}
			}
			if (missed != null && missed.Count > 0)
			{
				string detail =
					$"REFLECTION-SMOKE: {missed.Count} из {Targets.Count} целей игры НЕ найдены — обновление игры сломало: "
						+ $"{string.Join("; ", missed.ToArray())}";
				MpLog.Error(detail);
				try
				{
					// консоль — для patchtest/диагностики (в игре не видна, безвредно)
					Console.WriteLine(detail);
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("ReflectionSmoke.Run", swallowed);
				}
				return missed.Count;
			}
			MpLog.Info($"REFLECTION-SMOKE: все {Targets.Count} критичных целей игры на месте");
			return 0;
		}
		catch (Exception ex)
		{
			// упала сама проверка — та же тихая деградация, что и пропажа цели:
			// Error-уровень по контракту doc-комментария, иначе сломанный чекер молчит
			MpLog.Error($"REFLECTION-SMOKE: сама проверка упала: {ex.Message}");
			return -1;
		}
	}
}
