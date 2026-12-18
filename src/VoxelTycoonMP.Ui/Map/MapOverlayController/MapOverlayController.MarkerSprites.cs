using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Значки маркеров полной/мини карты: форма по типу объекта + тёмная обводка.
internal static partial class MapOverlayController
{
	/// <summary>Раньше все маркеры были одинаковыми плоскими кругами 256px без мип-мапов:
	/// при ужатии до 4-10px они рябили, без обводки терялись на светлой земле, а станцию
	/// от склада/производства отличал только оттенок. Теперь SDF-формы 64px с мипами:
	/// белая заливка (красится Image.color) + тёмный кант (цвет его не трогает — чёрный
	/// при умножении остаётся чёрным), у станции — глиф рельс.</summary>
	private enum MarkerShape
	{
		Dot,
		Station,
		Depot,
		Storage,
		Production
	}

	private const int MarkerTexSize = 64;

	private const float MarkerBorderPx = 7f;

	private static readonly Color MarkerOutline = new(0.08f, 0.09f, 0.11f, 1f);

	private static readonly Dictionary<MarkerShape, Sprite> _markerSprites = new();

	private static Sprite GetMarkerSprite(MarkerShape shape)
	{
		if (_markerSprites.TryGetValue(shape, out var sprite) && sprite != null)
		{
			return sprite;
		}
		int s = MarkerTexSize;
		var tex = new Texture2D(s, s, TextureFormat.RGBA32, mipChain: true)
		{
			wrapMode = TextureWrapMode.Clamp,
			filterMode = FilterMode.Trilinear
		};
		var px = new Color[s * s];
		float half = (s - 1) * 0.5f;
		for (int y = 0; y < s; y++)
		{
			for (int x = 0; x < s; x++)
			{
				var p = new Vector2(x - half, y - half);
				float d = ShapeDistance(shape, p, s);
				float alpha = Mathf.Clamp01(0.5f - d);
				if (alpha <= 0f)
				{
					px[y * s + x] = new Color(1f, 1f, 1f, 0f);
					continue;
				}
				// 1 = заливка, 0 = кант; гладкий переход в 1px
				float fill = Mathf.Clamp01(0.5f - (d + MarkerBorderPx));
				if (fill > 0f && shape == MarkerShape.Station && IsStationGlyph(p, s))
				{
					fill = 0f;
				}
				var c = Color.Lerp(MarkerOutline, Color.white, fill);
				c.a = alpha;
				px[y * s + x] = c;
			}
		}
		tex.SetPixels(px);
		tex.Apply(updateMipmaps: true, makeNoLongerReadable: false);
		sprite = Sprite.Create(tex, new Rect(0f, 0f, s, s), new Vector2(0.5f, 0.5f), s);
		sprite.name = $"VTMP_Marker_{shape}";
		_markerSprites[shape] = sprite;
		return sprite;
	}

	/// <summary>Знаковое расстояние до контура (px, минус — внутри).</summary>
	private static float ShapeDistance(MarkerShape shape, Vector2 p, int s)
	{
		float r = s * 0.5f - 1.5f;
		switch (shape)
		{
			case MarkerShape.Station:
				return RoundedBox(p, new Vector2(r, r), s * 0.16f);
			case MarkerShape.Depot:
				{
					// ромб = квадрат, повёрнутый на 45°
					var q = new Vector2((p.x + p.y) * 0.70710677f, (p.y - p.x) * 0.70710677f);
					float b = r * 0.70710677f;
					return RoundedBox(q, new Vector2(b, b), s * 0.06f);
				}
			case MarkerShape.Storage:
				return RoundedBox(p, new Vector2(r * 0.86f, r * 0.86f), s * 0.05f);
			case MarkerShape.Production:
				return Triangle(new Vector2(p.x, p.y + r * 0.18f), r * 1.02f);
			default:
				return p.magnitude - r;
		}
	}

	private static float RoundedBox(Vector2 p, Vector2 b, float rr)
	{
		var q = new Vector2(Mathf.Abs(p.x) - b.x + rr, Mathf.Abs(p.y) - b.y + rr);
		return new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f)).magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - rr;
	}

	/// <summary>Равносторонний треугольник вершиной вверх (iq sdEquilateralTriangle).</summary>
	private static float Triangle(Vector2 p, float r)
	{
		const float k = 1.7320508f;
		p.x = Mathf.Abs(p.x) - r;
		p.y += r / k;
		if (p.x + k * p.y > 0f)
		{
			p = new Vector2(p.x - k * p.y, -k * p.x - p.y) * 0.5f;
		}
		p.x -= Mathf.Clamp(p.x, -2f * r, 0f);
		return -p.magnitude * Mathf.Sign(p.y);
	}

	/// <summary>Две вертикальные рельсы со шпалой — читается и на 14px.</summary>
	private static bool IsStationGlyph(Vector2 p, int s)
	{
		float ax = Mathf.Abs(p.x);
		float ay = Mathf.Abs(p.y);
		bool rails = ax >= s * 0.13f && ax <= s * 0.22f && ay <= s * 0.25f;
		bool tie = ay <= s * 0.045f && ax <= s * 0.22f;
		return rails || tie;
	}

	/// <summary>Тёмный кант подписей: светлый текст без него пропадал на снегу/песке.</summary>
	private static void AddLabelOutline(UnityEngine.UI.Text label)
	{
		var outline = label.gameObject.AddComponent<UnityEngine.UI.Outline>();
		outline.effectColor = new Color(0f, 0f, 0f, 0.75f);
		outline.effectDistance = new Vector2(1f, -1f);
	}

	private static void ReleaseMarkerSprites()
	{
		foreach (var sprite in _markerSprites.Values)
		{
			if (sprite == null)
			{
				continue;
			}
			try
			{
				UnityEngine.Object.Destroy(sprite.texture);
				UnityEngine.Object.Destroy(sprite);
			}
			catch (Exception ex)
			{
				MpLog.Dbg($"MAP.ReleaseMarkerSprites: {ex.Message}");
			}
		}
		_markerSprites.Clear();
	}
}
