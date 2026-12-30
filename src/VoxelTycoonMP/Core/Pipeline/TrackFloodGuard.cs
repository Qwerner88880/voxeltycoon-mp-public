using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

/// <summary>Хост: анти-флуд постройки путей от клиентов. Два ведра токенов на пира —
/// операции (клики) и сегменты. Клиент строит пути оптимистично и шлёт
/// TrackBuildConfirmed; без лимита зажатая кнопка/макрос засыпала карту рельсами
/// быстрее, чем хост успевал это заметить (в коопе — за общие деньги). Отказ идёт
/// штатным Reject — клиент откатывает свою оптимистичную постройку сам.</summary>
internal static class TrackFloodGuard
{
	// Пределы подняты после плейтеста 14.10: быстрая ручная прокладка (≈4 клика/с, десятки сегментов)
	// упиралась в прежние 3 оп/с и отклонялась как «track_rate_limited» — у клиента оставались
	// оптимистичные рельсы, которых нет у хоста. Защита от макросов остаётся: 12 оп/с и 150 сегм/с.
	private const float OpsCapacity = 40f;

	private const float OpsPerSecond = 12f;

	private const float SegmentsCapacity = 1500f;

	private const float SegmentsPerSecond = 150f;

    private const float LogIntervalSeconds = 5f;

    // ведро неактивного пира не живёт вечно: спустя IdleBucketSeconds без визитов оно
    // удаляется свипом (не чаще раза в SweepIntervalSeconds). К этому моменту токены
    // и так долились бы до полного (доливка ≤10с), так что удаление не ослабляет
    // защиту — чистится только память ушедших пиров за долгий сеанс хоста
    private const float IdleBucketSeconds = 600f;

    private const float SweepIntervalSeconds = 60f;

	private sealed class Bucket
	{
		public float Ops = OpsCapacity;

		public float Segments = SegmentsCapacity;

		public float At;

		public float LastLogAt = -999f;

		public int Rejected;

		public readonly HashSet<long> Charged = new();

		public readonly Queue<long> ChargedOrder = new();
	}

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		// ключ — личность игрока, не соединение: переподключение не обнуляет ведро
		internal readonly Dictionary<string, Bucket> Buckets = new();

		internal float NextSweepAt;
	}

	private static readonly SessionData<State> Session = new();

	// часы подменяются в тестах (patchtest --guards): Time.unscaledTime вне игры недоступен
	internal static Func<float> Clock = () => Time.unscaledTime;

	public static bool TryConsume(int peerKey, NetMessage msg)
	{
		return TryConsumeCore(peerKey, msg, useOpSeqDedupe: true);
	}

	// Вложенный payload removal-команды (TrackBuildConfirmed в RemovalAnalysisRequest/
	// RemovalConfirm): его OpSeq — клиентское поле, не дедуп внешней команды. Без
	// отдельного входа подмена OpSeq на уже списанный освобождала бы от charge.
	internal static bool TryConsumeNested(int peerKey, NetMessage msg)
	{
		return TryConsumeCore(peerKey, msg, useOpSeqDedupe: false);
	}

	private static bool TryConsumeCore(int peerKey, NetMessage msg, bool useOpSeqDedupe)
	{
		if (!MpSettings.Data.HostTrackFloodGuard || msg == null)
		{
			return true;
		}
		float now = Clock();
		SweepIdleBuckets(now);
		string who = IdentityOf(peerKey);
		if (!Session.Current.Buckets.TryGetValue(who, out var bucket))
		{
			bucket = new Bucket { At = now };
			Session.Current.Buckets[who] = bucket;
		}
		// повтор той же операции (отложенный ретрай Handle из Dependencies) не платит дважды
		if (useOpSeqDedupe && msg.OpSeq != 0 && bucket.Charged.Contains(msg.OpSeq))
		{
			return true;
		}
		float dt = Mathf.Max(0f, now - bucket.At);
		bucket.At = now;
		bucket.Ops = Mathf.Min(OpsCapacity, bucket.Ops + dt * OpsPerSecond);
		bucket.Segments = Mathf.Min(SegmentsCapacity, bucket.Segments + dt * SegmentsPerSecond);
		// клетки терраформы: тройка интов FlattenTargets = одна клетка (x, h, z) —
		// залив «выравниванием» платит тем же сегментным ведром, что и рельсы
		int flattenCells = (msg.FlattenTargets?.Length ?? 0) / 3;
		int segments = (msg.TrackSegments?.Length ?? 0) + (msg.RemovedSegments?.Length ?? 0)
			+ (msg.Bridges?.Length ?? 0) + flattenCells;
		// одиночная операция крупнее ведра проходит только с полным ведром — иначе
		// длинную линию одним кликом нельзя было бы построить вообще
		float need = Mathf.Min(segments, SegmentsCapacity);
		if (bucket.Ops < 1f || bucket.Segments < need)
		{
			bucket.Rejected++;
			if (now - bucket.LastLogAt >= LogIntervalSeconds)
			{
				bucket.LastLogAt = now;
				MpLog.Info(
					$"TRACK-FLOOD: peer {peerKey} ({PlayerRegistry.NameOfPeer(peerKey)}) rate-limited, rejected={bucket.Rejected} "
						+ $"ops={bucket.Ops:F1} seg={bucket.Segments:F0}/{segments}");
			}
			return false;
		}
		bucket.Ops -= 1f;
		bucket.Segments -= need;
		if (useOpSeqDedupe && msg.OpSeq != 0 && bucket.Charged.Add(msg.OpSeq))
		{
			bucket.ChargedOrder.Enqueue(msg.OpSeq);
			while (bucket.ChargedOrder.Count > 64)
			{
				bucket.Charged.Remove(bucket.ChargedOrder.Dequeue());
			}
		}
		return true;
	}

	// словарь растёт только в TryConsume, поэтому свип из TryConsume полностью
	// амортизирует рост: мёртвое ведро живёт не дольше IdleBucketSeconds + SweepIntervalSeconds
	private static void SweepIdleBuckets(float now)
	{
		if (now < Session.Current.NextSweepAt)
		{
			return;
		}
		Session.Current.NextSweepAt = now + SweepIntervalSeconds;
		List<string> idle = null;
		foreach (var pair in Session.Current.Buckets)
		{
			if (now - pair.Value.At >= IdleBucketSeconds)
			{
				(idle ??= new List<string>()).Add(pair.Key);
			}
		}
		if (idle != null)
		{
			for (int i = 0; i < idle.Count; i++)
			{
				Session.Current.Buckets.Remove(idle[i]);
			}
		}
	}

	public static void Reset()
	{
		Session.Reset();
	}

	private static string IdentityOf(int peerKey)
	{
		ulong steamId = NetSession.PeerSteamIdOf(peerKey);
		if (steamId != 0)
		{
			return $"s{steamId}";
		}
		// по TCP личность из Hello присылает сам клиент и меняет её при каждом входе (свежее
		// «ведро» анти-флуда): ключом служит IP, а не guid
		string address = NetSession.PeerTcpAddressOf(peerKey);
		if (!string.IsNullOrEmpty(address))
		{
			return $"i{address}";
		}
		string guid = PlayerRegistry.IdentityGuidOfPeer(peerKey);
		return string.IsNullOrEmpty(guid) ? $"p{peerKey}" : $"g{guid}";
	}
}
