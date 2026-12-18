using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Отрисовка курсора другого игрока и подписи с его именем.
internal class RemoteCursorOverlay : MonoBehaviour
{
	private const float CursorSize = 32f;

	private static GUIStyle _nameStyle;

	public string PlayerName = "";

	public int PlayerId = -1;

	private Vector3 _worldPos;

	private bool _hasPosition;

	private bool _lost;

	private bool _activationLogged;

	// Кэш подписи: имя фиксировано за экземпляром, текст меняется только с lost, а
	// OnGUI зовётся минимум дважды за кадр (Layout + Repaint) плюс на события ввода —
	// GUIContent и CalcSize пересобираются лишь при смене lost, не на каждом событии.
	private GUIContent _nameTagContent;

	private Vector2 _nameTagSize;

	private bool _nameTagLost;

	private static Texture2D _cursorTex;

	private static bool _cursorTexTried;

	private static Texture2D _circleTex;

	private static Texture2D _arrowMask;

	private Color PlayerColor
	{
		get
		{
			var player = PlayerId >= 0 ? PlayerRegistry.Find(PlayerId) : null;
			return player != null ? MpUi.ColorOf(player.ColorHex, player.Name) : MpPalette.ForName(PlayerName);
		}
	}

	public void SetState(Vector3 worldPos, bool lost)
	{
		_worldPos = worldPos;
		_hasPosition = true;
		_lost = lost;
		if (!_activationLogged)
		{
			_activationLogged = true;
			MpLog.Info($"CURSOR: remote cursor active for '{PlayerName}'");
		}
	}

	public void SetHidden()
	{
		_hasPosition = false;
	}

	private void OnGUI()
	{
		if (!_hasPosition)
		{
			return;
		}
		var main = Camera.main;
		if (main == null)
		{
			return;
		}
		var screenPosition = main.WorldToScreenPoint(_worldPos);
		if (screenPosition.z <= 0f)
		{
			EnsureAssets();
			var cameraOffset = _worldPos - main.transform.position;
			var cameraDirection = new Vector2(Vector3.Dot(cameraOffset, main.transform.right),
				Vector3.Dot(cameraOffset, main.transform.up));
			if (cameraDirection.sqrMagnitude > 0.0001f)
			{
				cameraDirection.Normalize();
				float cx = Mathf.Clamp(Screen.width * 0.5f + cameraDirection.x * Screen.width * 0.5f, 26f, Screen.width - 26f);
				// Y-ИНВЕРСИЯ «ровно один раз»: IMGUI
				// считает Y ВНИЗ, а vector2.y — проекция на camera.up (ВВЕРХ). Плюс
				// рисовал метку с зеркальной вертикалью; передняя ветка ниже делает
				// Screen.height - y правильно — эта ветка обязана быть симметрична
				float cy = Mathf.Clamp(Screen.height * 0.5f - cameraDirection.y * Screen.height * 0.5f, 26f, Screen.height - 26f);
				DrawColorDot(cx, cy, 9f, _lost ? new Color(1f, 0.75f, 0.3f) : PlayerColor);
			}
			return;
		}
		float x = screenPosition.x;
		float screenY = Screen.height - screenPosition.y;
		if (x < -60f || x > Screen.width + 60f || screenY < -40f || screenY > Screen.height + 40f)
		{
			EnsureAssets();
			float clampedX = Mathf.Clamp(x, 26f, Screen.width - 26f);
			float clampedY = Mathf.Clamp(screenY, 26f, Screen.height - 26f);
			DrawColorDot(clampedX, clampedY, 9f, _lost ? new Color(1f, 0.75f, 0.3f) : PlayerColor);
			return;
		}
		EnsureAssets();
		DrawCursor(x, screenY);
		if (!MpSettings.Data.ShowCursorNames)
		{
			return;
		}
		DrawNameTag(x + 16f, screenY + 10f);
	}

	/// <summary>Подпись игрока: тёмная «таблетка» со скруглёнными краями, цветная точка
	/// игрока слева (тот же цвет, что у метки на карте) и мягкая тень. Скругление —
	/// двумя кругами по краям и прямоугольником между ними: без зависимости от версии
	/// Unity (GUI.DrawTexture с радиусами есть не везде).</summary>
	private void DrawNameTag(float left, float top)
	{
		if (_nameTagContent == null || _nameTagLost != _lost)
		{
			_nameTagLost = _lost;
			string text = _lost ? $"{PlayerName} ({MpStrings.Get("mp_no_link")})" : PlayerName;
			_nameTagContent = new GUIContent(text);
			_nameTagSize = _nameStyle.CalcSize(_nameTagContent);
		}
		float height = Mathf.Max(22f, _nameTagSize.y + 6f);
		const float DotArea = 22f;
		const float RightPadding = 10f;
		float width = DotArea + _nameTagSize.x + RightPadding;
		var body = new Rect(left, top, width, height);
		DrawPill(new Rect(body.x + 1f, body.y + 2f, body.width, body.height), new Color(0f, 0f, 0f, 0.22f));
		DrawPill(new Rect(body.x - 1f, body.y - 1f, body.width + 2f, body.height + 2f),
			new Color32(0xB5, 0xAF, 0xA0, 0xE6));
		DrawPill(body, new Color(0.984f, 0.976f, 0.941f, 0.957f));
		DrawColorDot(body.x + height * 0.5f, body.y + height * 0.5f, 5f,
			_lost ? new Color(1f, 0.75f, 0.3f) : PlayerColor);
		var textRect = new Rect(body.x + DotArea, body.y, _nameTagSize.x + 2f, height);
		GUI.color = Color.white;
		GUI.Label(textRect, _nameTagContent, _nameStyle);
	}

	internal static void DrawPill(Rect rect, Color color)
	{
		var circle = CircleTexture();
		float radius = rect.height * 0.5f;
		GUI.color = color;
		if (circle != null)
		{
			GUI.DrawTexture(new Rect(rect.x, rect.y, rect.height, rect.height), circle, 0, true);
			GUI.DrawTexture(new Rect(rect.xMax - rect.height, rect.y, rect.height, rect.height), circle, 0, true);
		}
		GUI.DrawTexture(new Rect(rect.x + radius, rect.y, Mathf.Max(0f, rect.width - rect.height), rect.height),
			Texture2D.whiteTexture);
		GUI.color = Color.white;
	}

	internal static void DrawOverlayDot(float cx, float cy, float radius, Color color)
	{
		var texture = CircleTexture();
		if (texture == null)
		{
			return;
		}
		GUI.color = color;
		GUI.DrawTexture(new Rect(cx - radius, cy - radius, radius * 2f, radius * 2f), texture, 0, true);
		GUI.color = Color.white;
	}

	internal static void DrawRoundedRect(Rect rect, float radius, Color color)
	{
		var circle = CircleTexture();
		if (circle == null)
		{
			return;
		}
		radius = Mathf.Min(radius, Mathf.Min(rect.width, rect.height) * 0.5f);
		float d = radius * 2f;
		GUI.color = color;
		GUI.DrawTexture(new Rect(rect.x, rect.y, d, d), circle, 0, true);
		GUI.DrawTexture(new Rect(rect.xMax - d, rect.y, d, d), circle, 0, true);
		GUI.DrawTexture(new Rect(rect.x, rect.yMax - d, d, d), circle, 0, true);
		GUI.DrawTexture(new Rect(rect.xMax - d, rect.yMax - d, d, d), circle, 0, true);
		GUI.DrawTexture(new Rect(rect.x + radius, rect.y, Mathf.Max(0f, rect.width - d), rect.height),
			Texture2D.whiteTexture);
		GUI.DrawTexture(new Rect(rect.x, rect.y + radius, rect.width, Mathf.Max(0f, rect.height - d)),
			Texture2D.whiteTexture);
		GUI.color = Color.white;
	}

	private static Texture2D CursorTexture()
	{
		if (_cursorTexTried)
		{
			return _cursorTex;
		}
		_cursorTexTried = true;
		try
		{
			_cursorTex = R.Textures.Cursor;
			if (_cursorTex != null)
			{
				MpLog.Info($"CURSOR: loaded game cursor texture via R.Textures.Cursor ({_cursorTex.width}x{_cursorTex.height})");
				return _cursorTex;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"CURSOR: R.Textures.Cursor threw: {ex.Message}");
		}
		try
		{
			_cursorTex = Resources.Load<Texture2D>("Textures/cursor");
			if (_cursorTex != null)
			{
				MpLog.Info($"CURSOR: loaded game cursor texture via Resources.Load ({_cursorTex.width}x{_cursorTex.height})");
			}
			else
			{
				MpLog.Error("CURSOR: Resources.Load returned null");
			}
		}
		catch (Exception loadError)
		{
			MpLog.Error($"CURSOR: Resources.Load threw: {loadError.Message}");
		}
		return _cursorTex;
	}

	private static void DrawCursor(float screenX, float screenY)
	{
		var texture = CursorTexture();
		if (texture == null)
		{
			DrawFallbackArrow(screenX, screenY - 2f, 24f);
			return;
		}
		float cursorWidth = CursorSize * MpSettings.Data.CursorSize;
		float cursorHeight = CursorSize * MpSettings.Data.CursorSize;
		float hotspotX = 3f / CursorSize;
		float hotspotY = 0.875f;
		var rect = new Rect(screenX - hotspotX * cursorWidth, screenY - (1f - hotspotY) * cursorHeight, cursorWidth, cursorHeight);
		GUI.color = new Color(1f, 1f, 1f, Mathf.Clamp(MpSettings.Data.CursorOpacity, 0.25f, 1f));
		GUI.DrawTexture(rect, texture, 0, true);
	}

	private static void DrawColorDot(float cx, float cy, float r, Color color)
	{
		var texture = CircleTexture();
		if (texture != null)
		{
			var rect = new Rect(cx - r, cy - r, r * 2f, r * 2f);
			GUI.color = new Color(0f, 0f, 0f, 0.7f);
			GUI.DrawTexture(new Rect(rect.x - 1.5f, rect.y - 1.5f, rect.width + 3f, rect.height + 3f), texture, 0, true);
			GUI.color = color;
			GUI.DrawTexture(rect, texture, 0, true);
			GUI.color = Color.white;
		}
	}

	private static Texture2D CircleTexture()
	{
		if (_circleTex != null)
		{
			return _circleTex;
		}
		try
		{
			int textureSize = 32;
			_circleTex = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false)
			{
				filterMode = FilterMode.Bilinear
			};
			var pixels = new Color[textureSize * textureSize];
			float center = textureSize * 0.5f - 0.5f;
			float radius = textureSize * 0.5f;
			for (int i = 0; i < textureSize; i++)
			{
				for (int j = 0; j < textureSize; j++)
				{
					float distance = Mathf.Sqrt((j - center) * (j - center) + (i - center) * (i - center));
					float alpha = Mathf.Clamp01(radius - distance);
					pixels[i * textureSize + j] = new Color(1f, 1f, 1f, alpha);
				}
			}
			_circleTex.SetPixels(pixels);
			_circleTex.Apply(false, false);
			return _circleTex;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("RemoteCursorOverlay.CircleTexture", swallowed);
			return null;
		}
	}

	private static void DrawFallbackArrow(float x, float y, float px)
	{
		var mask = ArrowMask();
		float padding = 1.2f;
		GUI.color = new Color(0f, 0f, 0f, 0.7f);
		GUI.DrawTexture(new Rect(x - padding, y - padding, px + padding * 2f, px + padding * 2f), mask, 0, true);
		GUI.color = Color.white;
		GUI.DrawTexture(new Rect(x, y, px, px), mask, 0, true);
		GUI.color = Color.white;
	}

	private static Texture2D ArrowMask()
	{
		if (_arrowMask != null)
		{
			return _arrowMask;
		}
		int textureSize = 64;
		int sampleCount = 4;
		float[][] poly = FlipVertical(new float[7][]
		{
			new float[] { 0.02f, 0f },
			new float[] { 0.02f, 0.78f },
			new float[] { 0.22f, 0.6f },
			new float[] { 0.34f, 0.88f },
			new float[] { 0.46f, 0.82f },
			new float[] { 0.34f, 0.55f },
			new float[] { 0.56f, 0.55f }
		});
		_arrowMask = new Texture2D(textureSize, textureSize, TextureFormat.RGBA32, false)
		{
			filterMode = FilterMode.Bilinear
		};
		var pixels = new Color[textureSize * textureSize];
		for (int i = 0; i < textureSize; i++)
		{
			for (int j = 0; j < textureSize; j++)
			{
				float coverage = 0f;
				for (int k = 0; k < sampleCount; k++)
				{
					for (int l = 0; l < sampleCount; l++)
					{
						float x = (j + (l + 0.5f) / sampleCount) / textureSize;
						float y = (i + (k + 0.5f) / sampleCount) / textureSize;
						if (PointInPoly(x, y, poly))
						{
							coverage += 1f / (sampleCount * sampleCount);
						}
					}
				}
				pixels[i * textureSize + j] = new Color(1f, 1f, 1f, coverage);
			}
		}
		_arrowMask.SetPixels(pixels);
		_arrowMask.Apply(false, false);
		return _arrowMask;
	}

	private static bool PointInPoly(float x, float y, float[][] poly)
	{
		bool isInside = false;
		int previousIndex = poly.Length - 1;
		for (int i = 0; i < poly.Length; i++)
		{
			float currentX = poly[i][0];
			float currentY = poly[i][1];
			float previousX = poly[previousIndex][0];
			float previousY = poly[previousIndex][1];
			if (currentY > y != previousY > y && x < (previousX - currentX) * (y - currentY) / (previousY - currentY) + currentX)
			{
				isInside = !isInside;
			}
			previousIndex = i;
		}
		return isInside;
	}

	private static float[][] FlipVertical(float[][] poly)
	{
		float[][] flipped = new float[poly.Length][];
		for (int i = 0; i < poly.Length; i++)
		{
			flipped[i] = new float[]
			{
				poly[i][0],
				1f - poly[i][1]
			};
		}
		return flipped;
	}

	private static void EnsureAssets()
	{
		if (_nameStyle == null)
		{
			_nameStyle = new GUIStyle(GUI.skin.label)
			{
				fontSize = 12,
				alignment = TextAnchor.MiddleCenter,
				fontStyle = FontStyle.Bold
			};
			_nameStyle.normal.textColor = new Color32(0x27, 0x2F, 0x2A, 0xFF);
		}
	}
	/// <summary>снос СОБСТВЕННЫХ растровых текстур (круг/стрелка/фолбэк
	/// курсора) при выходе из сессии — раньше утекали на каждый вход.
	/// Текстура игры R.Textures.Cursor не трогается.</summary>
	public static void ReleaseTextures()
	{
		try
		{
			if (_circleTex != null)
			{
				Destroy(_circleTex);
				_circleTex = null;
			}
			if (_arrowMask != null)
			{
				Destroy(_arrowMask);
				_arrowMask = null;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"RemoteCursorOverlay.ReleaseTextures: {ex.Message}");
		}
	}
}
