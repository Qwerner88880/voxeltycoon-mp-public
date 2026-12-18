using HarmonyLib;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Улучшение штаб-квартиры: клиент шлёт просьбу хосту.
// Патчим UpgradeHeadquarters, а не сам итератор StartUpgradeSequence: скип итератора
// (Prefix=false) возвращает null-Enumerator, и StartCoroutine(null) бросает
// ArgumentNullException на каждый клик «улучшить».
[HarmonyPatch(typeof(CompanyWindow), "UpgradeHeadquarters")]
public static class CompanyWindow_UpgradeHeadquarters_Patch
{
	// Оригинал на клиенте скипается, поэтому игровой дебаунс Ugrading не срабатывает:
	// троттлим повторные клики сами (2 с, как StatsSync.Request) — до приезда результата от хоста.
	private static float _lastIntentSentAt = -999f;

	private static bool Prefix()
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || net.IsHost)
			{
				return true;
			}
			if (Time.unscaledTime - _lastIntentSentAt < 2f)
			{
				return false;
			}
			_lastIntentSentAt = Time.unscaledTime;
			HqUpgradeIntentSender.Send((byte)(Company.Current != null ? Company.Current.Id : 0));
			return false;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("CompanyWindow_UpgradeHeadquarters_Patch.Prefix", swallowed);
			return false;
		}
	}
}
