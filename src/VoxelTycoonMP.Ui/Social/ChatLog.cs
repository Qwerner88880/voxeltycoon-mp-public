using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// История чата и его сетевая часть: отправка, проверка частоты на хосте, рассылка, отказ.
public static class ChatLog
{
	public sealed class Line
	{
		public int PlayerId;

		public string Author;

		public string Text;

		public Color Color;

		public bool System;

		public bool Rejected;

		public int LocalId;

		public DateTime At;

		public Line()
		{
			Author = "";
			Text = "";
			Color = MpUi.TextColor;
			At = DateTime.Now;
		}
	}

	private const int MaxLength = 300;

	private const int MaxRawInputLength = 1024;

	private const int BufferSize = 200;

	private const int RateLimitCount = 3;

	private const float RateLimitWindow = 5f;

	private static readonly object _gate = new();

	private static readonly List<Line> _lines = new();

	private static readonly Dictionary<int, List<float>> _hostRateByPlayer = new();

	private static int _localCounter;

	public static int Revision { get; private set; }

	public static List<Line> Lines
	{
		get
		{
			lock (_gate)
			{
				return new List<Line>(_lines);
			}
		}
	}

	/// <summary>Событие появления строки для других участников (не своих, не системных):
	/// пульсация/бейдж реагируют сразу, не по тику HUD.</summary>
	public static event Action LineAddedForOthers;

	public static void Clear()
	{
		lock (_gate)
		{
			_lines.Clear();
			_hostRateByPlayer.Clear();
		}
		Revision++;
	}

	private static void Append(Line line)
	{
		bool fromOther = false;
		lock (_gate)
		{
			_lines.Add(line);
			while (_lines.Count > BufferSize)
			{
				_lines.RemoveAt(0);
			}
			fromOther = !line.System && !line.Rejected && line.PlayerId != MultiplayerState.MyPlayerId;
		}
		Revision++;
		if (fromOther)
		{
			try
			{
				LineAddedForOthers?.Invoke();
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("ChatLog.Append: LineAddedForOthers.Invoke", swallowed);
			}
		}
	}

	public static void AddSystem(string text)
	{
		Append(new Line
		{
			System = true,
			Text = MpUi.Sanitize(text, MaxLength),
			Color = MpUi.MutedColor
		});
	}

	public static void Send(string text)
	{
		try
		{
			var net = ModEntry.Net;
			string clean = MpUi.Sanitize(text, MaxLength);
			if (!string.IsNullOrEmpty(clean) && net != null && net.IsActive)
			{
				// SendToHost без пира-хоста молча роняет сообщение (окно реконнекта:
				// IsActive уже поднят, IsConnected ещё нет) — не показываем строку
				// как доставленную; хост шлёт Broadcast и живого соединения не требует
				if (!net.IsHost && !net.IsConnected)
				{
					MpLog.Info("CHAT-DROPPED: no host connection");
					return;
				}
				int localId = ++_localCounter;
				Append(new Line
				{
					PlayerId = MultiplayerState.MyPlayerId,
					Author = MpSettings.DisplayName,
					Text = clean,
					Color = MpSettings.PlayerColorOrAuto,
					LocalId = localId
				});
				var message = new NetMessage
				{
					Type = MsgType.Chat,
					ChatText = clean,
					ChatLocalId = localId,
					PlayerName = MpSettings.DisplayName
				};
				if (net.IsHost)
				{
					message.ActorPlayerId = 0;
					net.Broadcast(MpJson.Serialize(message));
				}
				else
				{
					net.SendToHost(MpJson.Serialize(message));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ChatLog.Send failed: {ex.Message}");
		}
	}

	public static void HandleOnHost(NetMessage msg, int senderPeerKey)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsHost || msg == null)
			{
				return;
			}
			int playerId = OperationStreams.PlayerIdOf(senderPeerKey);
			// незарегистрированный пир (PlayerIdOf→0 = id ХОСТА): его строки не должны
			// ретранслироваться как слова хоста — раньше текст постороннего отображался
			// у всех игроков сообщением хоста (хост сам его не видел)
			if (playerId == 0)
			{
				MpLog.Info($"CHAT-DISCARDED: peer {senderPeerKey} not registered");
				return;
			}
			if (msg.ChatText != null && msg.ChatText.Length > MaxRawInputLength)
			{
				return;
			}
			string clean = MpUi.Sanitize(msg.ChatText, MaxLength);
			if (!string.IsNullOrEmpty(clean))
			{
				if (!AllowByRate(playerId))
				{
					NetSession.SendToPeerKey(senderPeerKey, MpJson.Serialize(new NetMessage
					{
						Type = MsgType.ChatRejected,
						ChatLocalId = msg.ChatLocalId
					}));
					return;
				}
				var relay = new NetMessage
				{
					Type = MsgType.Chat,
					ChatText = clean,
					ChatLocalId = msg.ChatLocalId,
					ActorPlayerId = playerId,
					PlayerName = PlayerRegistry.NameOf(playerId)
				};
				net.Broadcast(MpJson.Serialize(relay));
				ApplyIncoming(relay);
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ChatLog.HandleOnHost failed: {ex.Message}");
		}
	}

	private static bool AllowByRate(int playerId)
	{
		float now = Time.unscaledTime;
		lock (_gate)
		{
			if (!_hostRateByPlayer.TryGetValue(playerId, out var sendTimes))
			{
				sendTimes = new List<float>();
				_hostRateByPlayer[playerId] = sendTimes;
			}
			sendTimes.RemoveAll(t => now - t > RateLimitWindow);
			if (sendTimes.Count >= RateLimitCount)
			{
				return false;
			}
			sendTimes.Add(now);
			return true;
		}
	}

	public static void ApplyIncoming(NetMessage msg)
	{
		try
		{
			if (msg != null && msg.ActorPlayerId != MultiplayerState.MyPlayerId)
			{
				var sender = PlayerRegistry.Find(msg.ActorPlayerId);
				string author = (sender != null && !string.IsNullOrEmpty(sender.Name)) ? sender.Name : MpUi.Sanitize(msg.PlayerName, 40);
				Append(new Line
				{
					PlayerId = msg.ActorPlayerId,
					Author = MpUi.Ellipsis(author, 24),
					Text = MpUi.Sanitize(msg.ChatText, MaxLength),
					Color = MpUi.ColorOf(sender?.ColorHex, author)
				});
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ChatLog.ApplyIncoming failed: {ex.Message}");
		}
	}

	public static void ApplyRejection(NetMessage msg)
	{
		if (msg == null)
		{
			return;
		}
		lock (_gate)
		{
			for (int index = _lines.Count - 1; index >= 0; index--)
			{
				if (_lines[index].LocalId == msg.ChatLocalId && _lines[index].LocalId != 0)
				{
					_lines[index].Rejected = true;
					break;
				}
			}
		}
		Revision++;
	}
}
