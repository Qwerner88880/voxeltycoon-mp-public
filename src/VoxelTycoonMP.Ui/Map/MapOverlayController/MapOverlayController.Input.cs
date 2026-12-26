using System;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Ввод: захват/возврат скоупа ввода игры. Жесты viewport'а полной карты (драг,
// скролл, двойной клик) удалены вместе с приёмником MapFullViewportInput —
// полная карта выключена (FullMapEnabled=false, Session.cs).
internal static partial class MapOverlayController
{
	private static MapInputInterceptor _interceptor;

	private static bool _inputScopeHeld;

	private static bool _restoreAllowInput;

	/// <summary>Захват ввода на время полной карты (§7): помним ЧУЖОЕ состояние AllowInput
	/// и не поднимаем его при выходе, если его опустила игра. Различим только сейв
	/// (SaveInProgress): у текущей версии игры нет триггера, опускающего AllowInput
	/// от модалок, а гадание по открытым окнам рискует не поднять ввод вовсе — §7.4.</summary>
	private static void AcquireInput()
	{
		var cameraView = GameCameraView.Current;
		_restoreAllowInput = cameraView != null && cameraView.AllowInput;
		if (cameraView != null && cameraView.AllowInput)
		{
			cameraView.AllowInput = false;
		}
		_interceptor = new MapInputInterceptor();
		LazyManager<InputManager>.Current.Router.Register(InputLayer.ModeExit, _interceptor, KeyCode.Escape);
		_inputScopeHeld = true;
	}

	/// <summary>Освобождение ввода: идемпотентно. Router не имеет порядка поверх нашего
	/// перехватчика (он blocks-input, пока карта открыта), поэтому снимаем себя только
	/// если действительно зарегистрированы.</summary>
	private static void ReleaseInput()
	{
		if (!_inputScopeHeld)
		{
			return;
		}
		try
		{
			if (!LazyManager<InputManager>.Current.Router.TryUnregister(InputLayer.ModeExit, _interceptor))
			{
				MpLog.Error("MAP: перехватчик ввода не найден в InputRouter");
			}
			if (_restoreAllowInput)
			{
				var cameraView = GameCameraView.Current;
				if (cameraView != null && !cameraView.AllowInput && !SaveInProgress())
				{
					cameraView.AllowInput = true;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"MAP ReleaseInput: {ex.Message}");
		}
		finally
		{
			_restoreAllowInput = false;
			_interceptor = null;
			_inputScopeHeld = false;
		}
	}
}
