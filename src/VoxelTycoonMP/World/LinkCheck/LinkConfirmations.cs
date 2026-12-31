using System.Collections.Generic;

namespace VoxelTycoonMP;

/// <summary>Чинится только то, что разошлось в двух ответах хоста подряд: одно расхождение бывает новостью,
/// которая ещё в пути. Что не удалось починить с трёх раз, на время оставляем в покое.</summary>
internal sealed class LinkConfirmations
{
	private const float ConfirmSeconds = 3f;

	internal const int MaxTries = 3;

	internal const float TriesForgottenSeconds = 600f;

	private readonly Dictionary<string, float> _seenAt = new();

	private readonly Dictionary<string, (int Count, float Since)> _tries = new();

	/// <summary>Что чинить сейчас, не больше limit. hopeless — сколько расхождений уже не поддалось.</summary>
	internal List<string> Confirm(ICollection<string> differing, float now, int limit, out int hopeless)
	{
		hopeless = 0;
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
			if (_tries.TryGetValue(item, out var tries) && now - tries.Since > TriesForgottenSeconds)
			{
				tries = default;
			}
			if (tries.Count >= MaxTries)
			{
				hopeless++;
				continue;
			}
			if (confirmed.Count < limit)
			{
				_tries[item] = (tries.Count + 1, tries.Count == 0 ? now : tries.Since);
				confirmed.Add(item);
			}
		}
		return confirmed;
	}

	/// <summary>Миры сошлись: начатый счёт подтверждений больше ни о чём не говорит. Попытки помним: предмет,
	/// который расходится снова и снова, чинить без конца нельзя.</summary>
	internal void Forget()
	{
		_seenAt.Clear();
	}
}
