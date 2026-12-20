using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Хост: минимальный интервал между тяжёлыми запросами одного пира (полный снимок
/// статистики, флит транспорта всем, выгрузка построек в отдельном потоке, ресинк
/// конвейеров). Лимиты раньше стояли только в самом клиенте — изменённый клиент мог
/// заваливать хост и через него всех остальных. Отброшенный запрос не отвечается:
/// клиентские ретраи всё равно придут позже, когда окно откроется.</summary>
internal static class HostRequestThrottle
{
	private static readonly Dictionary<long, float> _lastAt = new();

	private static readonly Dictionary<long, float> _lastLogAt = new();

	// часы подменяются в тестах (patchtest --guards): Time.unscaledTime вне игры недоступен
	internal static Func<float> Clock = () => Time.unscaledTime;

	public static bool Allow(int peerKey, int kind, float minIntervalSeconds)
	{
		if (peerKey == 0)
		{
			return true;
		}
		long key = ((long)peerKey << 8) | (uint)(kind & 0xFF);
		float now = Clock();
		if (_lastAt.TryGetValue(key, out var lastAt) && now - lastAt < minIntervalSeconds)
		{
			if (!_lastLogAt.TryGetValue(key, out var logAt) || now - logAt > 10f)
			{
				_lastLogAt[key] = now;
				MpLog.Info($"REQ-THROTTLE: peer {peerKey} kind {kind} чаще {minIntervalSeconds:0.#}с — отброшен");
			}
			return false;
		}
		_lastAt[key] = now;
		return true;
	}

	public static void Reset()
	{
		_lastAt.Clear();
		_lastLogAt.Clear();
	}

	// Реестр занятых номеров видов: новый вид получает следующий свободный номер
	// списка — повторно занятый номер молча склеит частотное окно с чужим типом запроса
	public const int StatsFull = 1;

	public const int DependencyQuery = 2;

	public const int VehicleFleet = 3;

	public const int VehicleFleetPoint = 4;

	public const int BuildingStream = 5;

	public const int BuildingResyncBatch = 6;

	public const int Conveyor = 7;

	public const int Production = 8;

	public const int Rejoin = 9;

	public const int StateHeal = 10;

	public const int ZoneVector = 11;

	public const int ZoneKeys = 12;

	public const int LogShare = 13;

	public const int CameraPosition = 14;

	public const int RemovalAnalysis = 15;

	public const int RemovalConfirm = 16;

	public const int StatsTargeted = 17;

	public const int OutcomeQuery = 18;

	public const int Ping = 19;

	public const int BuildGhost = 20;

	public const int TerrainTrimReport = 21;

	public const int PlayerLeaving = 22;
}
