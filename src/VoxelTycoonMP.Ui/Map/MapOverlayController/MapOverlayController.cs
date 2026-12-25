using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Cities;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Ядро: состояния, вложенные структуры (RenderedFrame/CityBadge/PlayerMarker/StationMarker), всё статическое состояние карты.
/// <summary>Состояния контроллера карты — MINIMAP_PLAN §9. Faulted отключает карту
/// до смены мира/сессии: ни цикла исключений каждый кадр, ни повторных тостов.</summary>
internal enum MapControllerState
{
	Unavailable,
	Mini,
	Full,
	Hidden,
	Faulted
}

/// <summary>Перехватчик горячих клавиш на время открытой полной карты (план §7.2-7.3):
/// игровой стек InputManager опрашивает обработчиков с конца — наш перехватчик первым
/// получает ВСЕ хоткеи и потребляет их (включая Escape → закрыть карту), пока карта открыта.
/// В текущей сборке мёртв: полная карта выключена (FullMapEnabled=false, Session.cs) —
/// AcquireInput зовётся только из OpenFull, перехватчик не кладётся в стек.</summary>

internal class MapInputInterceptor : IInputHandler
{
	public bool BlocksInput(HotkeyValue hotkeyValue)
	{
		return MapOverlayController.IsFullOpen();
	}

	public bool HandleInput(HotkeyValue hotkeyValue)
	{
		return MapOverlayController.HandleHotkey(hotkeyValue);
	}
}

/// <summary>Контроллер карты (Этапы 1-2 плана): состояния, собственный Canvas (§4.1),
/// захват/освобождение ввода, DesiredView vs RenderedFrame (§6.3), расписание рендера
/// мини/полной карты, fit реальных регионов, pan/zoom-to-cursor, кнопки «Вся область»/«К себе».
/// Полная карта выключена решением владельца (FullMapEnabled=false, Session.cs): все
/// полнокартные пути (захват ввода, рендер/метки/пан-зум полной карты) в текущей сборке
/// недостижимы — OpenFull отсекается флагом, IsFullOpen() всегда false — и будут вычищены
/// отдельным заходом (обещание в Session.cs); живая часть — мини-карта.
/// Сетевых и игровых мутаций нет: карта ничего не отправляет, не строит и не двигает
/// основную камеру. Математика — MapViewTransform, камера/RT — MapRenderer.
/// Владение: static в AppDomain; при двойной загрузке DLL EnsureCanvasAndMini удаляет
/// одноимённые GameObject и RenderTexture прошлой копии.</summary>

internal static partial class MapOverlayController
{
	private const float MiniDiameter = 160f;

	// Заголовка карты больше нет (надпись «Карта» убрана), поэтому верхней полосы
	// нет тоже: было — 56 px пустоты, из-за чего карта начиналась ниже края экрана.
	private const float HeaderHeight = 0f;

	private const float BottomMargin = 12f;

	private struct RenderedFrame
	{
		public MapView View;

		public float At;

		public bool Valid;
	}

	private static MapControllerState _state;

	private static Canvas _canvas;

	private static GameObject _miniRoot;

	private static GameObject _fullRoot;

	private static RawImage _miniGround;

	private static RawImage _fullViewport;

	private static RectTransform _badgeLayer;

	private static Texture2D _circleTex;

	private static Texture2D _ringTex;

	private static Sprite _circleSprite;

	private static Sprite _ringSprite;

	private static MapViewRect _bounds;

	private static bool _boundsValid;

	private static float _nextBoundsCheckAt;

	private static MapView _desired;

	private static RenderedFrame _rendered;

	private static RenderedFrame _renderedMini;

	// фактически показанный вид мини-карты (рендер + uv-сдвиг к камере)
	private static MapView _miniDisplayView;

	private static float _nextMiniRenderAt;

	private static float _nextFullRenderAt;

	private static bool _hadFullView;

	private struct CityBadge
	{
		public GameObject Go;

		public Vector2 Anchor;

		public City City;
	}

	private static readonly List<CityBadge> _cityBadges = new();

	private struct PlayerMarker
	{
		public GameObject Go;

		public Image Dot;

		public Image Ring;

		public Text Label;

		public RectTransform Rt;

		public int PlayerId;

		public bool IsSelf;
	}

	private static readonly List<PlayerMarker> _playerMarkers = new();

	private struct StationMarker
	{
		public GameObject Go;

		public RectTransform Rt;

		public Text Label;

		public Image Img;

		public Color CatColor;

		public Color OwnerColor;

		public bool HasOwner;

		// постройка-источник владения: реестр компаний может догрузиться/обновиться
		// ПОСЛЕ создания маркера — цвет владельца перечитывается по ней (040-F7)
		public Building OwnerSource;

		public Vector2 Anchor;

		public byte Category;
	}

	private static readonly List<StationMarker> _stationMarkers = new();

	private static HashSet<int> _buildingIds = new();

	private static RectTransform _stationLayer;

	private static bool _showCities = true;

	private static bool _showStations = true;

	private static bool _showBuildings = true;

	private static bool _showPlayers = true;

	private static bool _showVehicles = true;

	private static bool _showOwnership = true;

	// слой маршрутов на полной карте: линии станция→станция
	// по цепочке остановок каждого маршрута, цвет — цвет маршрута игры
	private static bool _showRoutes = true;

	// отметки тоннелей на полной карте: собственный тумблер — гасятся отдельно
	// от линий маршрутов, а не общим флагом слоя маршрутов (аудит 042-F4)
	private static bool _showTunnels = true;

	/// <summary>Сегмент линии маршрута: тянущийся RectTransform (pivot — нижний
	/// центр, поворот к точке B), мировые координаты хранятся для репозиции
	/// каждый кадр по RENDERED-виду.</summary>
	private sealed class RouteLine
	{
		public GameObject Go;

		public RectTransform Rt;

		public Image Img;

		public Vector2 WorldA;

		public Vector2 WorldB;

		// сегмент — отметка тоннеля: гасится тумблером _showTunnels, а не слоем маршрутов
		public bool Tunnel;
	}

	private static readonly List<RouteLine> _routeLines = new();

	private static RectTransform _routeLayer;

	// снапшот полилиний маршрутов (перестройка раз в 3с): точки — центры построек остановок
	private static List<List<Vector2>> _routePoints;

	private static List<Color> _routeColors;

	private static float _nextRouteSnapshotAt;

	// транспорт на полной карте: список раз в 0.3с (AllVehicles строит List),
	// позиции — каждый кадр из transform (без аллокаций)
	private sealed class VehicleMarker
	{
		public GameObject Go;

		public RectTransform Rt;

		public Image Img;

		public Vehicle V;
	}

	private static readonly List<VehicleMarker> _vehicleMarkers = new();

	private static List<Vehicle> _vehicleList;

	private static float _nextVehicleListAt;

	// любое игровое окно открыто — мини-карта спрятана (окно НАД мини;
	// наш overlay-канвас сортировкой выше игровых окон)
	private static bool _miniHiddenByGameWindow;

	private static RectTransform _miniMarkersLayer;

	// кэш точек мини-карты: раньше КАЖДЫЙ кадр — копия списка игроков (под локом),
	// Transform.Find("P"+id) с конкатенацией и GetComponent; теперь словарь + ростер раз в 0.5с
	private sealed class MiniDot
	{
		public GameObject Go;
		public RectTransform Rt;
		public Image Img;

		// стрелка «за краем круга»: включается, когда точка
		// игрока вне радиуса мини-карты
		public GameObject ArrowGo;

		public RectTransform ArrowRt;

		public Image ArrowImg;
	}

	private static readonly Dictionary<int, MiniDot> _miniDotsById = new();

	private static List<PlayerRegistry.Entry> _miniRoster;

	private static HashSet<int> _miniRosterIds;

	private static float _nextMiniRosterAt;

	private static bool _indicatorsHiddenByUs;

	private static readonly List<Canvas> _indicatorCanvases = new();
}
