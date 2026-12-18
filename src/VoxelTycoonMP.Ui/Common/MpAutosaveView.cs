using UnityEngine;
using UnityEngine.UI;

namespace VoxelTycoonMP.Ui;

// Плавно двигает полосу и обновляет обратный отсчёт, не пересобирая вкладку.
internal sealed class MpAutosaveView : MonoBehaviour
{
	private RectTransform _fill;

	private Text _leftLabel;

	private int _interval;

	private string _lastText = "";

	internal void Bind(RectTransform fill, Text leftLabel, int interval)
	{
		_fill = fill;
		_leftLabel = leftLabel;
		_interval = interval;
		Tick();
	}

	private void Update()
	{
		Tick();
	}

	private void Tick()
	{
		if (_fill == null || _interval <= 0)
		{
			return;
		}
		float total = _interval * 60f;
		float elapsed = ModEntry.AutosaveCycleElapsedSeconds;
		_fill.anchorMax = new Vector2(Mathf.Clamp01(elapsed / total), 1f);
		if (_leftLabel == null)
		{
			return;
		}
		int remaining = Mathf.Max(0, Mathf.CeilToInt(total - elapsed));
		string text = MpStrings.Get("mp_ui_next_autosave_clock",
			$"{remaining / 60:00}:{remaining % 60:00}");
		if (text != _lastText)
		{
			_lastText = text;
			_leftLabel.text = text;
		}
	}
}
