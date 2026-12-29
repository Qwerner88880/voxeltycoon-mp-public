using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Notifications;
using VoxelTycoon.Researches;
using VoxelTycoon.UI;
using VoxelTycoon.Utils;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Исследования: хост рассылает завершённые, клиент отмечает их у себя.
public static class ResearchSync
{
	public static void OnResearchCompletedHost(Research research)
	{
		try
		{
			if (CompanyResearch.IsSeparateActive)
			{
				string companyGuid = CompanyClient.MyCompanyGuid ?? CompanyRegistry.MainRecord?.Guid;
				try
				{
					// Владелец — только по АКТИВНОМУ scope лаборатории (Push в Prefix и
					// Dispose в Finalizer патча Lab.InvalidateState): scope живёт ровно
					// длительности лабораторного вызова. Статический же
					// LastCompletingLabOwner ставится покадрово и «липнет» между кадрами,
					// поэтому чит-пути Complete/CompleteAll (GameController,
					// ResearchesButton) завершали исследование за владельца последней
					// InvalidateState — чужую компанию; вне лабораторного вызова scope
					// пуст и остаётся fallback-компания хоста
					var scopedOwner = ScopedCompany.ActiveOverride;
					if (scopedOwner != null)
					{
						companyGuid = CompanyRegistry.ByGameId(scopedOwner.Id)?.Guid ?? companyGuid;
					}
				}
				catch (Exception ex)
				{
					MpLog.Dbg($"ResearchSync.OnResearchCompletedHost failed: {ex.Message}");
				}
				CompanyResearch.Complete(companyGuid, research.AssetId);
				var net = ModEntry.Net;
				if (net != null && net.IsActive && net.IsHost)
				{
					string shortGuid = string.IsNullOrEmpty(companyGuid)
						? "?"
						: (companyGuid.Length <= 8 ? companyGuid : companyGuid.Substring(0, 8));
					MpLog.Info($"RESEARCH completed (separate): {research.AssetId} for {shortGuid}");
					if (net.HasAudience())
					{
						net.Broadcast(MpJson.Serialize(new NetMessage
						{
							Type = MsgType.ResearchDone,
							ResearchId = research.AssetId,
							CompanyGuid = companyGuid
						}));
						SendCompanyResearchSync();
					}
				}
			}
			else
			{
				BroadcastResearchCompleted(research);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"OnResearchCompletedHost failed: {ex.Message}");
		}
	}

	private static void BroadcastResearchCompleted(Research research)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience() && research != null)
			{
				net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ResearchDone,
					ResearchId = research.AssetId
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"BroadcastResearchCompleted failed: {ex.Message}");
		}
	}

	public static void ApplyResearchCompleted(NetMessage msg)
	{
		try
		{
			if (CompanyResearch.IsSeparateActive)
			{
				string myCompanyGuid = CompanyClient.MyCompanyGuid;
				bool isMine = myCompanyGuid != null && msg.CompanyGuid == myCompanyGuid;
				if (isMine)
				{
					try
					{
						var researches = LazyManager<ResearchManager>.Current.GetAll();
						for (int i = 0; i < researches.Count; i++)
						{
							if (researches[i].AssetId == msg.ResearchId)
							{
								if (!LazyManager<ResearchManager>.Current.IsCompleted(researches[i]))
								{
									var completedResearch = researches[i];
									LazyManager<ResearchManager>.Current.Complete(completedResearch);
									TryFireResearchChanged();
									NotifyResearchCompleted(completedResearch);
								}
								break;
							}
						}
					}
					catch (Exception ex)
					{
						// клиент: завершение исследования; CompanyResearchSync и следующий снимок доначислят
						MpLog.WorldFault("ResearchSync.ApplyResearchCompleted", ex);
					}
				}
				if (!string.IsNullOrEmpty(msg.CompanyGuid))
				{
					CompanyResearch.Complete(msg.CompanyGuid, msg.ResearchId);
				}
				if (!isMine)
				{
					MpLog.Info($"RESEARCH rx (separate, foreign): {msg.ResearchId} guid={msg.CompanyGuid ?? "<null>"}");
				}
				return;
			}
			var allResearches = LazyManager<ResearchManager>.Current.GetAll();
			for (int i = 0; i < allResearches.Count; i++)
			{
				if (allResearches[i].AssetId == msg.ResearchId)
				{
					var researchManager = LazyManager<ResearchManager>.Current;
					if (!researchManager.IsCompleted(allResearches[i]))
					{
						researchManager.Complete(allResearches[i]);
						// игровой Complete стреляет только ResearchCompleted — без этого
						// дерево исследований на клиенте не обновится до стороннего события
						// (как в isMine-ветке выше)
						TryFireResearchChanged();
						NotifyResearchCompleted(allResearches[i]);
					}
					break;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyResearchCompleted failed: {ex.Message}");
		}
	}

	public static void ApplyCompanyResearchSync(NetMessage msg)
	{
		try
		{
			var completedByCompany = MpJson.Deserialize<Dictionary<string, List<int>>>(msg.PlayerName);
			var progress = string.IsNullOrEmpty(msg.ResearchProgressJson)
				? null
				: MpJson.Deserialize<Dictionary<string, Dictionary<int, int>>>(msg.ResearchProgressJson);
			CompanyResearch.LoadFrom(completedByCompany, CompanyResearch.InheritanceBase, progress);
			if (msg.DepositSlotsJson != null)
			{
				DepositClaims.LoadFromJson(msg.DepositSlotsJson);
			}
			if (!string.IsNullOrEmpty(msg.RegionsJson))
			{
				// хост — единственный источник лицензий: клиент мог не прочитать расширение сейва
				CompanyRegions.LoadFrom(MpJson.Deserialize<Dictionary<string, List<int>>>(msg.RegionsJson));
			}
			MpLog.Info(
				$"RESEARCH sync applied: {(completedByCompany != null ? completedByCompany.Count.ToString() : "0")} company(ies), "
					+ $"progress: {(progress != null ? progress.Count.ToString() : "0")}");
		}
		catch (Exception ex)
		{
			MpLog.Error($"ApplyCompanyResearchSync failed: {ex.Message}");
		}
	}

	public static void SendCompanyResearchSync()
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			var completedByCompany = CompanyResearch.Snapshot();
			net.Broadcast(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.CompanyResearchSync,
				PlayerName = MpJson.Serialize(completedByCompany),
				ResearchProgressJson = MpJson.Serialize(CompanyResearch.ProgressSnapshot()),
				RegionsJson = MpJson.Serialize(CompanyRegions.Snapshot()),
				DepositSlotsJson = DepositClaims.SnapshotJson()
			}));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendCompanyResearchSync failed: {ex.Message}");
		}
	}

	private static void TryFireResearchChanged()
	{
		try
		{
			var field = typeof(ResearchManager).GetField("Changed", BindingFlags.Instance | BindingFlags.NonPublic);
			if (field != null)
			{
				(field.GetValue(LazyManager<ResearchManager>.Current) as Delegate)?.DynamicInvoke();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ResearchSync.TryFireResearchChanged failed: {ex.Message}");
		}
	}

	// Тост и мигание окна — образец ванильного CompleteDay: на клиенте он не исполняется
	// (дни дивертятся патчем на хосте), поэтому уведомление приходится показывать здесь —
	// и в coop-ветке, и владельцу в separate
	private static void NotifyResearchCompleted(Research research)
	{
		Manager<NotificationManager>.Current.Push(
			S.NotificationResearchCompletedTitle,
			string.Format(S.NotificationResearchCompletedMessage, research.DisplayName.ToUpper()),
			new ResearchNotificationAction(),
			FontIcon.FaSolid("\uf0c3"));
		if (!Application.isFocused)
		{
			FlashWindow.Instance.Start();
		}
	}
}
