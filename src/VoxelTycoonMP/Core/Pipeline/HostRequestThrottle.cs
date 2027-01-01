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
	private struct BurstBucket
	{
		public float Tokens;
		public float LastAt;
	}

	// окна и вёдра считают запросы пиров этой сетевой игры: у следующей номера пиров те же
	private sealed class State
	{
		public readonly Dictionary<long, float> LastAt = new();

		public readonly Dictionary<long, float> LastLogAt = new();

		public readonly Dictionary<long, BurstBucket> Buckets = new();
	}

	private static readonly SessionData<State> Session = new();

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
		if (Session.Current.LastAt.TryGetValue(key, out var lastAt) && now - lastAt < minIntervalSeconds)
		{
			if (!Session.Current.LastLogAt.TryGetValue(key, out var logAt) || now - logAt > 10f)
			{
				Session.Current.LastLogAt[key] = now;
				MpLog.Info($"REQ-THROTTLE: peer {peerKey} kind {kind} чаще {minIntervalSeconds:0.#}с — отброшен");
			}
			return false;
		}
		Session.Current.LastAt[key] = now;
		return true;
	}

	// Для адресных запросов, которые легитимный клиент шлёт пачкой при открытии
	// нескольких окон: token bucket с burst на пира, а не жёсткий интервал.
	// Один токен восстанавливается за minIntervalSeconds; burst задаёт окно
	// допустимой пачки. Отказ не расходует токен.
	internal static bool AllowBurst(int peerKey, int kind, float minIntervalSeconds, int burst)
	{
		if (peerKey == 0)
		{
			return true;
		}
		return AllowBurstKey(((long)peerKey << 8) | (uint)(kind & 0xFF), peerKey, kind, minIntervalSeconds, burst);
	}

	// Синтетическое ведро не по peerKey (адрес/SteamId): отрицательный префикс не
	// пересекается с положительными ключами пиров, kind разводит виды.
	private static bool AllowBurstSynthetic(long prefix, int kind, float minIntervalSeconds, int burst)
	{
		return AllowBurstKey((prefix << 8) | (uint)(kind & 0xFF), 0, kind, minIntervalSeconds, burst);
	}

	private static bool AllowBurstKey(long key, int peerKey, int kind, float minIntervalSeconds, int burst)
	{
		if (burst < 1)
		{
			burst = 1;
		}
		float now = Clock();
		if (!Session.Current.Buckets.TryGetValue(key, out var bucket))
		{
			bucket.Tokens = burst;
			bucket.LastAt = now;
		}
		else
		{
			float elapsed = Math.Max(0f, now - bucket.LastAt);
			bucket.Tokens = Math.Min(burst, bucket.Tokens + elapsed / minIntervalSeconds);
			bucket.LastAt = now;
		}
		if (bucket.Tokens < 1f)
		{
			Session.Current.Buckets[key] = bucket;
			if (!Session.Current.LastLogAt.TryGetValue(key, out var logAt) || now - logAt > 10f)
			{
				Session.Current.LastLogAt[key] = now;
				MpLog.Info($"REQ-THROTTLE: peer {peerKey} kind {kind} burst {burst} исчерпан — отброшен");
			}
			return false;
		}
		bucket.Tokens -= 1f;
		Session.Current.Buckets[key] = bucket;
		return true;
	}

	// VT205-02: throttle Hello ДО любой регистрации (поток операций, ростер, dedup
	// Recovering-слота) и до SteamAuth.Begin. Per-connection ведро — против спама по
	// одному соединению; per-address (TCP) и per-steamId — против переподключений с
	// того же адреса/аккаунта. Burst подобран с запасом: штатный вход шлёт один Hello
	// на соединение, повтор реджойна — не чаще 15 с.
	internal static bool AllowHello(int peerKey, string tcpAddress, ulong steamId)
	{
		if (peerKey == 0)
		{
			return true;
		}
		if (!AllowBurst(peerKey, HelloConnection, 1f, 3))
		{
			return false;
		}
		if (!string.IsNullOrEmpty(tcpAddress))
		{
			long addressPrefix = -((long)(StableHash(tcpAddress) & 0x7FFFFFFF) + 1);
			if (!AllowBurstSynthetic(addressPrefix, HelloAddress, 1f, 20))
			{
				return false;
			}
		}
		if (steamId != 0)
		{
			long steamPrefix = -((long)(StableHash("steam:" + steamId) & 0x7FFFFFFF) + 1);
			if (!AllowBurstSynthetic(steamPrefix, HelloSteam, 1f, 10))
			{
				return false;
			}
		}
		return true;
	}

	private static uint StableHash(string text)
	{
		uint hash = 2166136261u;
		for (int i = 0; i < text.Length; i++)
		{
			hash ^= text[i];
			hash *= 16777619u;
		}
		return hash;
	}

	public static void Reset() => Session.Reset();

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

	public const int PingProbeEcho = 23;

	public const int HelloConnection = 24;

	public const int HelloAddress = 25;

	public const int HelloSteam = 26;

	// VT205-23: SaveRequest был единственным тяжёлым запросом без частотного окна —
	// повторные запросы заставляли хоста заново читать/хешировать/сжимать сейв.
	public const int SaveRequest = 27;

	public const int LinkVector = 28;

	public const int LinkItems = 29;

	public const int BuildGhostEnd = 30;

	internal const int StatsTargetedBurst = 8;
}
