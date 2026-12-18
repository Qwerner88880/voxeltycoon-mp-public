using System;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Ui;

using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Обновление вкладки мультиплеера, пока открыто окно настроек.
[HarmonyPatch(typeof(SettingsWindow), "OnUpdate")]
public static class SettingsWindow_OnUpdate_Patch
{
	private static int _lastSignature = int.MinValue;

	private static void Postfix(SettingsWindow __instance)
	{
		try
		{
			if (!MpSettingsTab.IsAttachedTo(__instance))
			{
				return;
			}
			// Refresh аллоцирует строки и сканирует реестры, а OnUpdate тикает каждый кадр
			// открытого окна — зовём Refresh только по изменению сигнатуры состояния
			// (как PageSignature в NetworkHomeWindow). Состав — все входы MpSettingsTab.Refresh:
			// мир, роль/стадия, режим партии, аудитория хоста, гостевая компания, пинг клиента.
			// Имя хоста не входит: в ростере оно меняется только переименованием из меню,
			// а не в мире; если ростер всё же сменится, строку обновит ближайший джиттер пинга.
			int signature = TabSignature();
			if (signature == _lastSignature)
			{
				return;
			}
			_lastSignature = signature;
			MpSettingsTab.Refresh();
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SettingsWindow_OnUpdate_Patch.Postfix failed: {ex.Message}");
		}
	}

	private static int TabSignature()
	{
		SessionRole role = SessionController.Role;
		SessionState state = SessionController.State;
		bool isHosting = role == SessionRole.Host && state == SessionState.Hosting;
		bool hasAudience = isHosting && ModEntry.Net != null && ModEntry.Net.HasAudience();
		bool hasGuestCompany = false;
		foreach (var company in CompanyRegistry.Companies)
		{
			if (!company.IsMain)
			{
				hasGuestCompany = true;
				break;
			}
		}
		int hash = 17;
		hash = hash * 31 + (Company.Current != null ? 1 : 0);
		hash = hash * 31 + (int)role;
		hash = hash * 31 + (int)state;
		hash = hash * 31 + (CompanyRegistry.IsSeparate ? 1 : 0);
		hash = hash * 31 + (hasAudience ? 1 : 0);
		hash = hash * 31 + (hasGuestCompany ? 1 : 0);
		hash = hash * 31 + PingSync.RttMs;
		return hash;
	}
}
