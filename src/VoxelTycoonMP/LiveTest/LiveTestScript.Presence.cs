using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Что игроки показывают друг другу: метка «посмотри сюда» и призрак стройки, пока её примеряют.
// Каждая сторона записывает, чьи метки и призраки видит сейчас; судья ищет у остальных показанное одной
public sealed partial class LiveTestScript
{
	private string _presence;

	// вместо примеряемого здания — своё готовое: снимает и шлёт его тот же код, что у инструмента стройки
	private Building _heldPreview;

	private bool ShareLook(out string reason)
	{
		var building = OwnBuilding();
		reason = building == null ? "no_own_building" : "ok";
		if (building == null)
		{
			return false;
		}
		Vector3 point = building.transform.position + Vector3.up;
		_actionTarget = Spot(point);
		PresenceMarkers.SendLookHere(point);
		return true;
	}

	private bool HoldPreview(bool show, out string reason)
	{
		_heldPreview = show ? OwnBuilding() : null;
		reason = show && _heldPreview == null ? "no_own_building" : "ok";
		_actionTarget = _heldPreview == null ? "-" : Spot(_heldPreview.transform.position);
		if (!show)
		{
			ModEntry.BuildPreview.CancelOnToolClosed();
		}
		return reason == "ok";
	}

	private static Building OwnBuilding()
	{
		return LazyManager<BuildingManager>.Current.GetAll().ToList()
			.Where(b => b.IsBuilt && b.Company == Company.Current && b is Device or Mine).OrderBy(b => b.Id).FirstOrDefault();
	}

	private void TickPresence()
	{
		if (_heldPreview != null)
		{
			// инструмент стройки делает это каждый кадр, пока здание на курсоре
			ModEntry.BuildPreview.CaptureLocal(_heldPreview, null);
		}
		string now = $"marks={Spots(PresenceMarkers.Shown())} previews={Spots(ModEntry.BuildPreview.Shown())}";
		if (now != _presence)
		{
			_presence = now;
			MpLog.Info($"LIVETEST-PRESENCE role={LiveTest.Role} {now}");
		}
	}

	private static string Spots(List<(string Author, Vector3 At)> shown)
	{
		return shown.Count == 0 ? "-" : string.Join(";", shown.ConvertAll(s => s.Author + "@" + Spot(s.At)));
	}

	private static string Spot(Vector3 at)
	{
		return string.Format(CultureInfo.InvariantCulture, "{0:0.0},{1:0.0},{2:0.0}", at.x, at.y, at.z);
	}
}
