using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Game.UI.ModernUI;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Построение UI: полная карта, боковые кнопки-тумблеры, пиксельные иконки-спрайты, диагдамп канваса.
internal static partial class MapOverlayController
{
	// Глифы Font Awesome 6 (сплошные): чёткие, плотные, заполняют клетку — глифы Ketizoloto были
	// тонкими контурами и терялись на карте
	/// <summary>Адаптер к ToolbarAction: действие кнопки + признак «слой включён».
	/// У разовых действий (вся область / к себе / закрыть) признак всегда false —
	/// ToolbarItem показывает неактивное состояние, как у невыбранного инструмента.</summary>
}
