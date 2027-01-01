using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Гость запрашивает у хоста отдельные постройки, без которых операция не применилась: ключи
/// копятся и уходят пачками в темпе, который хост принимает.</summary>
internal static class BuildingResyncRequests
{
	private const int ResyncBatchMaxKeys = 16;

	// пауза, за которую копятся ключи ресинка перед отправкой одним запросом
	private const float ResyncBatchFlushSeconds = 0.5f;

	// Темп отправки адресных батчей согласован с хостовым троттлом: WorldSyncHost.AnswerResync
	// пропускает их через HostRequestThrottle.Allow(peer, BuildingResyncBatch, 1f) и молча
	// отбрасывает непрошедшие окно, а ключи после отправки удаляются без подтверждения —
	// батч мимо троттла терялся до повторного отказа-источника (defer-таймаут, аудит путей).
	// Запас сверх окна 1 с — на джиттер доставки и конкуренцию за то же окно kind 6 с FreeEndHeal.
	private const float ResyncBatchSendMinIntervalSeconds = 2f;

	// Кулдаун повтора адресного запроса одного ключа после отправки: до конца окна ключ
	// остаётся в World.Current.ResyncKeyNextAt, и повторные срабатывания источников отказа в окне
	// игнорируются — иначе один и тот же ключ уходил хосту каждым батчем (F3)
	private const float ResyncKeyCooldownSeconds = 10f;

	// Значение World.Current.ResyncKeyNextAt для ключа, который ждёт отправки; неотрицательные
	// значения — «не раньше чем» после успешной отправки
	private const float ResyncKeyPending = -1f;

	private sealed class State
	{
		public readonly Dictionary<string, float> ResyncKeyNextAt = new();

		public float NextResyncBatchFlushAt;

		public float LastResyncBatchSentAt = -999f;
	}

	private static readonly WorldSessionData<State> World = new();

	internal static void Reset()
	{
		World.Reset();
	}

	internal static void Request(BuildingRefDto target, string reason)
	{
		if (target == null)
		{
			return;
		}
		float now = Time.unscaledTime;
		string key = $"{target.AssetId}@{target.X},{target.Y},{target.Z},{target.Rotation}";
		// Значение World.Current.ResyncKeyNextAt: ResyncKeyPending — ключ ждёт отправки, иначе — время,
		// раньше которого ключ перезапрашивать нельзя (кулдаун после отправки). Раньше ключ
		// удалялся сразу после отправки, и повторный вызов здесь вставал в очередь снова —
		// «10-секундный cooldown» не троттлил повторы одного ключа (F3)
		if (!World.Current.ResyncKeyNextAt.TryGetValue(key, out var nextAt) || now >= nextAt)
		{
			World.Current.ResyncKeyNextAt[key] = ResyncKeyPending;
			if (World.Current.ResyncKeyNextAt.Count > 256)
			{
				World.Current.ResyncKeyNextAt.Clear();
				World.Current.ResyncKeyNextAt[key] = ResyncKeyPending;
			}
			MpLog.Info($"Resync dependency queued — {reason} [{key}] pending={World.Current.ResyncKeyNextAt.Count}");
		}
	}

	internal static void Flush()
	{
		if (World.Current.ResyncKeyNextAt.Count == 0)
		{
			return;
		}
		float now = Time.unscaledTime;
		// Темп отправки обязателен и для полного батча: гейт ниже раньше пропускал ≥16 ключей
		// мимо окна накопления каждый кадр — хост отбрасывал все батчи, кроме первого
		// в своём окне 1 с, и ключи терялись уже удалёнными
		if (now - World.Current.LastResyncBatchSentAt < ResyncBatchSendMinIntervalSeconds)
		{
			return;
		}
		if (now < World.Current.NextResyncBatchFlushAt && World.Current.ResyncKeyNextAt.Count < ResyncBatchMaxKeys)
		{
			return;
		}
		World.Current.NextResyncBatchFlushAt = now + ResyncBatchFlushSeconds;
		var batch = new List<string>(Math.Min(ResyncBatchMaxKeys, World.Current.ResyncKeyNextAt.Count));
		List<string> expired = null;
		foreach (var pair in World.Current.ResyncKeyNextAt)
		{
			if (pair.Value > now)
			{
				// кулдаун после отправки ещё действует — пропустить, не удаляя
				continue;
			}
			if (pair.Value >= 0f)
			{
				// кулдаун истёк и ни один источник не перезапросил ключ — забываем запись
				expired ??= new List<string>();
				expired.Add(pair.Key);
				continue;
			}
			// ResyncKeyPending: ещё не отправлено — уходит в батч независимо от того,
			// сколько ждало (раньше «просроченные» записи выбрасывались без отправки — F3)
			batch.Add(pair.Key);
			if (batch.Count < ResyncBatchMaxKeys)
			{
				continue;
			}
			break;
		}
		if (expired != null)
		{
			foreach (string expiredKey in expired)
			{
				World.Current.ResyncKeyNextAt.Remove(expiredKey);
			}
		}
		if (batch.Count == 0)
		{
			return;
		}
		MpLog.Info($"Requesting TARGETED building resync — batch of {batch.Count} deps");
		try
		{
			ModEntry.Net?.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.BuildingResyncRequest,
				BuildingRefs = batch.ToArray()
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"BuildingResyncRequests.Flush failed: {ex.Message}");
			return;
		}
		World.Current.LastResyncBatchSentAt = now;
		// Отправленный ключ не удаляется, а уходит в кулдаун: повторные вызовы
		// Request до конца окна игнорируются, и один ключ не может
		// уйти хосту чаще раза в 10 с (F3)
		foreach (string sentKey in batch)
		{
			World.Current.ResyncKeyNextAt[sentKey] = now + ResyncKeyCooldownSeconds;
		}
	}
}
