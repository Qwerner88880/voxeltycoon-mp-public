using System;
using UnityEngine;
using VoxelTycoon.Cities;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Бейджи городов: якорь бейджа в мировых XZ. Построение/перестройка бейджей
// полной карты вычищены вместе с самой полной картой (FullMapEnabled=false);
// единственный живой потребитель якоря — мини-карта (UpdateMiniCityMarkers).
internal static partial class MapOverlayController
{
	/// <summary>Якорь бейджа города: CityHall.HintPosition — центр видимого здания
	/// ратуши (ТАК ЖЕ цепляет бейдж сама игра в CityIndicator); fallback — City.Position.</summary>
	private static Vector2 CityBadgeAnchor(City city)
	{
		try
		{
			if (city.CityHall != null)
			{
				var hintPosition = city.CityHall.HintPosition;
				return new Vector2(hintPosition.x, hintPosition.z);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"MAP.CityBadgeAnchor: {ex.Message}");
		}
		return new Vector2(city.Position.X, city.Position.Z);
	}
}
