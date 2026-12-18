using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Deposits;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Бейджи месторождений на полной карте: ресурс и остаток — теми же бейджами, что у
// городов, и по той же разметке, что у штатного DepositIndicator игры (иконка+имя,
// затем I.Cargo с количеством; фон DepositColor/LockedColor и глиф зависят от
// блокировки региона).
//
// Данные локальные, протокол не трогаем: Deposit живёт в обоих мирах (создаётся при
// генерации), а остаток уже приезжает в WorldStateSync.Deposits и ставится в
// клиентский DepositManager.Count через ApplyDeposits.
internal static partial class MapOverlayController
{
	private static readonly List<GameObject> _depositBadgeGo = new();

	private static readonly List<Vector2> _depositBadgeAnchor = new();

	private static readonly List<Deposit> _depositBadgeDeposit = new();

	private static readonly List<Text> _depositBadgeIcon = new();

	private static readonly List<Text> _depositBadgeCount = new();

	private static readonly List<BadgeLabel> _depositBadgeLabel = new();

	private static float _nextDepositSetCheckAt;

	private static float _nextDepositTextRefreshAt;

	private static void BuildDepositLabels()
	{
		try
		{
			var depositManager = Manager<DepositManager>.Current;
			if (depositManager == null || _badgeLayer == null)
			{
				return;
			}
			var deposits = depositManager.GetAll();
			if (deposits == null || deposits.Count == 0)
			{
				return;
			}
			for (int i = 0; i < deposits.Count; i++)
			{
				if (deposits[i] != null)
				{
					AppendDepositBadge(deposits[i]);
				}
			}
			MpLog.Info($"MAP: бейджи месторождений на карте — {_depositBadgeGo.Count} шт.");
		}
		catch (Exception ex)
		{
			// бейджи — косметика: сбой (например, изменившийся префаб BadgeLabel) не
			// должен ронять контроллер карты целиком; недостающие бейджи доберёт
			// ближайший RebuildDepositBadgesIfChanged. Как у городов (BuildCityLabels)
			MpLog.Swallowed("MapOverlayController.BuildDepositLabels", ex);
		}
	}

	private static void AppendDepositBadge(Deposit deposit)
	{
		var label = UnityEngine.Object.Instantiate(R.Game.UI.BadgeLabel, _badgeLayer, false);
		label.name = $"MapDepositBadge_{deposit.Id}";
		// иконка+имя ресурса и остаток — ровно как в DepositIndicator.Initialize
		var nameBadge = label.AddBadge(I.TriangleUp, deposit.DisplayName.ToString());
		var countBadge = label.AddBadge(I.Cargo, deposit.Count.ToString());
		var badgeObject = label.gameObject;
		// фон по блокировке региона ставится сразу — как Initialize эталона зовёт
		// InvalidateContent(force:true); дальше его поддерживает RefreshDepositBadgeContent
		bool locked = deposit.Region != null && deposit.Region.State != RegionState.Unlocked;
		label.BackgroundColor = locked ? GameColors.LockedColor : GameColors.DepositColor;
		StripGameTooltipComponents(badgeObject);
		var graphics = badgeObject.GetComponentsInChildren<Graphic>(includeInactive: true);
		foreach (var graphic in graphics)
		{
			// ховер по клону поднимал ИГРОВОЙ тултип поверх карты, и он залипал
			graphic.raycastTarget = false;
		}
		var badgeRect = badgeObject.GetComponent<RectTransform>();
		badgeRect.anchorMin = new Vector2(0f, 0f);
		badgeRect.anchorMax = new Vector2(0f, 0f);
		badgeRect.pivot = new Vector2(0.5f, 0.5f);
		badgeRect.anchoredPosition = Vector2.zero;
		_depositBadgeGo.Add(badgeObject);
		_depositBadgeAnchor.Add(new Vector2(deposit.Position.X, deposit.Position.Z));
		_depositBadgeDeposit.Add(deposit);
		_depositBadgeIcon.Add(nameBadge.Icon);
		_depositBadgeCount.Add(countBadge.Text);
		_depositBadgeLabel.Add(label);
	}

	/// <summary>Снос игровых компонентов подсказок с клона бейджа — тот же приём, что
	/// у городов: префаб BadgeLabel несёт TooltipTarget, и его ховер запускал
	/// игровую подсказку поверх карты.</summary>
	private static void StripGameTooltipComponents(GameObject badgeObject)
	{
		var button = badgeObject.GetComponent<Button>();
		if (button != null)
		{
			UnityEngine.Object.Destroy(button);
		}
		var components = badgeObject.GetComponentsInChildren<Component>(includeInactive: true);
		for (int i = 0; i < components.Length; i++)
		{
			var candidate = components[i];
			if (candidate == null)
			{
				continue;
			}
			string typeName = candidate.GetType().Name;
			if (typeName.Contains("Tooltip") || typeName.Contains("Popup"))
			{
				UnityEngine.Object.Destroy(candidate);
			}
		}
	}

	/// <summary>Пересборка при изменении набора месторождений. Месторождения исчезают
	/// при исчерпании (Deposit.InvalidateRichness -> Remove), и без сверки по id
	/// бейджи остались бы висеть над пустотой.</summary>
	private static void RebuildDepositBadgesIfChanged()
	{
		if (Time.unscaledTime < _nextDepositSetCheckAt)
		{
			return;
		}
		_nextDepositSetCheckAt = Time.unscaledTime + 1f;
		var depositManager = Manager<DepositManager>.Current;
		if (depositManager == null || _badgeLayer == null)
		{
			return;
		}
		var deposits = depositManager.GetAll();
		if (deposits == null)
		{
			return;
		}
		if (DepositSetChanged(deposits))
		{
			// косметический слой: исключение здесь не должно эскалировать в Fault
			// всего контроллера карты (городской аналог ловит локально — тут так же)
			try
			{
				DestroyDepositBadges();
				BuildDepositLabels();
			}
			catch (Exception exBadges)
			{
				MpLog.Dbg($"MapOverlay deposit badges rebuild failed: {exBadges.Message}");
			}
		}
	}

	/// <summary>Сверка по id в обе стороны: исчезновение+появление за одно окно дало бы
	/// тот же Count, и бейджи остались бы привязаны к прежним месторождениям.</summary>
	private static bool DepositSetChanged(ImmutableList<Deposit> deposits)
	{
		var currentIds = new HashSet<int>();
		for (int i = 0; i < deposits.Count; i++)
		{
			if (deposits[i] != null)
			{
				currentIds.Add(deposits[i].Id);
			}
		}
		for (int i = 0; i < _depositBadgeDeposit.Count; i++)
		{
			if (_depositBadgeDeposit[i] == null || !currentIds.Contains(_depositBadgeDeposit[i].Id))
			{
				return true;
			}
		}
		for (int i = 0; i < deposits.Count; i++)
		{
			var deposit = deposits[i];
			if (deposit != null && !_depositBadgeDeposit.Exists(d => d != null && d.Id == deposit.Id))
			{
				return true;
			}
		}
		return false;
	}

	private static void DestroyDepositBadges()
	{
		for (int i = 0; i < _depositBadgeGo.Count; i++)
		{
			if (_depositBadgeGo[i] != null)
			{
				UnityEngine.Object.Destroy(_depositBadgeGo[i]);
			}
		}
		_depositBadgeGo.Clear();
		_depositBadgeAnchor.Clear();
		_depositBadgeDeposit.Clear();
		_depositBadgeIcon.Clear();
		_depositBadgeCount.Clear();
		_depositBadgeLabel.Clear();
	}

	private static float _nextDepositDiagAt;

	/// <summary>Раз в секунду — факты по ПЕРВОМУ бейджу месторождения: куда он встал,
	/// видим ли и какого размера. Без этого «бейджи созданы, но не видно» и «бейджи
	/// не созданы» выглядят в логе одинаково — а причины разные.</summary>
	private static void LogDepositBadgeDiag(Rect rect, Vector2 anchor, Vector2 uv, int index)
	{
		if (Time.unscaledTime < _nextDepositDiagAt)
		{
			return;
		}
		_nextDepositDiagAt = Time.unscaledTime + 1f;
		var go = _depositBadgeGo[index];
		var deposit = _depositBadgeDeposit[index];
		string fact = "нет";
		if (go != null)
		{
			var goRect = go.GetComponent<RectTransform>();
			var iconText = _depositBadgeIcon[index];
			var countText = _depositBadgeCount[index];
			fact = $"localPos ({goRect.localPosition.x:0},{goRect.localPosition.y:0}) "
				+ $"active={go.activeInHierarchy} rect={goRect.rect.width:0}x{goRect.rect.height:0} "
				+ $"icon={(iconText != null ? iconText.text : "<null>")} "
				+ $"count={(countText != null ? countText.text : "<null>")} "
				+ $"депозит={(deposit != null ? deposit.DisplayName.ToString() : "<null>")}";
		}
		MpLog.Dbg(
			$"MAP deposit-diag: якорь ({anchor.x:0},{anchor.y:0}) → uv ({uv.x:0.###},{uv.y:0.###}) "
				+ $"px ({rect.xMin + uv.x * rect.width:0},{rect.yMin + uv.y * rect.height:0}); "
				+ $"слой {rect.width:0}x{rect.height:0}; в контейнере {_depositBadgeGo.Count}; {fact}");
	}

	/// <summary>Позиционирование — та же система координат, что у городов: uv от
	/// RENDERED-вида, localPosition вверх, отсечка по прямоугольнику слоя. Остаток
	/// и глиф обновляются раз в секунду: месторождение вырабатывается, и надпись
	/// должна идти за ним (как InvalidateContent у штатного индикатора).</summary>
	private static void UpdateDepositLabels()
	{
		if (!_rendered.Valid || _badgeLayer == null || _depositBadgeGo.Count == 0)
		{
			return;
		}
		if (!_showBuildings)
		{
			SetDepositBadgesActive(active: false);
			return;
		}
	var rect = _badgeLayer.rect;
		if (rect.width < 1f || rect.height < 1f)
		{
			return;
		}
		bool refreshText = Time.unscaledTime >= _nextDepositTextRefreshAt;
		if (refreshText)
		{
			_nextDepositTextRefreshAt = Time.unscaledTime + 1f;
		}
		var view = CurrentDisplayView();
		for (int i = 0; i < _depositBadgeGo.Count; i++)
		{
			var badgeObject = _depositBadgeGo[i];
			if (badgeObject == null)
			{
				continue;
			}
			var anchor = _depositBadgeAnchor[i];
			var uv = MapViewTransform.WorldToUv(in view, anchor.x, anchor.y);
			if (i == 0)
			{
				LogDepositBadgeDiag(rect, anchor, uv, i);
			}
			float lx = rect.xMin + uv.x * rect.width;
			float ly = rect.yMin + uv.y * rect.height;
			bool visible = lx >= rect.xMin - 120f && lx <= rect.xMax + 120f && ly >= rect.yMin - 40f && ly <= rect.yMax + 40f;
			badgeObject.SetActive(visible);
			if (!visible)
			{
				continue;
			}
			badgeObject.GetComponent<RectTransform>().localPosition = new Vector3(lx, ly, 0f);
			if (refreshText)
			{
				RefreshDepositBadgeContent(i);
			}
		}
	}

	/// <summary>Содержимое — повтор DepositIndicator.InvalidateContent: остаток
	/// сокращается тем же StringHelper.Simplify, глиф и фон (LockedColor/DepositColor)
	/// меняются на захваченном.
	/// Своего try здесь нет намеренно: вызывается изнутри защищённого блока
	/// UpdateDepositLabels, и второй перехват только глотал бы исключение
	/// раньше, чем его увидит внешний обработчик.</summary>
	private static void RefreshDepositBadgeContent(int index)
	{
		var deposit = _depositBadgeDeposit[index];
		if (deposit == null)
		{
			return;
		}
		bool locked = deposit.Region != null && deposit.Region.State != RegionState.Unlocked;
		var countText = _depositBadgeCount[index];
		if (countText != null)
		{
			countText.text = StringHelper.Simplify((int)deposit.Count);
		}
		var iconText = _depositBadgeIcon[index];
		if (iconText != null)
		{
			iconText.text = locked ? DepositLockedGlyph : DepositUnlockedGlyph;
		}
		var badgeLabel = _depositBadgeLabel[index];
		if (badgeLabel != null)
		{
			// как в эталоне: фон переключается вместе с глифом; сеттер сам ждёт смены
			// цвета и заодно красит текст контрастным передним планом
			badgeLabel.BackgroundColor = locked ? GameColors.LockedColor : GameColors.DepositColor;
		}
	}

	private static void SetDepositBadgesActive(bool active)
	{
		for (int i = 0; i < _depositBadgeGo.Count; i++)
		{
			if (_depositBadgeGo[i] != null)
			{
				_depositBadgeGo[i].SetActive(active);
			}
		}
	}

	/// <summary>Глифы из DepositIndicator.InvalidateContent: у захваченного
	/// месторождения свой символ, у свободного — обычный.</summary>
	private static readonly string DepositUnlockedGlyph = "";

	private static readonly string DepositLockedGlyph = "";
}