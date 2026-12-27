using System.Collections.Generic;
using System.Collections.Concurrent;

namespace VoxelTycoonMP.Net;

/// <summary>Монитор живости соединений: пир считается мёртвым, когда при
/// «подключённом» состоянии от него нет прикладных кадров дольше таймаута.
/// Страховка от тихой смерти Steam/краша хоста, когда колбэк закрытия
/// не приходит вовсе. Heartbeat'ы (3с) и позиции (10Гц) дают штатный поток
/// кадров — 30с тишины означают именно смерть, а не паузу.</summary>
public sealed class PeerLivenessMonitor
{
	private const float DefaultTimeoutSeconds = 30f;

	// ДАННЫЕ живости — в слоте AppDomain (BCL-тип), обёртка — своя у каждой
	// копии сборки. Кадры отмечает копия-владелец соединения (вход из меню — копия
	// меню, её read-поток жив и после смены сцены), а сторож тишины
	// (ClientLinkLost/CheckPeerLiveness) работает в копии мира. Per-copy поле
	// давало копии мира пустую карту: IdleSeconds(0)==0 «освежал» отметку каждый
	// кадр — тревога «20с без кадров хоста» была недостижима. Положить в слот сам
	// монитор нельзя: тип у каждой копии свой, is-приведение в другой копии
	// не сработает (поэтому в слотах только BCL-типы). Записи из read-потоков
	// разных копий конкурентны — ConcurrentDictionary. Экземпляры (копии сборки,
	// тесты) делят одну карту; таймаут — параметр экземпляра.
	private ConcurrentDictionary<int, float> LastFrameAt =>
		NetSession.GetShared("VTMP.Liveness.LastFrameAt", () => new ConcurrentDictionary<int, float>());

	private readonly float _timeoutSeconds;

	public PeerLivenessMonitor(float timeoutSeconds = DefaultTimeoutSeconds)
	{
		_timeoutSeconds = timeoutSeconds;
	}

	public int TrackedCount => LastFrameAt.Count;

	public void NoteConnected(int peerKey, float now)
	{
		LastFrameAt[peerKey] = now;
	}

	public void NoteReceived(int peerKey, float now)
	{
		LastFrameAt[peerKey] = now;
	}

	/// <summary>Отсчёт тишины заново, но только для уже известного пира: запись, созданная здесь
	/// после обрыва, спрятала бы сам обрыв.</summary>
	public void RestartSilence(int peerKey, float now)
	{
		if (LastFrameAt.TryGetValue(peerKey, out float lastFrameAt))
		{
			LastFrameAt.TryUpdate(peerKey, now, lastFrameAt);
		}
	}

	public void NoteGone(int peerKey)
	{
		LastFrameAt.TryRemove(peerKey, out _);
	}

	public void Clear()
	{
		LastFrameAt.Clear();
	}

	/// <summary>Пиры, от которых нет кадров дольше таймаута.</summary>
	public List<int> DeadPeers(float now)
	{
		List<int> dead = null;
		foreach (var entry in LastFrameAt)
		{
			if (now - entry.Value > _timeoutSeconds)
			{
				dead ??= new List<int>();
				dead.Add(entry.Key);
			}
		}
		return dead;
	}

	public float IdleSeconds(int peerKey, float now)
	{
		return LastFrameAt.TryGetValue(peerKey, out float lastFrameAt) ? (now - lastFrameAt) : 0f;
	}
}
