using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Notifications;
using VoxelTycoon.Researches;
using VoxelTycoon.UI;
using VoxelTycoon.Utils;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Исследования по компаниям на хосте: день работы лаборатории засчитывается её компании, завершённое рассылается всем.
public static class CompanyResearchSync
{
	private static bool _dirty;


	public static void CompleteDayForCompany(ResearchManager rm, string companyGuid, Research research)
	{
		try
		{
			if (CompanyResearch.IsCompleted(companyGuid, research.AssetId))
			{
				return;
			}
			CompanyResearch.IncrementProgress(companyGuid, research.AssetId);
			int progressDays = CompanyResearch.GetProgressDays(companyGuid, research.AssetId);
			ResearchEventHelper.Fire("ResearchDayCompleted", rm, research);
			if (progressDays >= research.Days)
			{
				CompanyResearch.Complete(companyGuid, research.AssetId);
				ResearchManagerExtensions.InvalidateCache();
				try
				{
					var researches = rm.GetAll();
					for (int i = 0; i < researches.Count; i++)
					{
						researches[i].MarkCategoryDirty();
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"CompanyResearchSync.CompleteDayForCompany failed near rm.GetAll: {ex.Message}");
				}
				ResearchEventHelper.Fire("ResearchCompleted", rm, research);
				ResearchEventHelper.Fire("Changed", rm, null);
				try
				{
					rm.ResearchCompletedFlag = true;
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"CompanyResearchSync.CompleteDayForCompany failed: {ex.Message}");
				}
				// Тост и мигание окна — только о СВОЕЙ компании: CompleteDayForCompany
				// исполняется лишь на хосте (Lab.Update у клиента отключён), и без гейта
				// хост получал бы «исследование завершено» о каждой чужой компании,
				// а владелец-клиент — ни одного. События выше остаются для всех: по ним
				// ResearchSync.OnResearchCompletedHost рассылает ResearchDone клиентам
				if (IsLocalCompany(companyGuid))
				{
					try
					{
						Manager<NotificationManager>.Current.Push((string)S.NotificationResearchCompletedTitle,
							string.Format((string)S.NotificationResearchCompletedMessage, research.DisplayName.ToUpper()),
							new ResearchNotificationAction(), (FontIcon?)FontIcon.FaSolid("\uf0c3"));
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"CompanyResearchSync.CompleteDayForCompany: string.Format failed: {ex.Message}");
					}
					try
					{
						if (!Application.isFocused)
						{
							FlashWindow.Instance.Start();
						}
					}
					catch (Exception ex)
					{
						MpLog.Dbg($"CompanyResearchSync.CompleteDayForCompany failed near Instance.Start: {ex.Message}");
					}
				}
				MpLog.Info(
					$"RESEARCH completed for company {companyGuid.Substring(0, Math.Min(8, companyGuid.Length))}: {research.AssetId}");
				// _dirty не ставим: подписчик ResearchCompleted (ResearchSync.OnResearchCompletedHost)
				// уже синхронно разослал клиентам ResearchDone + полный снимок CompanyResearchSync,
				// а FlushIfDirty следующим тиком отправил бы его точную копию. Без аудитории
				// рассылка заблокирована в обоих путях, а новому клиенту снимок придёт при джойне.
				return;
			}
			_dirty = true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CompleteDayForCompany failed: {ex.Message}");
		}
	}

	public static void FlushIfDirty()
	{
		if (!_dirty)
		{
			return;
		}
		_dirty = false;
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				ResearchSync.SendCompanyResearchSync();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"FlushIfDirty failed: {ex.Message}");
		}
	}

	/// <summary>Компания локального игрока: у клиента — назначенная ему, у хоста —
	/// его собственная (MainRecord), как в ResearchSync.OnResearchCompletedHost.</summary>
	private static bool IsLocalCompany(string companyGuid)
	{
		return string.Equals(companyGuid, CompanyClient.MyCompanyGuid ?? CompanyRegistry.MainRecord?.Guid,
			StringComparison.Ordinal);
	}
}
