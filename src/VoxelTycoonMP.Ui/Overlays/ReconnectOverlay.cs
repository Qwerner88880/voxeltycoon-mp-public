using System;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Controls;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Окно поверх игры при потере связи: обратный отсчёт, «повторить сейчас», выход в меню.
public class ReconnectOverlay : RichWindow
{
	private Text _countText;

	private Text _phaseText;

	private int _lastSecond = -1;

	private string _lastPhase;

	private static readonly WorldData<State> World = new();

	// Unity-«мёртвый» объект (уничтожен сменой сцены без Closed) != null для C#:
	// ReconnectOverlay.Current?.SetProgress(...) звал метод у уничтоженного окна
	public static ReconnectOverlay Current
	{
		get => World.Current.Overlay != null ? World.Current.Overlay : null;
		private set
		{
			World.Current.Overlay = value;
		}
	}

	public static void Open()
	{
		// Оверлей открывает только мировая копия (драйвер переподключения), и её окно движок
		// создаёт напрямую. Через маршрут окно попадало в первую копию сборки, где нет ни
		// драйвера, ни экземпляра ModEntry: статус и отсчёт не показывались, кнопки ничего
		// не делали, окно не закрывалось при возвращении хоста
		OpenCore();
	}

	internal static void OpenCore()
	{
		if (Current != null)
		{
			Current.Show();
			return;
		}
		ReconnectOverlay overlay = null;
		try
		{
			overlay = UIManager.Current.CreateFrame<ReconnectOverlay>(0);
			overlay.Initialize();
			overlay.Show();
		}
		catch (Exception ex)
		{
			MpLog.Error($"ReconnectOverlay failed: {ex.Message}");
			// фрейм мог быть создан до сбоя: без Show он не доходит до UIManager.Attach
			// (Attach зовётся только из Frame.Show) и остаётся GameObject-сиротой вне
			// UIManager, а повторный Open создаст новый — копились бы. Close() сносит его
			// игровым путём (Detach + DestroyGameObject), заодно сбрасывая Current через
			// Closed, если сбой случился уже в Show; свой catch — как в SessionHud.Remove
			if (overlay != null)
			{
				try
				{
					overlay.Close();
				}
				catch (Exception closeEx)
				{
					MpLog.Swallowed("ReconnectOverlay.OpenCore cleanup", closeEx);
				}
			}
		}
	}

	public static void CloseOverlay()
	{
		try
		{
			if (Current != null)
			{
				Current.CloseSelf();
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ReconnectOverlay.CloseOverlay failed: {ex.Message}");
		}
	}

	private void CloseSelf()
	{
		Close();
	}

	private void Initialize()
	{
		Title = MpStrings.Get("mp_reconnect_title");
		Draggable = false;
		Width = Constraint.Fixed(MpUi.Scaled(460f));
		Height = Constraint.FitContent(null);
		var body = MpUi.MakePanelBody(ContentContainer.transform, "Reconnect");
		var bodyPanel = body.parent.GetComponent<Panel>();
		if (bodyPanel != null)
		{
			bodyPanel.color = PlayersWindow.PartyBackground;
		}
		LayoutHelper.MakeLayoutGroup(body, LayoutHelper.Orientation.Vertical,
			new RectOffset(0, 0, (int)RefPx(12f), (int)RefPx(12f)), RefPx(4f), TextAnchor.UpperCenter,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		var hint = RefText(body, MpStrings.Get("mp_reconnect_countdown_label"), 13f, new Color32(0x55, 0x55, 0x55, 0xff));
		hint.alignment = TextAnchor.MiddleCenter;
		hint.horizontalOverflow = HorizontalWrapMode.Overflow;
		_countText = RefText(body, "5", 44f, new Color32(0xc3, 0x5a, 0x00, 0xff), bold: true);
		_countText.alignment = TextAnchor.MiddleCenter;
		_countText.horizontalOverflow = HorizontalWrapMode.Overflow;
		_phaseText = RefText(body, "", 12f, new Color32(0x88, 0x88, 0x88, 0xff));
		_phaseText.alignment = TextAnchor.MiddleCenter;
		_phaseText.horizontalOverflow = HorizontalWrapMode.Wrap;
		_phaseText.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
		var buttons = LayoutHelper.AddUIChild(body, "ReconnectButtons");
		LayoutHelper.MakeLayoutGroup(buttons.transform, LayoutHelper.Orientation.Horizontal,
			new RectOffset(0, 0, (int)RefPx(10f), 0), RefPx(2f), TextAnchor.MiddleLeft,
			LayoutHelper.ChildSizing.ChildControlsSize | LayoutHelper.ChildSizing.ChildForceWidthExpand);
		AddButton(buttons.transform, MpStrings.Get("mp_exit_to_menu"), false, OnExit);
		AddButton(buttons.transform, MpStrings.Get("mp_reconnect_now"), true, OnRetryNow);
		Closed += () =>
		{
			if (Current == this)
			{
				Current = null;
			}
		};
		// Current — строго ПОСЛЕ полной инициализации: OpenCore глотает исключение из
		// Initialize, а полуинициализированный Current заставлял SetProgress падать NRE
		// на null _statusText (и не отписывался Closed — Current вис вечно)
		Current = this;
	}

	protected override void Prepare()
	{
		base.Prepare();
		MpUi.DimBackground(this, closeOnClick: false);
	}

	public void SetProgress(int secondsElapsed, string phase)
	{
		int seconds = Math.Max(0, secondsElapsed);
		// перерисовка троттлится 1 Гц по секунде, но смена фазы внутри той же секунды
		// (trying→rejoining→next_in) должна показываться сразу — статус не должен врать
		if (seconds != _lastSecond || phase != _lastPhase || string.IsNullOrEmpty(_phaseText.text))
		{
			_lastSecond = seconds;
			_lastPhase = phase;
			_countText.text = Math.Max(0, 120 - seconds).ToString();
			_phaseText.text = phase ?? "";
		}
	}

	private void OnRetryNow()
	{
		ModEntry.RequestImmediateReconnect();
	}

	private void OnExit()
	{
		ModEntry.AbortReconnectToMenu();
	}

	private static float RefPx(float css)
	{
		return css * (MpUi.Scale / 1.3f);
	}

	private static Text RefText(Transform parent, string text, float cssSize, Color color, bool bold = false)
	{
		return MpUi.MakeText(parent, text, Mathf.RoundToInt(cssSize / 1.3f), color, bold);
	}

	private static void AddButton(Transform parent, string label, bool green, Action onClick)
	{
		MpButtonFactory.AddWide(parent, label,
			green ? new Color32(0x7c, 0xc5, 0x1f, 0xff) : new Color32(0x6b, 0x6b, 0x6b, 0xff), onClick);
	}

	// закрытое со сменой мира окно держало в памяти весь прежний мир
	private sealed class State
	{
		internal ReconnectOverlay Overlay;
	}
}
