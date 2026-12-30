using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.MainMenu.UI;

namespace VoxelTycoonMP;

// Пункт главного меню в 0.89: своего MainMenuItem.Create нет, пункт создаёт приватный метод окна.
internal static class MainMenuItems089
{
	private static readonly MethodInfo AddMethod = AccessTools.Method(typeof(MainMenuFrame), "AddMenuItem",
		new[] { typeof(string), typeof(Action) });

	public static MainMenuItem Add(this MainMenuFrame frame, string text, Action action) =>
		AddMethod.Invoke(frame, new object[] { text, action }) as MainMenuItem;
}
