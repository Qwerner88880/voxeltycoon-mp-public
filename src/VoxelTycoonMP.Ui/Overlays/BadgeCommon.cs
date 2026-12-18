using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

/// <summary>Общее для бейджей окна (AuthorBadgePresenter/OwnerBadgePresenter) и значков
/// контрактов: поиск контейнера шапки окна, скрытие бейджа без деактивации GameObject
/// и обрезка автопрефикса имени компании. Раньше каждый кусок жил своей копией в каждом
/// классе — копии расходились (разные логи, разное поведение), см. аудит пакета 044, F11.</summary>
internal static class BadgeCommon
{
	/// <summary>Прозрачный фон-приёмник для Button: сам бейдж теперь строка футера,
	/// без плашки; фон нужен только чтобы клик по аватару/имени открывал окно постройки.</summary>
	internal static Panel AddBackground(GameObject badge)
	{
		var background = badge.AddComponent<Panel>();
		background.color = Color.clear;
		background.raycastTarget = true;
		return background;
	}

	/// <summary>Контейнер шапки для крепления бейджа. Окно (RichWindow.gameObject) само несёт
	/// VerticalLayoutGroup, а видимая шапка лежит во вложенном "Root"-объекте (см.
	/// Window.InitializeFrame в декомпиле) — крепление прямо к window.transform ставило бейдж
	/// в чужих координатах (сплющенное пятно — баг-репорт «Большой склад»). Нужен именно
	/// HeaderContainer (protected на RichWindow), берём рефлексией по цепочке базовых типов.
	/// Свойство найдено, но значение null (или ошибка рефлексии) — фоллбэк на голый Transform:
	/// живому окну вернётся хотя бы оно. null — только если само окно null.</summary>
	internal static Transform ResolveHeaderContainer(Component window, out bool viaReflection)
	{
		viaReflection = false;
		if (window == null)
		{
			return null;
		}
		try
		{
			for (var type = window.GetType(); type != null; type = type.BaseType)
			{
				var property = type.GetProperty("HeaderContainer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
				if (property != null)
				{
					if (property.GetValue(window) is Transform header && header != null)
					{
						viaReflection = true;
						return header;
					}
					break;
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Info($"Badge HeaderContainer reflect failed: {ex.Message}");
		}
		return window.transform;
	}

	/// <summary>Скрытие/показ бейджа БЕЗ деактивации GameObject: Unity не зовёт Update у
	/// неактивных объектов, и после отключения сети с возвратом (AuthorBadge) или миграции
	/// режима separate→coop→separate (OwnerBadge) бейдж оставался скрытым навсегда. Голая
	/// alpha=0 тоже не годится: она НЕ выводит элемент из HorizontalLayoutGroup строки, и
	/// скрытый бейдж продолжал резервировать в OwnershipRow невидимый промежуток шириной
	/// устаревшего текста. Поэтому CanvasGroup (alpha/interactable/blocksRaycasts) +
	/// LayoutElement.ignoreLayout при скрытии + очистка текста (вернётся первым же видимым
	/// Refresh) — GameObject остаётся активным, Update идёт.</summary>
	internal static void SetBadgeVisible(Component badge, Text text, ref CanvasGroup visibilityGroup, ref LayoutElement layoutElement, bool visible)
	{
		if (visibilityGroup == null)
		{
			visibilityGroup = badge.GetComponent<CanvasGroup>();
			if (visibilityGroup == null)
			{
				visibilityGroup = badge.gameObject.AddComponent<CanvasGroup>();
			}
		}
		visibilityGroup.alpha = visible ? 1f : 0f;
		visibilityGroup.interactable = visible;
		visibilityGroup.blocksRaycasts = visible;
		if (layoutElement == null)
		{
			layoutElement = badge.GetComponent<LayoutElement>();
			if (layoutElement == null)
			{
				layoutElement = badge.gameObject.AddComponent<LayoutElement>();
			}
		}
		layoutElement.ignoreLayout = !visible;
		if (!visible && text != null)
		{
			text.text = "";
		}
	}

	/// <summary>Имя компании для показа без автопрефикса: безымянным компаниям реестр
	/// генерирует имя «Company {ник игрока}» (CompanyRegistry.Provision) — в бейджах владельца
	/// и значках контрактов показываем только ник. Ровно «Company » без продолжения не трогаем
	/// (не превращаем в пустую строку).</summary>
	internal static string TrimAutoPrefix(string companyName)
	{
		if (companyName != null && companyName.StartsWith("Company ", StringComparison.Ordinal) && companyName.Length > 8)
		{
			return companyName.Substring(8);
		}
		return companyName;
	}
}
