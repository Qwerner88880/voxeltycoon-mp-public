using System;
using System.Collections.Generic;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Менеджер подтверждения сноса: держит одно окно и очередь отчётов, как раньше IMGUI-версия.
internal static class RemovalConfirmDialog
{
	private const string WindowKey = "VTMP.RemovalDialog.Window";

	private static readonly Queue<object[]> _queue = new();

	private const string ResettingKey = "VTMP.RemovalDialog.Resetting";

	private static MpRemovalConfirmWindow Window
	{
		get => SharedState.Get<MpRemovalConfirmWindow>(WindowKey);
		set => SharedState.Set(WindowKey, value);
	}

	private static bool Resetting
	{
		get => SharedState.Get<bool>(ResettingKey);
		set => SharedState.Set(ResettingKey, value);
	}

	public static void Show(RemovalFlow.ReportView view, int planId, int requestId, byte kind,
		(int Count, List<string> Names) targetSummary)
	{
		if (Window != null)
		{
			_queue.Enqueue(new object[] { view, planId, requestId, kind, targetSummary });
			return;
		}
		Open(view, planId, requestId, kind, targetSummary);
	}

	private static void Open(RemovalFlow.ReportView view, int planId, int requestId, byte kind,
		(int Count, List<string> Names) targetSummary)
	{
		try
		{
			var window = UIManager.Current.CreateFrame<MpRemovalConfirmWindow>(0);
			Window = window;
			window.Closed += OnClosed;
			window.Apply(view, planId, requestId, kind, targetSummary);
			window.Show();
		}
		catch (Exception ex)
		{
			Window = null;
			MpLog.Error($"RemovalConfirmDialog.Open failed: {ex.Message}");
		}
	}

	private static void OnClosed()
	{
		Window = null;
		if (Resetting)
		{
			return;
		}
		if (_queue.Count > 0)
		{
			object[] next = _queue.Dequeue();
			Open((RemovalFlow.ReportView)next[0], (int)next[1], (int)next[2], (byte)next[3],
				((int Count, List<string> Names))next[4]);
			return;
		}
		RemovalFlow.DialogClosed();
	}

	public static void Hide()
	{
		if (Window != null)
		{
			Window.Close();
			return;
		}
		if (!Resetting)
		{
			RemovalFlow.DialogClosed();
		}
	}

	public static void Reset()
	{
		_queue.Clear();
		if (Window == null)
		{
			return;
		}
		Resetting = true;
		try
		{
			Window.Close();
		}
		finally
		{
			Resetting = false;
		}
		Window = null;
	}
}
