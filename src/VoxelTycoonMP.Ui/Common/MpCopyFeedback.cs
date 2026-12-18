using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI.Controls;

namespace VoxelTycoonMP.Ui;

// Кратко меняет подпись кнопки на «Скопировано», чтобы подтверждение было на самой кнопке.
internal sealed class MpCopyFeedback : MonoBehaviour
{
	private Text _label;

	private string _originalText;

	private Color _originalColor;

	private float _until;

	internal static void MarkCopied(ButtonEx button)
	{
		if (button == null)
		{
			return;
		}
		var feedback = button.gameObject.GetComponent<MpCopyFeedback>();
		if (feedback == null)
		{
			feedback = button.gameObject.AddComponent<MpCopyFeedback>();
		}
		feedback.ShowCopied(button);
	}

	private void ShowCopied(ButtonEx button)
	{
		if (_label == null)
		{
			_label = button.GetComponentInChildren<Text>(true);
			if (_label == null)
			{
				return;
			}
			_originalText = _label.text;
			_originalColor = _label.color;
		}
		else if (_until <= Time.unscaledTime)
		{
			_originalText = _label.text;
			_originalColor = _label.color;
		}
		_label.text = MpStrings.Get("mp_copied");
		_label.color = _originalColor.grayscale > 0.5f
			? new Color32(0xa9, 0xd6, 0x4f, 0xff)
			: new Color32(0x4f, 0x7f, 0x1a, 0xff);
		_until = Time.unscaledTime + 1.6f;
	}

	private void Update()
	{
		if (_until <= 0f || Time.unscaledTime < _until)
		{
			return;
		}
		if (_label != null)
		{
			_label.text = _originalText;
			_label.color = _originalColor;
		}
		_until = 0f;
	}
}
