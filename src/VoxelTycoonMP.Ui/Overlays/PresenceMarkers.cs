using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Метки «посмотри сюда»: отправка, ограничение частоты на хосте, кольцо на экране у всех.
internal class PresenceMarkers : MonoBehaviour
{
	private sealed class Marker
	{
		public Vector3 World;

		// кэш подписи: OnGUI зовётся на каждое IMGUI-событие (≥2/кадр),
		// GUIContent создаётся один раз при добавлении, текст после не меняется
		public GUIContent Content;

		public Color Color;

		public float ShownAt;
	}

	private const float MarkerSeconds = 5f;

	private static PresenceMarkers _current;

	private static readonly object _gate = new();

	private static readonly List<Marker> _markers = new();

	private static GUIStyle _style;

	// переиспользуемый снимок _markers для OnGUI: событий ≥2/кадр, копия списка
	// на каждое — постоянный GC-шум; Clear не сбрасывает ёмкость, после первого
	// заполнения реаллокаций нет
	private readonly List<Marker> _snapshot = new();

	public static void Ensure()
	{
		try
		{
			if (_current == null)
			{
				var root = new GameObject("VTMP_PresenceMarkers");
				DontDestroyOnLoad(root);
				_current = root.AddComponent<PresenceMarkers>();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PresenceMarkers.Ensure failed: {ex.Message}");
		}
	}

	public static void Shutdown()
	{
		try
		{
			lock (_gate)
			{
				_markers.Clear();
			}
			if (_current != null)
			{
				Destroy(_current.gameObject);
				_current = null;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"PresenceMarkers.Shutdown failed: {ex.Message}");
		}
	}

	// Какие метки видны сейчас: читает самописец стенда
	internal static List<(string Author, Vector3 At)> Shown()
	{
		lock (_gate)
		{
			return _markers.ConvertAll(marker => (marker.Content.text, marker.World));
		}
	}

	public static void MoveCameraTo(Vector3 position)
	{
		try
		{
			GameCameraViewHelper.TryGoTo(position, 70f);
		}
		catch (Exception ex)
		{
			MpLog.Error($"MoveCameraTo failed: {ex.Message}");
		}
	}

	public static void SendLookHere()
	{
		try
		{
			if (ModEntry.Net == null || !ModEntry.Net.IsActive)
			{
				return;
			}
			var voxel = VoxelRaycaster.TryGetVoxelPosition(Input.mousePosition);
			if (!voxel.HasValue)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_hover_world"));
				return;
			}
			SendLookHere(new Vector3(voxel.Value.X + 0.5f, voxel.Value.Y + 1f, voxel.Value.Z + 0.5f));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendLookHere failed: {ex.Message}");
		}
	}

	internal static void SendLookHere(Vector3 point)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive)
			{
				return;
			}
			Add(point, MpSettings.DisplayName, MpSettings.PlayerColorOrAuto);
			var message = new NetMessage
			{
				Type = MsgType.LookHere,
				ActionX = point.x,
				ActionY = point.y,
				ActionZ = point.z,
				PlayerName = MpSettings.DisplayName
			};
			if (net.IsHost)
			{
				// ActorPlayerId = HostPlayerId = 0 — актор хоста (ср. ChatLog.Send)
				message.ActorPlayerId = 0;
				net.Broadcast(MpJson.Serialize(message));
			}
			else
			{
				net.SendToHost(MpJson.Serialize(message));
			}
			ChatLog.AddSystem(MpStrings.Get("mp_shares_point", MpSettings.DisplayName));
		}
		catch (Exception ex)
		{
			MpLog.Error($"SendLookHere failed: {ex.Message}");
		}
	}

	public static void HandleOnHost(NetMessage msg, int senderPeerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net != null && net.IsHost && msg != null)
			{
				msg.ActorPlayerId = OperationStreams.PlayerIdOf(senderPeerKey);
				// незарегистрированный пир (PlayerIdOf→0 = id хоста) не должен
				// транслировать метки от имени хоста — раньше его LookHere уходил
				// всем как метка ХОСТА с именем хоста
				if (msg.ActorPlayerId == 0)
				{
					// LookHere — Ephemeral без join-gate: поток от незарегистрированного пира
					// не ограничен ничем извне, а этот сброс стоит до общего rate-лимитера.
					// Прогоняем его через тот же лимитер (общий бакет id=0), чтобы флуд не
					// раздувал лог хоста записью на КАЖДОЕ входящее сообщение — не чаще 1/2с
					if (AllowLookHereByRate(0))
					{
						MpLog.Info($"LOOKHERE-DISCARDED: peer {senderPeerKey} not registered");
					}
					return;
				}
				msg.PlayerName = PlayerRegistry.NameOf(msg.ActorPlayerId);
				// чат ограничен 3/5с, LookHere — ничем: спам вымывал
				// 200-строчную историю чата у всех и заливал экран кольцами
				if (!AllowLookHereByRate(msg.ActorPlayerId))
				{
					return;
				}
				// Y тоже; и потолок координат — метка уводила камеру за пределы мира
				if (!IsSaneCoord(msg.ActionX) || !IsSaneCoord(msg.ActionY) || !IsSaneCoord(msg.ActionZ))
				{
					return;
				}
				// VT205-08: наружу — только канонические поля LookHere (без чужих полей
				// исходного NetMessage) и не больше SocialRelayMaxBytes.
				string relayJson = SocialRelay.SerializeSocialRelay(msg);
				if (relayJson == null)
				{
					return;
				}
				net.Broadcast(relayJson);
				Apply(msg);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"LookHere relay failed: {ex.Message}");
		}
	}

	// диспетчер хоста — только главный поток, словарь без лока; рост ограничен числом игроков
	private static readonly Dictionary<int, float> _lastLookHereAt = new();

	private static bool IsSaneCoord(float v)
	{
		return !float.IsNaN(v) && !float.IsInfinity(v) && Math.Abs(v) <= 100000f;
	}

	private static bool AllowLookHereByRate(int playerId)
	{
		float now = Time.unscaledTime;
		if (_lastLookHereAt.TryGetValue(playerId, out var lastAt) && now - lastAt < 2f)
		{
			return false;
		}
		_lastLookHereAt[playerId] = now;
		return true;
	}

	public static void Apply(NetMessage msg)
	{
		try
		{
			if (msg != null && (msg.ActorPlayerId != MultiplayerState.MyPlayerId || msg.ActorPlayerId == 0))
			{
				// клиентский путь (HandleCase_LookHere) получает сообщение напрямую из сети,
				// минуя валидацию ретранслятора — тот же гейт, что в HandleOnHost:
				// NaN/Inf/далёкие точки не должны доходить до WorldToScreenPoint и строки чата
				if (!IsSaneCoord(msg.ActionX) || !IsSaneCoord(msg.ActionY) || !IsSaneCoord(msg.ActionZ))
				{
					return;
				}
				var player = PlayerRegistry.Find(msg.ActorPlayerId);
				string author = (player != null && !string.IsNullOrEmpty(player.Name)) ? player.Name : MpUi.Sanitize(msg.PlayerName, 40);
				var color = MpUi.ColorOf(player?.ColorHex, author);
				Add(new Vector3(msg.ActionX, msg.ActionY, msg.ActionZ), author, color);
				ChatLog.AddSystem(MpStrings.Get("mp_shares_point", author));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"LookHere apply failed: {ex.Message}");
		}
	}

	private static void Add(Vector3 world, string author, Color color)
	{
		lock (_gate)
		{
			_markers.Add(new Marker
			{
				World = world,
				Content = new GUIContent(MpUi.Ellipsis(author ?? "", 24)),
				Color = color,
				ShownAt = Time.unscaledTime
			});
		}
		Ensure();
	}

	private void Update()
	{
		float now = Time.unscaledTime;
		lock (_gate)
		{
			for (int index = _markers.Count - 1; index >= 0; index--)
			{
				if (now - _markers[index].ShownAt > MarkerSeconds)
				{
					_markers.RemoveAt(index);
				}
			}
		}
	}

	private void OnGUI()
	{
		var main = Camera.main;
		if (main == null)
		{
			return;
		}
		lock (_gate)
		{
			if (_markers.Count == 0)
			{
				return;
			}
			_snapshot.Clear();
			_snapshot.AddRange(_markers);
		}
		EnsureStyle();
		Rect rect = default;
		for (int i = 0; i < _snapshot.Count; i++)
		{
			var marker = _snapshot[i];
			var screenPoint = main.WorldToScreenPoint(marker.World);
			if (screenPoint.z > 0f)
			{
				float x = screenPoint.x;
				float screenY = Screen.height - screenPoint.y;
				float age = Time.unscaledTime - marker.ShownAt;
				float ringRadius = 18f + Mathf.Sin(age * 3f) * 6f;
				float alpha = Mathf.Clamp01((MarkerSeconds - age) / 0.8f);
				GUI.color = new Color(marker.Color.r, marker.Color.g, marker.Color.b, alpha);
				DrawRing(x, screenY, ringRadius);
				var content = marker.Content;
				var labelSize = _style.CalcSize(content);
				rect = new Rect(x - (labelSize.x + 24f) * 0.5f, screenY + ringRadius + 5f,
					labelSize.x + 24f, labelSize.y + 8f);
				RemoteCursorOverlay.DrawPill(new Rect(rect.x + 1f, rect.y + 2f, rect.width, rect.height),
					new Color(0f, 0f, 0f, 0.20f * alpha));
				RemoteCursorOverlay.DrawPill(new Rect(rect.x - 1f, rect.y - 1f, rect.width + 2f, rect.height + 2f),
					new Color(0.71f, 0.686f, 0.627f, alpha * 0.9f));
				RemoteCursorOverlay.DrawPill(rect, new Color(0.984f, 0.976f, 0.941f, 0.957f * alpha));
				RemoteCursorOverlay.DrawOverlayDot(rect.x + 12f, rect.y + rect.height * 0.5f, 3.5f,
					new Color(marker.Color.r, marker.Color.g, marker.Color.b, alpha));
				GUI.color = Color.white;
				GUI.Label(new Rect(rect.x + 20f, rect.y, rect.width - 24f, rect.height), content, _style);
				GUI.color = Color.white;
			}
		}
	}

	private static void DrawRing(float x, float y, float radius)
	{
		GUI.DrawTexture(new Rect(x - radius, y - radius, radius * 2f, 3f), Texture2D.whiteTexture);
		GUI.DrawTexture(new Rect(x - radius, y + radius - 3f, radius * 2f, 3f), Texture2D.whiteTexture);
		GUI.DrawTexture(new Rect(x - radius, y - radius, 3f, radius * 2f), Texture2D.whiteTexture);
		GUI.DrawTexture(new Rect(x + radius - 3f, y - radius, 3f, radius * 2f), Texture2D.whiteTexture);
	}

	private static void EnsureStyle()
	{
		_style ??= new GUIStyle(GUI.skin.label)
			{
				fontSize = 12,
				alignment = TextAnchor.MiddleCenter,
				richText = false,
				fontStyle = FontStyle.Bold
			};
		_style.normal.textColor = new Color32(0x27, 0x2F, 0x2A, 0xFF);
	}
}
