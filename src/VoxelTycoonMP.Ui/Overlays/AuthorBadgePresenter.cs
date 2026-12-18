using System;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

/// <summary>«Кто построил» — в общей строке владения (OwnershipRow), последним ребёнком —
/// правая часть строки; бейдж компании (OwnerBadgePresenter) — первым ребёнком, левая.
/// Работает и в coop (в отличие от бейджа компании,
/// который скрыт вне separate — личное авторство осмысленно и когда компания общая).
/// Источник — AuthorshipRegistry, не зависит от того,
/// включён ли режим PersonalAuthorshipOnly: бейдж информационный, режим — только про права.</summary>
public class AuthorBadgePresenter : MonoBehaviour
{
	private Text _text;

	private Text _icon;

	private Building _building;

	private float _nextRefresh;

	private bool _disposed;

	private bool _loggedOnce;

	private bool _light;

	private Component _window;

	/// <summary>Фабрика бейджа на окне: крепим к контейнеру шапки
	/// (BadgeCommon.ResolveHeaderContainer — там же история бага крепления
	/// к window.transform напрямую), НЕ к TitleWrapper заголовка.</summary>
	public static AuthorBadgePresenter Attach(Component window)
	{
		try
		{
			var windowRoot = BadgeCommon.ResolveHeaderContainer(window, out bool viaReflection);
			if (windowRoot == null)
			{
				// null отсюда бывает только при window == null (живому окну вернётся
				// хотя бы window.transform) — имя окна в лог недоступно, не разыменовываем
				MpLog.Info("AuthorBadge: attach aborted, no container (window is null)");
				return null;
			}
			// HeaderContainer — вертикальный LayoutGroup, каждый прямой child в нём своя строка
			// (см. RichWindow.SetupHeaderLayoutGroup в декомпиле). Крепим бейдж напрямую сюда,
			// НЕ в TitleWrapper — тем самым он гарантированно на СВОЕЙ строке над заголовком и
			// физически не может наложиться на текст названия станции, каким бы длинным оно ни
			// было (два раздельных ряда, а не общий; ограничение длины самого ника — в Refresh()).
			var parent = windowRoot;
			var badgeObject = new GameObject("VTMP_AuthorBadge");
			badgeObject.transform.SetParent(parent, false);
			var badge = badgeObject.AddComponent<AuthorBadgePresenter>();
			badge._window = window;
			badge.Initialize();
			// диагностика attachment'а: Dbg — в файл мода всегда, в консоль только
			// при verbose
			MpLog.Dbg(
				$"AuthorBadge: attached to {window.GetType().Name} "
					+ $"via={(viaReflection ? "HeaderContainer" : "window.transform(fallback)")} parentRect={parent.name}");
			return badge;
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"AuthorBadge attach failed: {ex.Message}");
			return null;
		}
	}

	public void Bind(Building building)
	{
		MpLog.Dbg($"AuthorBadge: Bind building={(building != null ? building.AssetId.ToString() : "null")}");
		_building = building;
		Refresh();
	}

	private void Initialize()
	{
		try
		{
			// «кто построил» — правая часть общей строки владения (OwnershipRow): мягкий серый
			// текст, ширина по содержимому (flexible width нет — на остаток строки не растягивается).
			// SetAsLastSibling ниже ставит бейдж последним ребёнком строки, правее чипа компании
			// (OwnerBadgePresenter — первый, левый ребёнок); ни на заголовок, ни на чип не накладывается
			var row = OwnershipRow.GetOrCreate(transform.parent, _window);
			_light = OwnershipRow.IsLight(row);
			gameObject.AddComponent<RectTransform>();
			transform.SetParent(row, false);
			transform.SetAsLastSibling();
			var background = BadgeCommon.AddBackground(gameObject);
			var group = gameObject.AddComponent<HorizontalLayoutGroup>();
			group.padding = new RectOffset(0, 0, 0, 0);
			group.childAlignment = TextAnchor.MiddleLeft;
			group.childControlWidth = true;
			group.childControlHeight = true;
			group.childForceExpandWidth = false;
			group.childForceExpandHeight = false;
			group.spacing = MpUi.Scaled(5f);
			CreateIcon();
			var labelObject = new GameObject("Label", typeof(RectTransform));
			labelObject.transform.SetParent(transform, false);
			_text = labelObject.AddComponent<Text>();
			// на светлом теле — в размер подписи секции («IN STORAGE»), мельче, чем в тёмной шапке
			_text.fontSize = (int)MpUi.Scaled(_light ? 12f : 13f);
			_text.alignment = TextAnchor.MiddleLeft;
			_text.horizontalOverflow = HorizontalWrapMode.Overflow;
			// по умолчанию Truncate: если строка выше своей рамки, текст не рисуется вовсе (так подпись «пропала»)
			_text.verticalOverflow = VerticalWrapMode.Overflow;
			_text.supportRichText = true;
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
				MpLog.Swallowed("AuthorBadgePresenter.Initialize", swallowed);
				_text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
			}
			Tooltip.For(this, MpStrings.Get("mp_author_by"));
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"AuthorBadge init failed: {ex.Message}");
		}
	}

	private void CreateIcon()
	{
		var iconObject = new GameObject("Icon", typeof(RectTransform));
		iconObject.transform.SetParent(transform, false);
		var icon = iconObject.AddComponent<Text>();
		Fa.Solid.CircleUser.SetTo(icon);
		icon.fontSize = (int)MpUi.Scaled(_light ? 13f : 14f);
		icon.alignment = TextAnchor.MiddleCenter;
		icon.horizontalOverflow = HorizontalWrapMode.Overflow;
		icon.verticalOverflow = VerticalWrapMode.Overflow;
		icon.raycastTarget = false;
		icon.color = _light ? new Color(0.45f, 0.48f, 0.52f) : new Color(0.78f, 0.81f, 0.84f);
		_icon = icon;
		var size = iconObject.AddComponent<LayoutElement>();
		size.preferredWidth = MpUi.Scaled(14f);
		size.preferredHeight = MpUi.Scaled(14f);
		size.minWidth = MpUi.Scaled(14f);
		size.minHeight = MpUi.Scaled(14f);
		size.flexibleWidth = 0f;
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
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"AuthorBadge click: {ex.Message}");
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
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || _building == null)
			{
				SetBadgeVisible(false);
				LogOnce($"hidden: netActive={net != null && net.IsActive} building={_building != null}");
				return;
			}
			SetBadgeVisible(true);
			string authorGuid = AuthorshipRegistry.AuthorOf(_building);
			if (string.IsNullOrEmpty(authorGuid))
			{
				if (authorGuid == AuthorshipRegistry.PublicAuthor)
				{
					_text.text = MpStrings.Get("mp_author_public");
					_text.color = _light ? new Color(0.45f, 0.47f, 0.5f) : new Color(0.75f, 0.75f, 0.75f);
					if (_icon != null)
					{
						_icon.color = _light ? new Color(0.5f, 0.52f, 0.55f) : new Color(0.7f, 0.7f, 0.7f);
					}
				}
				else
				{
					// text == null: объекта нет в реестре вообще (старый мир/не зафиксировано) —
					// это НЕ «общий», см. AuthorshipRegistry.AuthorOf doc
					_text.text = MpStrings.Get("mp_author_unknown");
					_text.color = _light ? new Color(0.55f, 0.57f, 0.6f) : new Color(0.6f, 0.6f, 0.6f);
					if (_icon != null)
					{
						_icon.color = _light ? new Color(0.55f, 0.57f, 0.6f) : new Color(0.6f, 0.6f, 0.6f);
					}
				}
				LogOnce($"active, text='{_text.text}'");
				return;
			}
			// ник — произвольный пользовательский ввод (MpSettings.SetPlayerName), длина не
			// контролируется нами: без обрезки длинный ник в узких окнах (Депо) вылезал за
			// правый край — режем многоточием (MpUi.Ellipsis); затем экранируем угловые скобки.
			// Регистр ника не меняем: в игре он отображается своим написанием (LT-Host, а не LT-HOST).
			string identityName = NameOfIdentity(authorGuid);
			string authorName = MpUi.Ellipsis(identityName, 22).Replace('<', '‹').Replace('>', '›');
			bool isMine = string.Equals(authorGuid, MpSettings.IdentityGuid, StringComparison.Ordinal);
			string caption = MpStrings.Get("mp_author_by").Trim().ToUpperInvariant();
			string captionColor = _light ? "#7A828C" : "#A3ADB8";
			string nameColor = _light ? "#2B3036" : "#FFFFFF";
			_text.text = $"<color={captionColor}><size=9>{caption}</size></color> <color={nameColor}>{authorName}</color>";
			_text.color = Color.white;
			if (_icon != null)
			{
				_icon.color = isMine ? MpSettings.PlayerColorOrAuto : MpPalette.ForName(identityName);
			}
			LogOnce($"active, text='{_text.text}'");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"AuthorBadgePresenter.Refresh failed: {ex.Message}");
		}
	}

	// разовая диагностика геометрии (один раз на бейдж, не из Update-тика): Dbg —
	// файл мода всегда, консоль только при verbose
	private void LogOnce(string what)
	{
		if (_loggedOnce)
		{
			return;
		}
		_loggedOnce = true;
		try
		{
			var rect = (RectTransform)transform;
			MpLog.Dbg(
				$"AuthorBadge: {what} parent='{(rect.parent != null ? rect.parent.name : "null")}' anchoredPos={rect.anchoredPosition} "
					+ $"sizeDelta={rect.sizeDelta} activeInHierarchy={gameObject.activeInHierarchy} fontNull={_text.font == null}");
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"AuthorBadge LogOnce failed: {ex.Message}");
		}
	}

	private static string NameOfIdentity(string identityGuid)
	{
		// PlayerRegistry.Players — это подключения (сетевые пиры), собственная личность хоста
		// там не значится, поэтому для своего же guid имя нужно брать отдельно — иначе хост видел
		// на своих постройках не ник, а укороченный guid (баг-репорт со скриншотом "#8088e4").
		if (string.Equals(identityGuid, MpSettings.IdentityGuid, StringComparison.Ordinal))
		{
			return MpSettings.DisplayName;
		}
		try
		{
			foreach (var player in PlayerRegistry.Players)
			{
				if (string.Equals(player.IdentityGuid, identityGuid, StringComparison.Ordinal))
				{
					return player.Name;
				}
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("AuthorBadgePresenter.NameOfIdentity", swallowed);
		}
		// автор мог выйти из сессии — стабильный, но нечитаемый guid; показываем
		// укороченным, чтобы хотя бы отличать разных игроков друг от друга
		return $"#{identityGuid.Substring(0, Math.Min(6, identityGuid.Length))}";
	}

	private void OnDestroy()
	{
		_disposed = true;
		_building = null;
	}
}
