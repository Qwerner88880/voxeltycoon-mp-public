using UnityEngine;
using VoxelTycoon;

namespace VoxelTycoonMP.Ui;

// Палитра цветов игроков и подбор свободного цвета.
public static class MpPalette
{
	private static readonly Color[] _players;

	public static int Count => _players.Length;

	public static Color At(int index)
	{
		// через long: Mathf.Abs(int.MinValue) остаётся отрицательным -> падение индекса
		long absIndex = index;
		if (absIndex < 0)
		{
			absIndex = -absIndex;
		}
		return _players[(int)(absIndex % _players.Length)];
	}

	public static Color ForName(string name)
	{
		int hash = 0;
		if (!string.IsNullOrEmpty(name))
		{
			for (int i = 0; i < name.Length; i++)
			{
				hash = hash * 31 + name[i];
			}
		}
		return At(hash);
	}

	public static Color Next(Color current)
	{
		for (int i = 0; i < _players.Length; i++)
		{
			if (Approximately(_players[i], current))
			{
				return _players[(i + 1) % _players.Length];
			}
		}
		return _players[0];
	}

	public static Color ReadableOnLight(Color color)
	{
		float luma = 0.299f * color.r + 0.587f * color.g + 0.114f * color.b;
		if (luma <= 0.62f)
		{
			return color;
		}
		float scale = 0.62f / Mathf.Max(0.001f, luma);
		return new Color(color.r * scale, color.g * scale, color.b * scale, color.a);
	}

	private static bool Approximately(Color a, Color b)
	{
		if (Mathf.Abs(a.r - b.r) < 0.02f && Mathf.Abs(a.g - b.g) < 0.02f)
		{
			return Mathf.Abs(a.b - b.b) < 0.02f;
		}
		return false;
	}

	private static Color Hex(string hex)
	{
		return ColorHelper.FromHexString(hex);
	}

	static MpPalette()
	{
		_players = new Color[]
		{
			Hex("e8453c"),
			Hex("f5821f"),
			Hex("ffb300"),
			Hex("88bd0d"),
			Hex("2ea36b"),
			Hex("26a69a"),
			Hex("2f9fd8"),
			Hex("4664d8"),
			Hex("8e63cf"),
			Hex("d6478f"),
			Hex("9c6b4f"),
			Hex("5f7180")
		};
	}
}
