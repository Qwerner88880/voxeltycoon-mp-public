using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Гость сверяет с хостом данные мода (лицензии, места, контракты, авторство) по отпечатку из
/// сердцебиения и просит прислать разошедшуюся группу заново.</summary>
internal static class StateHeal
{
	// расхождение моложе — скорее всего новость от хоста ещё в пути: не ошибка, и пересыл не нужен
	private const float LastingSeconds = 8f;

	private sealed class State
	{
		public readonly Dictionary<string, float> StateHealAskedAt = new();

		public readonly Dictionary<string, float> StateMismatchSince = new();

		// Клиент: сверка отпечатков состояния мода с хостом. Только отчёт в лог (что именно
		// разошлось), ресинк зданий остаётся за хешем зданий; повтор одной и той же картины
		// в лог не пишется.
		public string LastStateDiffText;

		public bool LastDiffWasLasting;
	}

	private static readonly WorldSessionData<State> World = new();

	internal static void Reset()
	{
		World.Reset();
	}

	/// <summary>Последний итог сверки состояния мода с хостом: null — сверки ещё не было, пусто — совпало.</summary>
	internal static string LastCheckText => World.Current.LastStateDiffText;

	/// <summary>Расхождение держится, а не догоняет новость от хоста.</summary>
	internal static bool MismatchLasts => World.Current.LastDiffWasLasting && !string.IsNullOrEmpty(World.Current.LastStateDiffText);

	internal static void Compare(NetMessage msg)
	{
		try
		{
			if (string.IsNullOrEmpty(msg.StateFingerprint))
			{
				return;
			}
			// один Compute() на сверку: отпечаток нужен и логу (Diff), и лечению (RequestHeal)
			var local = StateFingerprint.Compute();
			var diffs = StateFingerprint.Diff(msg.StateFingerprint, local);
			string text = string.Join("; ", diffs);
			RequestHeal(msg.StateFingerprint, local);
			bool lasting = HasLastingMismatch(Time.unscaledTime);
			if (text == World.Current.LastStateDiffText && lasting == World.Current.LastDiffWasLasting)
			{
				return;
			}
			World.Current.LastStateDiffText = text;
			World.Current.LastDiffWasLasting = lasting;
			if (diffs.Count > 0)
			{
				if (IsCatchingUp(diffs, lasting))
				{
					MpLog.Info($"STATE-CHECK catching up with host: {text}");
				}
				else
				{
					MpLog.Error($"STATE-CHECK mismatch with host: {text}");
				}
				if (text.Contains("ends:"))
				{
					MpLog.Info($"STATE-CHECK free path ends here: {StateFingerprint.DescribeFreeEnds(12)}");
				}
			}
			else
			{
				MpLog.Info("STATE-CHECK ok: licenses/deposit slots/contracts/authorship/joints match the host");
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StateHeal.Compare", swallowed);
		}
	}

	// Данные мода (лицензии, места, контракты, авторство) — копия хостовых: расхождение лечится
	// повторной рассылкой. Не чаще раза в 30 с на группу; пути и здания так не лечим.
	// localFingerprint — локальный отпечаток из Compare: Compute() обходит все
	// здания, второй раз на ту же сверку его не считаем.
	private static bool HasLastingMismatch(float now)
	{
		foreach (float since in World.Current.StateMismatchSince.Values)
		{
			if (now - since >= LastingSeconds)
			{
				return true;
			}
		}
		return false;
	}

	// Контракты, лицензии и авторство идут отдельными сообщениями и могут отстать от сердцебиения:
	// ошибка — только то, что держится. Одно авторство не ошибка и тогда: его лечит повторный запрос
	internal static bool IsCatchingUp(List<string> diffs, bool lasting)
	{
		return !lasting || diffs.Count == 1 && diffs[0].StartsWith("aut:", StringComparison.Ordinal);
	}

	private static void RequestHeal(string hostFingerprint, Dictionary<string, long> localFingerprint)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || net.IsHost)
		{
			return;
		}
		var wanted = new List<string>();
		float now = Time.unscaledTime;
		var diffKeys = StateFingerprint.DiffKeys(hostFingerprint, localFingerprint);
		// сошедшиеся группы забываем: отсчёт «давно расходится» идёт заново
		foreach (string known in new List<string>(World.Current.StateMismatchSince.Keys))
		{
			if (!diffKeys.Contains(known))
			{
				World.Current.StateMismatchSince.Remove(known);
			}
		}
		foreach (string key in diffKeys)
		{
			bool healable = key == "lic" || key == "dep" || key == "ctr" || key == "aut";
			if (!World.Current.StateMismatchSince.ContainsKey(key))
			{
				World.Current.StateMismatchSince[key] = now;
			}
			bool persistent = now - World.Current.StateMismatchSince[key] >= LastingSeconds;
			if (healable && persistent && (!World.Current.StateHealAskedAt.TryGetValue(key, out float askedAt) || now - askedAt >= 30f))
			{
				World.Current.StateHealAskedAt[key] = now;
				wanted.Add(key);
			}
		}
		// «ends» не лечится пересылкой данных: свободные концы проверяем у хоста по конкретным кускам
		if (diffKeys.Contains("ends") && World.Current.StateMismatchSince.TryGetValue("ends", out float endsSince) && now - endsSince >= LastingSeconds)
		{
			FreeEndHeal.RequestIfDue(net);
		}
		if (wanted.Count == 0)
		{
			return;
		}
		MpLog.Info($"STATE-HEAL: asking host to resend [{string.Join(",", wanted)}]");
		net.SendToHost(MpJson.Serialize(new NetMessage
		{
			Type = MsgType.StateHealRequest,
			StateHealGroups = string.Join(",", wanted)
		}));
	}
}
