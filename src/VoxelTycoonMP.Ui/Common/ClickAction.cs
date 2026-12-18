using System;
using VoxelTycoon.Game.UI.ModernUI;

namespace VoxelTycoonMP.Ui;

// Кнопка на панели инструментов игры, которая просто вызывает заданное действие.
public class ClickAction : ToolbarAction
{
	private readonly Action _onClick;

	public override bool IsActive => false;

	public ClickAction(Action onClick)
	{
		_onClick = onClick;
	}

	public override void Toggle()
	{
		_onClick?.Invoke();
	}
}
