using System.Collections.Generic;
using UnityEngine;

namespace VoxelTycoonMP;

/// <summary>Чинится только то, что разошлось в двух ответах хоста подряд: одно расхождение бывает новостью,
/// которая ещё в пути. Что не удалось починить с трёх раз, пробуем снова всё реже, но не бросаем: причина может
/// исчезнуть сама.</summary>
internal sealed class LinkConfirmations
{
	private const float ConfirmSeconds = 2f;

	internal const int MaxTries = 3;

	private const float FirstPauseSeconds = 60f;

	internal const float LongestPauseSeconds = 300f;

	// предмет, который чинился столько назад, начинает счёт заново
	internal const float TriesForgottenSeconds = 900f;

	private readonly Dictionary<string, float> _seenAt = new();

	private readonly Dictionary<string, (int Count, float LastAt)> _tries = new();

	private float _droppedAt;

	internal int RememberedTries => _tries.Count;

	/// <summary>Что чинить сейчас, не больше limit. hopeless — сколько расхождений не поддалось и ждёт новой попытки.</summary>
	internal List<string> Confirm(ICollection<string> differing, float now, int limit, out int hopeless)
	{
		hopeless = 0;
		DropForgottenTries(now);
		var confirmed = new List<string>();
		var seenAt = new Dictionary<string, float>(_seenAt);
		_seenAt.Clear();
		foreach (string item in differing)
		{
			bool seenBefore = seenAt.TryGetValue(item, out float firstSeen);
			_seenAt[item] = seenBefore ? firstSeen : now;
			if (!seenBefore || now - firstSeen < ConfirmSeconds)
			{
				continue;
			}
			if (_tries.TryGetValue(item, out var tries) && now - tries.LastAt > TriesForgottenSeconds)
			{
				tries = default;
			}
			if (now - tries.LastAt < PauseAfter(tries.Count))
			{
				hopeless++;
				continue;
			}
			if (confirmed.Count < limit)
			{
				_tries[item] = (tries.Count + 1, now);
				confirmed.Add(item);
			}
		}
		return confirmed;
	}

	// раз в минуту: иначе за долгую партию здесь копились бы все места, когда-либо починенные
	private void DropForgottenTries(float now)
	{
		if (now - _droppedAt < FirstPauseSeconds)
		{
			return;
		}
		_droppedAt = now;
		var forgotten = new List<string>();
		foreach (var item in _tries)
		{
			if (now - item.Value.LastAt > TriesForgottenSeconds)
			{
				forgotten.Add(item.Key);
			}
		}
		foreach (string item in forgotten)
		{
			_tries.Remove(item);
		}
	}

	private static float PauseAfter(int tries)
	{
		return tries < MaxTries ? 0f : Mathf.Min(LongestPauseSeconds, FirstPauseSeconds * (1 << Mathf.Min(tries - MaxTries, 8)));
	}

	/// <summary>Миры сошлись: начатый счёт подтверждений больше ни о чём не говорит. Попытки помним: предмет,
	/// который расходится снова и снова, чинить без конца нельзя.</summary>
	internal void Forget()
	{
		_seenAt.Clear();
	}
}
