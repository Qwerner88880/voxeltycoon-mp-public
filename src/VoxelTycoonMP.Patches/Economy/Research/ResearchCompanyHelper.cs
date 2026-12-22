using System;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Единая точка политики «чья наука спрашивается сейчас» для company-view
// патчей науки (IsUnlocked, IsCompleted, GetProgress, GetRemainingDays,
// GetCompletedDays, Complete). Раньше метод копировался в каждый патч-класс:
// любое изменение политики требовало синхронных правок в 6 файлах, а расхождение
// копий давало бы разные ответы «чья наука» у разных геттеров.
internal static class ResearchCompanyHelper
{
	/// <summary>чья наука спрашивается СЕЙЧАС. На хосте лаборатория
	/// клиента обязана решать по компании ВЛАДЕЛЬЦА (ScopedCompany вокруг
	/// игровых вызовов лаборатории), иначе хост отвечал по своей компании:
	/// «уже изучено» останавливало чужую лабораторию, «не изучено» — жгло
	/// деньги клиента без прогресса.
	/// В контексте операции (проверка рецепта устройства) — компания актора.</summary>
	internal static string ResolveResearchCompanyGuid()
	{
		try
		{
			// 1) активная scoped-компания (лаборатория/деньги на хосте)
			var scoped = ScopedCompany.ActiveOverride;
			if (scoped != null)
			{
				string guid = CompanyRegistry.ByGameId(scoped.Id)?.Guid;
				if (!string.IsNullOrEmpty(guid))
				{
					return guid;
				}
			}
			// 2) хост в контексте операции (DeviceRecipeIntent и т.п.)
			var net = ModEntry.Net;
			if (ModEntry.ReplayingJournal
				|| (net != null && net.IsActive && net.IsHost && MpOpContext.ActorPeerKey != 0))
			{
				string actorGuid = MpOpContext.ActorCompany()?.Guid;
				if (!string.IsNullOrEmpty(actorGuid))
				{
					return actorGuid;
				}
				if (ModEntry.ReplayingJournal)
				{
					// Запись журнала без доверенного актора не должна проверяться
					// по науке MainRecord (хост-компании).
					return null;
				}
			}
			// 3) клиент — своя компания (прежнее поведение), даже когда его сессия
			// уже неактивна
			if (net != null && !net.IsHost)
			{
				return CompanyClient.MyCompanyGuid;
			}
			// 4) без сети вовсе или хост без контекста — своя (соло/coop). В одиночной
			// игре день лаборатории пишется в запись главной компании, и читать науку
			// надо оттуда же: пустой guid оставлял ванильный результат — тост
			// «исследование завершено», а постройка не открывается
			return CompanyRegistry.MainRecord?.Guid;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ResearchCompanyHelper.ResolveResearchCompanyGuid", swallowed);
			return ModEntry.ReplayingJournal ? null : CompanyRegistry.MainRecord?.Guid;
		}
	}

	/// <summary>H-1/R-5: в coop активный гость не исполняет Lab.Update, поэтому
	/// ванильный CompletedDays у него не растёт. Хост шлёт __coop_main__ прогресс
	/// через CompanyResearchSync; геттеры клиента используют его как fallback.</summary>
	internal static bool TryCoopClientProgressDays(Research research, out int days)
	{
		days = 0;
		var net = ModEntry.Net;
		if (research == null || CompanyResearch.IsSeparateActive || net == null || !net.IsActive || net.IsHost)
		{
			return false;
		}
		days = CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, research.AssetId);
		return days > 0;
	}
}
