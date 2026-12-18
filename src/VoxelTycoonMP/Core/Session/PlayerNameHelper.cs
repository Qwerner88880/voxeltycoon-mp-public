using System;
using Steamworks;
using UnityEngine;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Имя игрока по умолчанию: из Steam, иначе имя пользователя системы.
public static class PlayerNameHelper
{
	private const float SteamRetryIntervalSec = 30f;

	private static string _cached;

	private static string _fallback;

	private static float _nextSteamRetryAt;

	public static string GetDisplayName()
	{
		if (_cached != null)
		{
			return _cached;
		}
		// Неудачу Steam не кэшируем на весь процесс: вызов мог прийтись на ещё
		// не инициализированный Steamworks, и имя станет доступно позже. Ретрай
		// ограничен интервалом: DisplayName читается раз за такт открытым окном
		// UI (NetworkHomeWindow.PageSignature), дёргать Steamworks и лог на
		// каждом вызове нельзя.
		if (Time.realtimeSinceStartup >= _nextSteamRetryAt)
		{
			try
			{
				string personaName = SteamFriends.GetPersonaName();
				if (!string.IsNullOrEmpty(personaName))
				{
					_cached = personaName;
					return _cached;
				}
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"PlayerNameHelper.GetDisplayName failed: {ex.Message}");
			}
			_fallback = Environment.UserName;
			_nextSteamRetryAt = Time.realtimeSinceStartup + SteamRetryIntervalSec;
		}
		return _fallback;
	}
}
