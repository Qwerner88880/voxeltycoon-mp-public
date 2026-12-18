using System;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Бейдж «чья это компания» в шапке окна здания или транспорта.
public class OwnerBadgePresenter : MonoBehaviour
{
	private Text _text;

	private Image _dot;

	private Building _building;

	private TrackUnit _unit;

	private float _nextRefresh;

	private bool _disposed;

	private bool _light;

	private Component _window;

	/// <summary>Фабрика бейджа на окне: крепим к контейнеру шапки
	/// (BadgeCommon.ResolveHeaderContainer — там же история бага крепления
	/// к window.transform напрямую).</summary>
	public static OwnerBadgePresenter Attach(Component window)
	{
		try
		{
			var windowRoot = BadgeCommon.ResolveHeaderContainer(window, out _);
			if (windowRoot == null)
			{
				return null;
			}
			var badgeObject = new GameObject("VTMP_OwnerBadge");
			badgeObject.transform.SetParent(windowRoot, false);
			var badge = badgeObject.AddComponent<OwnerBadgePresenter>();
			badge._window = window;
			badge.Initialize();
			return badge;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OwnerBadge attach failed: {ex.Message}");
			return null;
		}
	}

	public void Bind(Building building)
	{
		_building = building;
		_unit = null;
		Refresh();
	}

	public void Bind(TrackUnit unit)
	{
		_unit = unit;
		_building = null;
		Refresh();
	}

	private void Initialize()
	{
		try
		{
			// чип компании: тёмная плашка, цветная точка компании и имя; живёт в общей строке
			// владения шапки (OwnershipRow), а не поверх заголовка
			var row = OwnershipRow.GetOrCreate(transform.parent, _window);
			_light = OwnershipRow.IsLight(row);
			gameObject.AddComponent<RectTransform>();
			transform.SetParent(row, false);
			transform.SetAsFirstSibling();
			var background = BadgeCommon.AddBackground(gameObject);
			var group = gameObject.AddComponent<HorizontalLayoutGroup>();
			group.padding = new RectOffset(0, 0, 0, 0);
			group.spacing = MpUi.Scaled(5f);
			group.childAlignment = TextAnchor.MiddleLeft;
			group.childControlWidth = true;
			group.childControlHeight = true;
			group.childForceExpandWidth = false;
			group.childForceExpandHeight = false;
			var dotObject = new GameObject("Dot", typeof(RectTransform));
			dotObject.transform.SetParent(transform, false);
			_dot = dotObject.AddComponent<Image>();
			_dot.raycastTarget = false;
			float dotSide = _light ? 13f : 12f;
			var dotSize = dotObject.AddComponent<LayoutElement>();
			dotSize.preferredWidth = MpUi.Scaled(dotSide);
			dotSize.preferredHeight = MpUi.Scaled(dotSide);
			dotSize.minWidth = MpUi.Scaled(dotSide);
			dotSize.minHeight = MpUi.Scaled(dotSide);
			dotSize.flexibleWidth = 0f;
			var labelObject = new GameObject("Label", typeof(RectTransform));
			labelObject.transform.SetParent(transform, false);
			_text = labelObject.AddComponent<Text>();
			_text.fontSize = (int)MpUi.Scaled(_light ? 12f : 13f);
			_text.alignment = TextAnchor.MiddleLeft;
			_text.horizontalOverflow = HorizontalWrapMode.Overflow;
			// по умолчанию Truncate: если строка выше своей рамки, текст не рисуется вовсе (так подпись «пропала»)
			_text.verticalOverflow = VerticalWrapMode.Overflow;
			// своих тегов этот бейдж не строит (цвет — через _text.color и точку Dot), а в текст
			// попадают имена компаний/поставщиков из сети (строятся из ников игроков) — богатый
			// текст выключаем, чтобы <color>/<size> в чужом нике не перекрашивал/не раздувал UI
			_text.supportRichText = false;
			_text.raycastTarget = false;
			var button = gameObject.AddComponent<Button>();
			button.targetGraphic = background;
			button.onClick.AddListener(new UnityAction(OnBadgeClicked));
			button.transition = Button.Transition.None;
			try
			{
				_text.font = R.Fonts.OpenSans.OpenSansSemiBold;
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("OwnerBadgePresenter.Initialize", swallowed);
				_text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OwnerBadge init failed: {ex.Message}");
		}
	}

	private void Update()
	{
		if (!_disposed && Time.unscaledTime >= _nextRefresh)
		{
			_nextRefresh = Time.unscaledTime + 1f;
			Refresh();
		}
	}

	// Видимость — общий приём CanvasGroup + LayoutElement.ignoreLayout, почему НЕ через
	// gameObject.SetActive и НЕ через голую alpha=0 — см. BadgeCommon.SetBadgeVisible
	private CanvasGroup _visibilityGroup;

	private LayoutElement _layoutElement;

	private void SetBadgeVisible(bool visible)
	{
		BadgeCommon.SetBadgeVisible(this, _text, ref _visibilityGroup, ref _layoutElement, visible);
	}

	private void OnBadgeClicked()
	{
		try
		{
			if (_building != null && _building.IsBuilt)
			{
				GameCameraViewHelper.TryGoTo(_building, 70f);
			}
			else if (_unit != null)
			{
				GameCameraViewHelper.TryGoTo(_unit.transform.position, 70f);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OwnerBadge click: {ex.Message}");
		}
	}

	private void Refresh()
	{
		if (_disposed || _text == null)
		{
			return;
		}
		try
		{
			// В coop у зданий общая компания, поэтому бейдж владельца скрыт: он дублировал бы
			// единственную компанию. У машины другого владельческого бейджа нет, и без него
			// окно остаётся без нижней строки — для транспорта показываем владельца и в coop.
			if (!CompanyRegistry.IsSeparate && _unit == null)
			{
				SetBadgeVisible(false);
				return;
			}
			SetBadgeVisible(true);
			OwnershipState ownership;
			CompanyRecord owner;
			if (_building != null)
			{
				ownership = OwnershipPolicy.Resolve(_building, out owner);
			}
			else
			{
				if (_unit == null)
				{
					SetBadgeVisible(false);
					return;
				}
				ownership = OwnershipPolicy.Resolve(_unit, out owner);
			}
			// точка осмысленна только при известном владельце: во всех прочих состояниях
			// гасим её, иначе рядом с «ОБЩЕСТВЕННОЕ»/«ВЛАДЕЛЕЦ УТОЧНЯЕТСЯ…» останется
			// цвет компании из прошлой итерации Refresh (владение меняется при открытом окне)
			SetDot(Color.clear);
			switch (ownership)
			{
				case OwnershipState.Owner:
					{
						// на хосте MyCompanyGuid не заполняется (assignment приходит только
						// клиентам) — фолбэк на guid своей компании, как в ContractSync/DepositWindow
						string myCompanyGuid = CompanyClient.MyCompanyGuid ?? CompanyRegistry.MainRecord?.Guid;
						bool isMine = owner != null && myCompanyGuid == owner.Guid;
						string shownName = BadgeCommon.TrimAutoPrefix(owner?.Name ?? "?");
						_text.text = shownName + (isMine ? $" · {MpStrings.Get("mp_owner_yours")}" : "") + ContractSuffix(owner);
						_text.color = _light
							? (isMine ? new Color(0.31f, 0.6f, 0f) : new Color(0.17f, 0.19f, 0.21f))
							: (isMine ? new Color(0.62f, 1f, 0.62f) : Color.white);
						SetDot(ParseColor(owner?.ColorHex, new Color(1f, 0.6f, 0.4f)));
						break;
					}
				case OwnershipState.Public:
					_text.text = MpStrings.Get("mp_owner_public");
					_text.color = new Color(0.7f, 0.7f, 0.7f);
					break;
				case OwnershipState.AwaitingData:
					_text.text = MpStrings.Get("mp_owner_awaiting");
					_text.color = new Color(1f, 1f, 0.5f);
					break;
				case OwnershipState.DataUnavailable:
					_text.text = MpStrings.Get("mp_owner_unavailable");
					_text.color = new Color(1f, 0.5f, 0.3f);
					break;
				case OwnershipState.Damaged:
					_text.text = MpStrings.Get("mp_owner_damaged");
					_text.color = new Color(1f, 0.3f, 0.3f);
					break;
				default:
					_text.text = "?";
					break;
			}
			// регистр не меняем: названия компаний и суффикс «Yours» — часть данных,
			// а не заголовок секции
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"OwnerBadgePresenter.Refresh failed: {ex.Message}");
		}
	}

	/// <summary>«· Контракт: ресурс ← Поставщик» для здания Заказчика: сразу видно, что на
	/// этом предприятии действует эксклюзив (подробности — во вкладке «Контракты»).</summary>
	private static string ContractSuffix(CompanyRecord owner)
	{
		try
		{
			if (owner == null || !ContractRegistry.Active)
			{
				return "";
			}
			int count = 0;
			string supplierName = null;
			foreach (var contract in ContractRegistry.Snapshot())
			{
				if (contract.Active && contract.CustomerGuid == owner.Guid)
				{
					count++;
					supplierName ??= CompanyRegistry.ByGuid(contract.SupplierGuid)?.Name;
				}
			}
			if (count == 0)
			{
				return "";
			}
			return count == 1 && supplierName != null
				? $" · {MpStrings.Get("mp_ct_badge_one", supplierName)}"
				: $" · {MpStrings.Get("mp_ct_badge_many", count.ToString())}";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("OwnerBadgePresenter.ContractSuffix", swallowed);
			return "";
		}
	}

	private void SetDot(Color color)
	{
		if (_dot != null)
		{
			_dot.color = color;
		}
	}

	private static Color ParseColor(string hex, Color fallback)
	{
		if (!string.IsNullOrEmpty(hex) && ColorUtility.TryParseHtmlString(hex.StartsWith("#") ? hex : "#" + hex, out var parsed))
		{
			return parsed;
		}
		return fallback;
	}

	private void OnDestroy()
	{
		_disposed = true;
		_building = null;
		_unit = null;
	}
}
