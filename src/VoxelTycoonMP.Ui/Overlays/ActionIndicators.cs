using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Значки над местом действия, пока команда клиента ждёт ответа хоста: «отправлено», «применено», «отклонено».
internal class ActionIndicators : MonoBehaviour
{
	private enum Phase
	{
		Pending,
		Slow,
		Rejected,
		Lost
	}

	private sealed class Item
	{
		public long OpSeq;

		public MsgType Kind;

		public Vector3 World;

		public bool HasWorld;

		public float SentAt;

		public Phase Phase;

		public float RejectedAt;

		public string Label = "";
	}

	private const float SlowAfter = 1.5f;

	private const float LostAfter = 6f;

	private const float RejectedShown = 2f;

	private const float GarbageAfter = 30f;

	private static ActionIndicators _current;

	private static readonly object _gate = new();

	private static readonly List<Item> _items = new();

	private static bool _subscribed;

	private static GUIStyle _style;

	private static readonly string[] SpinnerFrames = { "|", "/", "—", "\\" };

	private static string _slowLabel = "";

	private static int _slowLabelFrame = -1;

	// Переиспользуемые буферы отрисовки: OnGUI вызывается минимум дважды за кадр
	// (Layout + Repaint) плюс на события ввода — горячий путь держим без аллокаций.
	private readonly List<Item> _drawItems = new();

	private readonly GUIContent _content = new();

	public static void Ensure()
	{
		try
		{
			if (!_subscribed)
			{
				NetSession.CommandSent += OnCommandSent;
				_subscribed = true;
			}
			if (_current == null)
			{
				var root = new GameObject("VTMP_ActionIndicators");
				DontDestroyOnLoad(root);
				_current = root.AddComponent<ActionIndicators>();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"ActionIndicators.Ensure failed: {ex.Message}");
		}
	}

	public static void Shutdown()
	{
		try
		{
			if (_subscribed)
			{
				NetSession.CommandSent -= OnCommandSent;
				_subscribed = false;
			}
			lock (_gate)
			{
				_items.Clear();
			}
			if (_current != null)
			{
				Destroy(_current.gameObject);
				_current = null;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ActionIndicators.Shutdown failed: {ex.Message}");
		}
	}

	private static void OnCommandSent(long opSeq, string wrappedJson)
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || net.IsHost)
			{
				return;
			}
			// Тип и координаты достаём сканом текста, без MpJson.Deserialize: событие
			// приходит на каждую отправку из WrapCommand (NetSession.Send), и тяжёлые
			// команды (TrackBuildConfirmed с десятками сегментов) иначе парсились бы
			// повторно. Тип, как и соседний подписчик этого события PendingCommands.OnSent,
			// берём NetSession.ExtractTypePublic, X/Y/Z — ExtractTopLevelCoords ниже
			var kind = MsgType.Hello;
			try
			{
				kind = NetSession.ExtractTypePublic(wrappedJson);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"ActionIndicators.OnCommandSent: NetSession.ExtractTypePublic failed: {ex.Message}");
			}
			ExtractTopLevelCoords(wrappedJson, out int x, out int y, out int z);
			var indicator = new Item
			{
				OpSeq = opSeq,
				Kind = kind,
				SentAt = Time.unscaledTime,
				Phase = Phase.Pending
			};
			if (IsTileCommand(kind) || x != 0 || y != 0 || z != 0)
			{
				indicator.World = new Vector3(x + 0.5f, y, z + 0.5f);
				indicator.HasWorld = true;
			}
			lock (_gate)
			{
				_items.Add(indicator);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ActionIndicators.OnCommandSent skipped: {ex.Message}");
		}
	}

	// Клиентские команды с top-level X/Y/Z (PROTOCOL.md): их координаты — мировая точка
	// «здесь происходит действие», даже нулевые. MpJson не пишет поля, равные инициализатору
	// (CompactResolver), а у NetMessage.X/Y/Z инициализатора нет — тайл (0, 0, 0) уходит в провод
	// вовсе без полей координат, и одна лишь проверка «хоть одна ненулевая» отправляла значок
	// такого тайла к курсору мыши, а не в место действия. Второе условие (ненулевая координата
	// в тексте) оставлено как страховка на случай новой тайловой команды вне этого списка.
	private static bool IsTileCommand(MsgType kind)
	{
		return kind is MsgType.BuildIntent
			or MsgType.TNTIntent
			or MsgType.DeviceRecipeIntent
			or MsgType.DeviceEnabledIntent
			or MsgType.DeviceSwapIntent
			or MsgType.FilterIntent
			or MsgType.MineEnabledIntent
			or MsgType.StorageItemIntent;
	}

	// X/Y/Z верхнего уровня без десериализации всего сообщения. Поля X/Y/Z есть и во
	// вложенных DTO (TrackSegmentDto, BridgeSegmentDto, BuildingRefDto…), поэтому
	// скан считает глубину и принимает совпадения только на верхнем уровне; содержимое
	// строк пропускаем — в json-в-строке (PayloadJson, ReportJson…) скобки идут сырыми
	// и иначе сбивали бы глубину. Кавычка + одиночная буква X/Y/Z + кавычка + ':' вне
	// строки — всегда имя поля: после строкового значения идёт ',' или '}', не ':'.
	// Как и в NetSession.ExtractType, рассчитано на компактный JSON MpJson (Formatting.None).
	private static void ExtractTopLevelCoords(string json, out int x, out int y, out int z)
	{
		x = 0;
		y = 0;
		z = 0;
		if (string.IsNullOrEmpty(json))
		{
			return;
		}
		bool inString = false;
		bool escaped = false;
		int depth = 0;
		for (int i = 0; i < json.Length; i++)
		{
			char c = json[i];
			if (inString)
			{
				if (escaped)
				{
					escaped = false;
				}
				else if (c == '\\')
				{
					escaped = true;
				}
				else if (c == '"')
				{
					inString = false;
				}
				continue;
			}
			if (c == '"')
			{
				if (depth == 1
					&& i + 3 < json.Length
					&& (json[i + 1] == 'X' || json[i + 1] == 'Y' || json[i + 1] == 'Z')
					&& json[i + 2] == '"'
					&& json[i + 3] == ':')
				{
					if (TryReadIntAt(json, i + 4, out int value))
					{
						if (json[i + 1] == 'X')
						{
							x = value;
						}
						else if (json[i + 1] == 'Y')
						{
							y = value;
						}
						else
						{
							z = value;
						}
					}
				}
				inString = true;
				continue;
			}
			if (c == '{' || c == '[')
			{
				depth++;
			}
			else if (c == '}' || c == ']')
			{
				depth--;
				if (depth <= 0)
				{
					// корневой объект закончился — верхнего уровня дальше нет
					return;
				}
			}
		}
	}

	private static bool TryReadIntAt(string json, int start, out int value)
	{
		value = 0;
		int pos = start;
		bool negative = pos < json.Length && json[pos] == '-';
		if (negative)
		{
			pos++;
		}
		bool any = false;
		while (pos < json.Length && json[pos] >= '0' && json[pos] <= '9')
		{
			value = value * 10 + (json[pos] - '0');
			any = true;
			pos++;
		}
		if (negative)
		{
			value = -value;
		}
		return any;
	}

	private void Update()
	{
		float now = Time.unscaledTime;
		lock (_gate)
		{
			for (int index = _items.Count - 1; index >= 0; index--)
			{
				var indicator = _items[index];
				if (now - indicator.SentAt > GarbageAfter)
				{
					_items.RemoveAt(index);
				}
				else if (indicator.Phase == Phase.Rejected)
				{
					if (now - indicator.RejectedAt > RejectedShown)
					{
						_items.RemoveAt(index);
					}
				}
				else if (!PendingCommands.TryGetState(indicator.OpSeq, out var state, out int commandState))
				{
					_items.RemoveAt(index);
				}
				else
				{
					switch (state)
					{
						case PendingCommands.State.Applied:
							_items.RemoveAt(index);
							break;
						case PendingCommands.State.Rejected:
							indicator.Phase = Phase.Rejected;
							indicator.RejectedAt = now;
							// надпись значка собираем один раз при переходе в фазу, а не на каждый GUI-event
							indicator.Label = "✕ " + PendingCommands.DescribeCode(commandState);
							// тост не дублируем: состояние Rejected ставится только PendingCommands.OnAck,
							// который уже показал уведомление с точной причиной (rejectReason); здесь
							// остаётся только мировой маркер «✕ причина»
							break;
						default:
							{
								float age = now - indicator.SentAt;
								if (age > LostAfter)
								{
									indicator.Phase = Phase.Lost;
								}
								else if (age > SlowAfter)
								{
									indicator.Phase = Phase.Slow;
								}
								break;
							}
					}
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
		EnsureStyle();
		lock (_gate)
		{
			if (_items.Count == 0)
			{
				return;
			}
			_drawItems.Clear();
			_drawItems.AddRange(_items);
		}
		Vector2 point = default;
		for (int i = 0; i < _drawItems.Count; i++)
		{
			var indicator = _drawItems[i];
			if (indicator.HasWorld)
			{
				var screenPoint = main.WorldToScreenPoint(indicator.World);
				if (screenPoint.z <= 0f)
				{
					continue;
				}
				point = new Vector2(screenPoint.x, Screen.height - screenPoint.y);
			}
			else
			{
				var mouse = Input.mousePosition;
				point = new Vector2(mouse.x, Screen.height - mouse.y);
			}
			DrawItem(indicator, point);
		}
	}

	private void DrawItem(Item item, Vector2 point)
	{
		string label;
		Color dotColor;
		switch (item.Phase)
		{
			case Phase.Rejected:
				label = item.Label;
				dotColor = new Color32(0xAC, 0x37, 0x2F, 0xFF);
				break;
			case Phase.Lost:
				label = MpStrings.Get("mp_action_updating");
				dotColor = new Color32(0x9F, 0x63, 0x12, 0xFF);
				break;
			case Phase.Slow:
				label = SlowLabel();
				dotColor = new Color32(0x9F, 0x63, 0x12, 0xFF);
				break;
			default:
				label = Spinner();
				dotColor = new Color32(0x5E, 0x7D, 0x2E, 0xFF);
				break;
		}
		_content.text = label;
		var size = _style.CalcSize(_content);
		var rect = new Rect(point.x + 16f, point.y - size.y * 0.5f - 6f, size.x + 28f, size.y + 12f);
		RemoteCursorOverlay.DrawPill(new Rect(rect.x + 1f, rect.y + 2f, rect.width, rect.height), new Color(0f, 0f, 0f, 0.20f));
		RemoteCursorOverlay.DrawPill(new Rect(rect.x - 1f, rect.y - 1f, rect.width + 2f, rect.height + 2f),
			new Color32(0xB5, 0xAF, 0xA0, 0xE6));
		RemoteCursorOverlay.DrawPill(rect, new Color(0.984f, 0.976f, 0.941f, 0.957f));
		RemoteCursorOverlay.DrawOverlayDot(rect.x + 12f, rect.y + rect.height * 0.5f, 3.5f, dotColor);
		GUI.color = Color.white;
		GUI.Label(new Rect(rect.x + 20f, rect.y, rect.width - 24f, rect.height), _content, _style);
		if (item.HasWorld)
		{
			DrawGhostMark(point, WithAlpha(dotColor, 0.85f));
		}
	}

	private static Color WithAlpha(Color color, float alpha)
	{
		return new Color(color.r, color.g, color.b, alpha);
	}

	private static void DrawGhostMark(Vector2 point, Color color)
	{
		GUI.color = color;
		float halfSize = 10f;
		GUI.DrawTexture(new Rect(point.x - halfSize, point.y - 1f, halfSize * 2f, 2f), Texture2D.whiteTexture);
		GUI.DrawTexture(new Rect(point.x - 1f, point.y - halfSize, 2f, halfSize * 2f), Texture2D.whiteTexture);
		GUI.color = Color.white;
	}

	private static string Spinner()
	{
		return SpinnerFrames[(int)(Time.unscaledTime * 8f) % SpinnerFrames.Length];
	}

	// Надпись Slow-фазы меняется только со сменой кадра спиннера (8 раз/с) —
	// кэшируем по кадру, чтобы не склеивать строку на каждый GUI-event.
	private static string SlowLabel()
	{
		int frame = (int)(Time.unscaledTime * 8f) % SpinnerFrames.Length;
		if (frame != _slowLabelFrame)
		{
			_slowLabelFrame = frame;
			_slowLabel = SpinnerFrames[frame] + " " + MpStrings.Get("mp_action_unknown");
		}
		return _slowLabel;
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
