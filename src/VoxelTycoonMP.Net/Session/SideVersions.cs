using System;
using System.Collections.Generic;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP.Net;

/// <summary>Версии игры и мода одной стороны. Входу мешает любое отличие, поэтому обе стороны
/// видят обе пары версий, а не номер протокола.</summary>
internal readonly struct SideVersions
{
	/// <summary>Версия игры; пусто — неизвестна: старый мод её не сообщает.</summary>
	internal readonly string Game;

	/// <summary>Сборка мода: версия, плюс и отпечаток файла.</summary>
	internal readonly string Build;

	internal SideVersions(string game, string build)
	{
		Game = game ?? "";
		Build = build ?? "";
	}

	internal static SideVersions Own => new(ModCompatibility.GameVersion(), MpLog.BuildId);

	internal static SideVersions Of(NetMessage message)
	{
		return new SideVersions(message?.GameVersion, message?.BuildId);
	}

	internal bool Known => Build.Length > 0;

	internal string Mod
	{
		get
		{
			int plus = Build.IndexOf('+');
			return plus > 0 ? Build.Substring(0, plus) : Build;
		}
	}

	internal bool GameDiffers(SideVersions other)
	{
		return Game.Length > 0 && other.Game.Length > 0 && Game != other.Game;
	}

	internal bool Matches(SideVersions other)
	{
		return Build == other.Build && !GameDiffers(other);
	}

	internal bool OlderThan(SideVersions other)
	{
		return GameDiffers(other) && CompareNumbers(Game, other.Game) < 0 || CompareNumbers(Mod, other.Mod) < 0;
	}

	/// <summary>Что делать, чтобы версии совпали (ключ строки).</summary>
	internal string AdviceKey(SideVersions other)
	{
		bool mod = Mod != other.Mod;
		if (GameDiffers(other))
		{
			return mod ? "mp_versions_fix_both" : "mp_versions_fix_game";
		}
		return mod ? "mp_versions_fix_mod" : "mp_versions_fix_build";
	}

	/// <summary>Игра и мод одной строкой; номер сборки — только когда без него пары неотличимы.</summary>
	internal string Text(SideVersions other)
	{
		string unknown = MpStrings.Get("mp_versions_unknown");
		string text = MpStrings.Get("mp_versions_side", Game.Length > 0 ? Game : unknown, Known ? Mod : unknown);
		return Mod == other.Mod && Build != other.Build ? $"{text} ({Build.Substring(Mod.Length).TrimStart('+')})" : text;
	}

	/// <summary>Строка гостю: хост не пустил из-за версий.</summary>
	internal static string RefusalText(SideVersions own, SideVersions host)
	{
		return MpStrings.Get("mp_version_mismatch_details", host.Text(own), own.Text(host), MpStrings.Get(own.AdviceKey(host)));
	}

	/// <summary>Сравниваются числа по порядку, а не буквы: девятая сборка старше десятой.</summary>
	internal static int CompareNumbers(string left, string right)
	{
		var a = Numbers(left);
		var b = Numbers(right);
		for (int i = 0; i < Math.Max(a.Count, b.Count); i++)
		{
			int difference = (i < a.Count ? a[i] : 0).CompareTo(i < b.Count ? b[i] : 0);
			if (difference != 0)
			{
				return difference;
			}
		}
		return 0;
	}

	private static List<int> Numbers(string text)
	{
		var numbers = new List<int>();
		int value = -1;
		foreach (char c in text ?? "")
		{
			if (c is >= '0' and <= '9')
			{
				value = Math.Max(value, 0) % 100000000 * 10 + (c - '0');
			}
			else if (value >= 0)
			{
				numbers.Add(value);
				value = -1;
			}
		}
		if (value >= 0)
		{
			numbers.Add(value);
		}
		return numbers;
	}
}
