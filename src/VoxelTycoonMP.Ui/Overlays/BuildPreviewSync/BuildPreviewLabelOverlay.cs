using UnityEngine;

namespace VoxelTycoonMP.Ui;

// Светлая карточка подписи чужого превью постройки. Живёт на объекте-якоре
// (бывшая TextMesh-подпись): позиция в мире та же, рисунок — через IMGUI.
internal sealed class BuildPreviewLabelOverlay : MonoBehaviour
{
	private string _text = "";

	private Color _playerColor = Color.white;

	private Color _statusColor = Color.white;

	private string _title = "";

	private string _detail = "";

	private string _status = "";

	private GUIStyle _titleStyle;

	private GUIStyle _detailStyle;

	private GUIStyle _statusStyle;

	private GUIContent _titleContent;

	private GUIContent _detailContent;

	private GUIContent _statusContent;

	private Vector2 _titleSize;

	private Vector2 _detailSize;

	private Vector2 _statusSize;

	private bool _dirty = true;

	public void SetText(string text, Color playerColor, Color statusColor)
	{
		text ??= "";
		if (text == _text && playerColor == _playerColor && statusColor == _statusColor)
		{
			return;
		}
		_text = text;
		_playerColor = playerColor;
		_statusColor = statusColor;
		string[] lines = text.Split('\n');
		_title = lines.Length > 0 ? lines[0] : "";
		_detail = lines.Length > 1 ? lines[1] : "";
		_status = lines.Length > 2 ? lines[2] : "";
		_dirty = true;
	}

	private void OnGUI()
	{
		if (string.IsNullOrEmpty(_title))
		{
			return;
		}
		var camera = Camera.main;
		if (camera == null)
		{
			return;
		}
		Vector3 screenPosition = camera.WorldToScreenPoint(transform.position);
		if (screenPosition.z <= 0f)
		{
			return;
		}
		if (_titleStyle == null)
		{
			CreateStyles();
		}
		if (_dirty)
		{
			RebuildContent();
			_dirty = false;
		}

		const float PadLeft = 10f;
		const float PadRight = 10f;
		const float PadTop = 7f;
		const float PadBottom = 7f;
		const float DotArea = 13f;
		float innerWidth = Mathf.Max(_titleSize.x + DotArea,
			Mathf.Max(_detailSize.x, _statusSize.x + DotArea));
		float width = innerWidth + PadLeft + PadRight;
		float height = PadTop + _titleSize.y + 2f + _detailSize.y + 2f + _statusSize.y + PadBottom;
		float bottom = Screen.height - screenPosition.y - 4f;
		float left = Mathf.Clamp(screenPosition.x - width * 0.5f, 4f, Mathf.Max(4f, Screen.width - width - 4f));
		float top = Mathf.Max(4f, bottom - height);
		var card = new Rect(left, top, width, height);
		RemoteCursorOverlay.DrawRoundedRect(new Rect(card.x + 1f, card.y + 2f, card.width, card.height), 8f,
			new Color(0f, 0f, 0f, 0.20f));
		RemoteCursorOverlay.DrawRoundedRect(new Rect(card.x - 1f, card.y - 1f, card.width + 2f, card.height + 2f), 9f,
			new Color32(0xB5, 0xAF, 0xA0, 0xE6));
		RemoteCursorOverlay.DrawRoundedRect(card, 8f, new Color(0.984f, 0.976f, 0.941f, 0.957f));

		float textX = left + PadLeft + DotArea;
		float y = top + PadTop;
		RemoteCursorOverlay.DrawOverlayDot(left + PadLeft + 5f, y + _titleSize.y * 0.5f, 3.5f, _playerColor);
		GUI.Label(new Rect(textX, y, _titleSize.x + 2f, _titleSize.y), _titleContent, _titleStyle);
		y += _titleSize.y + 2f;
		GUI.Label(new Rect(left + PadLeft, y, _detailSize.x + 2f, _detailSize.y), _detailContent, _detailStyle);
		y += _detailSize.y + 2f;
		RemoteCursorOverlay.DrawOverlayDot(left + PadLeft + 5f, y + _statusSize.y * 0.5f, 3.5f, _statusColor);
		GUI.Label(new Rect(textX, y, _statusSize.x + 2f, _statusSize.y), _statusContent, _statusStyle);
	}

	private void CreateStyles()
	{
		_titleStyle = new GUIStyle(GUI.skin.label)
		{
			fontSize = 12,
			alignment = TextAnchor.MiddleLeft,
			fontStyle = FontStyle.Bold,
			richText = false,
			wordWrap = false,
			clipping = TextClipping.Overflow
		};
		_titleStyle.normal.textColor = new Color32(0x27, 0x2F, 0x2A, 0xFF);
		_detailStyle = new GUIStyle(GUI.skin.label)
		{
			fontSize = 11,
			alignment = TextAnchor.MiddleLeft,
			richText = false,
			wordWrap = false,
			clipping = TextClipping.Overflow
		};
		_detailStyle.normal.textColor = new Color32(0x5B, 0x66, 0x5E, 0xFF);
		_statusStyle = new GUIStyle(GUI.skin.label)
		{
			fontSize = 11,
			alignment = TextAnchor.MiddleLeft,
			fontStyle = FontStyle.Bold,
			richText = false,
			wordWrap = false,
			clipping = TextClipping.Overflow
		};
		_statusStyle.normal.textColor = new Color32(0x27, 0x2F, 0x2A, 0xFF);
	}

	private void RebuildContent()
	{
		_titleContent = new GUIContent(_title);
		_detailContent = new GUIContent(_detail);
		_statusContent = new GUIContent(_status);
		_titleSize = _titleStyle.CalcSize(_titleContent);
		_detailSize = _detailStyle.CalcSize(_detailContent);
		_statusSize = _statusStyle.CalcSize(_statusContent);
	}
}
