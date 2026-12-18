using System;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;
// Окно игроков, вкладка участников: список игроков, переход к игроку, права гостей.
public partial class PlayersWindow
{
	private string _playersSignature;

	private string _permissionsSignature;

	private void AddSoloNotice(Transform root)
	{
		var notice = MpUi.MakeText(root, MpStrings.Get("mp_solo_notice"), 12, MpUi.WarnColor);
		notice.alignment = TextAnchor.MiddleLeft;
		AddPartyButton(root, "OpenMultiplayerSettings", MpStrings.Get("mp_open_settings"), PartyButtonKind.WideSecondary, () =>
		{
			MpUi.CloseIfOpen<PlayersWindow>();
			MpSettingsTab.OpenSettingsAtMultiplayerTab();
		});
	}

	private void RebuildPlayers()
	{
		var playersRoot = _playersRoot;
		if (playersRoot == null)
		{
			return;
		}
		try
		{
			var net = ModEntry.Net;
			string playersSignature = BuildPlayersSignature();
			if (playersSignature == _playersSignature && playersRoot.childCount > 0)
			{
				return;
			}
			// фиксируем сигнатуру на успешных выходах ниже, до построения кэш невалиден:
			// исключение в середине rebuild иначе «замораживало» вкладку до изменения данных
			_playersSignature = null;
			MpLog.Dbg("UI rebuild PlayersWindow/Игроки");
			for (int childIndex = playersRoot.childCount - 1; childIndex >= 0; childIndex--)
			{
				Destroy(playersRoot.GetChild(childIndex).gameObject);
			}
			if (net == null || !net.IsActive)
			{
				AddCaption(playersRoot, MpStrings.Get("mp_solo_notice"));
				_playersSignature = playersSignature;
				return;
			}
			var players = PlayerRegistry.Players;
			AddInvitePlate(playersRoot);
			AddPlayersHeader(playersRoot, players.Count);
			if (players.Count == 0)
			{
				AddCaption(playersRoot, net.IsHost ? MpStrings.Get("mp_noone_connected") : MpStrings.Get("mp_players_list_pending"));
				AddPlayersStatusLine(playersRoot);
				_playersSignature = playersSignature;
				return;
			}
			_avatarRetryNeeded = false;
			foreach (var player in players)
			{
				AddPlayerRow(playersRoot, player);
			}
			AddPlayersStatusLine(playersRoot);
			_playersSignature = _avatarRetryNeeded ? null : playersSignature;
		}
		catch (Exception ex)
		{
			MpLog.Error($"RebuildPlayers failed: {ex.Message}");
		}
	}

	private void AddPlayerRow(Transform root, PlayerRegistry.Entry player)
	{
		var rowObject = LayoutHelper.AddUIChild(root, "PlayerRow");
		var panel = rowObject.AddComponent<Panel>();
		panel.CornersType = PanelCornerType.Round3;
		panel.color = player.PlayerId == MultiplayerState.MyPlayerId ? new Color32(0xfa, 0xfa, 0xfa, 0xff) : PartyWhite;
		LayoutHelper.MakeLayoutGroup(rowObject.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset((int)MpUi.Scaled(8f), (int)MpUi.Scaled(8f), (int)MpUi.Scaled(5f), (int)MpUi.Scaled(5f)),
			MpUi.Scaled(9f), TextAnchor.MiddleLeft, LayoutHelper.ChildSizing.ChildControlsSize);
		var rowLayout = rowObject.AddComponent<LayoutElement>();
		rowLayout.minHeight = PartyRowHeight;
		rowLayout.preferredHeight = PartyRowHeight;
		var color = MpUi.ColorOf(player.ColorHex, player.Name);
		AddPlayerAvatar(rowObject.transform, player, color);
		string playerName = string.IsNullOrEmpty(player.Name) ? PlayerRegistry.NameOf(player.PlayerId) : player.Name;
		var nameLabel = MpUi.MakeText(rowObject.transform, MpUi.Ellipsis(playerName, 26), 15, PartyText, bold: true);
		nameLabel.alignment = TextAnchor.MiddleLeft;
		nameLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
		nameLabel.gameObject.AddComponent<LayoutElement>();
		string role = player.IsHost ? MpStrings.Get("mp_host_label") : MpStrings.Get("mp_ui_guest");
		if (player.PlayerId == MultiplayerState.MyPlayerId)
		{
			role = $"{MpStrings.Get("mp_you")} · {role}";
		}
		role = role.ToUpperInvariant();
		var roleLabel = MpUi.MakeText(rowObject.transform, role, 10, PartyMuted, bold: true);
		roleLabel.alignment = TextAnchor.MiddleLeft;
		roleLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
		roleLabel.gameObject.AddComponent<LayoutElement>();
		var spacer = LayoutHelper.AddUIChild(rowObject.transform, "Spacer");
		spacer.AddComponent<LayoutElement>().flexibleWidth = 1f;
		string stateLabel = player.State switch
		{
			PlayerRegistry.PlayerState.Joining => MpStrings.Get("mp_state_joining"),
			PlayerRegistry.PlayerState.Recovering => MpStrings.Get("mp_state_recovering"),
			_ => player.IsHost ? MpStrings.Get("mp_ui_online") : MpStrings.Get("mp_ui_ingame"),
		};
		if (!player.IsHost && player.PingMs >= 0 && player.State == PlayerRegistry.PlayerState.Playing)
		{
			stateLabel = $"{stateLabel} · {MpStrings.Get("mp_ping", player.PingMs)}";
		}
		var statusGroup = LayoutHelper.AddUIChild(rowObject.transform, "Status");
		LayoutHelper.MakeLayoutGroup(statusGroup.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, 0, 0), MpUi.Scaled(4f), TextAnchor.MiddleRight, LayoutHelper.ChildSizing.ChildControlsSize);
		var dotGo = LayoutHelper.AddUIChild(statusGroup.transform, "StatusDot");
		var dot = dotGo.AddComponent<Panel>();
		dot.CornersType = PanelCornerType.Round3;
		dot.color = PartyGreen;
		var dotLayout = dotGo.AddComponent<LayoutElement>();
		dotLayout.preferredWidth = MpUi.Scaled(6f);
		dotLayout.preferredHeight = MpUi.Scaled(6f);
		var statusText = MpUi.MakeText(statusGroup.transform, stateLabel, 10, PartyMuted);
		statusText.alignment = TextAnchor.MiddleRight;
		statusText.horizontalOverflow = HorizontalWrapMode.Overflow;
		statusText.gameObject.AddComponent<LayoutElement>();
		var button = rowObject.AddComponent<ButtonEx>();
		button.targetGraphic = panel;
		button.onClick.AddListener(() =>
		{
			ShowPlayer(player);
		});
		Tooltip.For(button, MpStrings.Get("mp_click_hint"), null);
	}

	private void ShowPlayer(PlayerRegistry.Entry player)
	{
		try
		{
			if (player.PlayerId != MultiplayerState.MyPlayerId)
			{
				// «к игроку» = область его камеры, не точка наведения курсора;
				// на курсор откатываемся только если камера ещё не пришла (первые секунды после входа)
				if (!CursorSync.TryGetPlayerCameraPosition(player.PlayerId, out var position)
					&& !CursorSync.TryGetPlayerPosition(player.PlayerId, out position))
				{
					ModEntry.ShowNotification(MpStrings.Get("mp_cannot_see", player.Name));
				}
				else
				{
					PresenceMarkers.MoveCameraTo(position);
					Close();
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ShowPlayer failed: {ex.Message}");
		}
	}

	private static void BroadcastPermissions()
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsHost)
			{
				// отложенная операция, поданная до этого изменения, сверяется с ревизией
				// на момент подачи
				Permissions.Revision++;
				net.Broadcast(MpJson.Serialize(Permissions.ToMessage()));
				// отзыв права добивает отложенные команды этого типа
				ModEntry.RevalidateDeferredAgainstPermissions();
				// PersistToMeta — единственная точка персистентности: обновляет MpMeta.Current
				// (все 11 полей) и пишет файл правил один раз; пустое имя сейва — без записи.
				// Раньше здесь ещё точечно дописывали шесть Default* и повторяли SaveCurrentRules
				// — файл правил писался дважды на каждое переключение права.
				Permissions.PersistToMeta(Permissions.MetaSaveFilename);
				net.Broadcast(MpJson.Serialize(MpMeta.ToMessage()));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"BroadcastPermissions failed: {ex.Message}");
		}
	}
}
