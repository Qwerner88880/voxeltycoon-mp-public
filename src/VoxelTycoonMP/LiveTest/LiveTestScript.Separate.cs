using System;
using System.Globalization;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Раздельные предприятия в сценарии. switch_mode (хост, до входа гостя) — та же функция, что за
// тумблером окна «Игроки»: режим берётся из самого мира, а не из файла правил рядом с сейвом
// (прогон 20261223-201605: сейв с «separate» только в .mpmeta.json загрузился как coop).
// research_set — исследование в своей лаборатории. foreign_demolish / foreign_research — гость
// трогает чужое: обязан получить отказ. Цели: «mode:<режим>», «research:<лаборатория>/<номер>»
public sealed partial class LiveTestScript
{
	private const string ModePrefix = "mode:";

	private const string ResearchPrefix = "research:";

	private bool SwitchMode(ScriptAction action, bool guest, out string reason)
	{
		if (guest || string.IsNullOrEmpty(action.Name))
		{
			reason = guest ? "switch_mode_host_only" : "mode_name_missing";
			return false;
		}
		_actionTarget = ModePrefix + action.Name;
		AdoptDepotTracks();
		reason = ModeMigration.Begin(action.Name) ?? "ok";
		return reason == "ok";
	}

	// Депо фикстурных миров поставлены драйвером мимо инструмента игры (fixture_mint.txt): их
	// внутренние рельсы без компании, а инструмент её проставляет (BuilderToolTrackHandler.PlaceGhost).
	// Смена режима такой мир отвергает: «orphan_buildings: 9», прогон 20261223-203156
	private static void AdoptDepotTracks()
	{
		var all = LazyManager<BuildingManager>.Current.GetAll();
		int adopted = 0;
		for (int i = 0; i < all.Count; i++)
		{
			if (ModeMigration.IsOrphanAfterMigration(all[i]) && all[i].Parent?.Company != null)
			{
				all[i].Company = all[i].Parent.Company;
				adopted++;
			}
		}
		MpLog.Info($"LIVETEST-SCRIPT: depot tracks adopted={adopted}");
	}

	private bool SetResearch(Company actor, bool guest, out string reason)
	{
		var lab = FirstOwned<Lab>(actor, null);
		var research = lab == null ? null : ResearchFor(actor, lab);
		if (research == null)
		{
			reason = lab == null ? "own_lab_not_found" : "research_not_found";
			return false;
		}
		_actionTarget = $"{ResearchPrefix}{KeyOfBuilding(lab)}/{research.AssetId}";
		return ChangeAndCheck(() => lab.Research == research, () => lab.Research = research, guest, out reason);
	}

	// Намерение уходит хосту мимо клиентского запрета: судится именно отказ хоста
	private bool SetForeignResearch(Company actor, bool guest, out string reason)
	{
		var lab = guest ? FirstForeign<Lab>(actor) : null;
		var research = lab == null ? null : ResearchFor(actor, lab);
		if (research == null)
		{
			reason = !guest ? "foreign_step_guest_only" : lab == null ? "foreign_lab_not_found" : "research_not_found";
			return false;
		}
		_actionTarget = $"{ResearchPrefix}{KeyOfBuilding(lab)}/{research.AssetId}";
		EconomyIntents.SendLabResearch(lab, research);
		reason = "sent";
		return true;
	}

	private bool DemolishForeign(Company actor, bool guest, out string reason)
	{
		var target = guest ? FirstForeign<Lab>(actor) : null;
		if (target == null)
		{
			reason = guest ? "foreign_building_not_found" : "foreign_step_guest_only";
			return false;
		}
		_actionTarget = "building:" + KeyOfBuilding(target);
		target.Remove(true);
		reason = target.IsBuilt ? "still_built" : "removed_locally";
		return true;
	}

	// Критерий хоста (EconomyIntents.ApplyLabResearch): не завершено, все родители завершены
	private static Research ResearchFor(Company actor, Lab lab)
	{
		string guid = CompanyRegistry.ByGameId(actor.Id)?.Guid;
		var all = LazyManager<ResearchManager>.Current.GetAll();
		Research chosen = null;
		for (int i = 0; i < all.Count; i++)
		{
			var research = all[i];
			if (research == lab.Research || CompanyResearch.IsCompleted(guid, research.AssetId)
				|| (chosen != null && chosen.AssetId <= research.AssetId) || !ParentsCompleted(guid, research))
			{
				continue;
			}
			chosen = research;
		}
		return chosen;
	}

	private static bool ParentsCompleted(string guid, Research research)
	{
		var parents = research.GetParentResearches();
		for (int i = 0; i < parents.Count; i++)
		{
			if (!CompanyResearch.IsCompleted(guid, parents[i].AssetId))
			{
				return false;
			}
		}
		return true;
	}

	// чужое — принадлежащее другой компании; городское и ничьё не в счёт
	private static T FirstForeign<T>(Company actor, Func<T, bool> fits = null) where T : Building
	{
		var all = LazyManager<BuildingManager>.Current.GetAll();
		T chosen = null;
		for (int i = 0; i < all.Count; i++)
		{
			if (all[i] is T building && building.IsBuilt && building.Company != null && building.Company != actor
				&& (fits == null || fits(building)) && (chosen == null || Before(building.Position, chosen.Position)))
			{
				chosen = building;
			}
		}
		return chosen;
	}

	// У гостя раздельный мир — это ещё и вторая компания: режим без неё не проверяет ничего
	private static string ProbeMode(string target)
	{
		int companies = Manager<CompanyManager>.Current.GetAll().Count;
		bool ok = string.Equals(CompanyRegistry.Mode, target.Substring(ModePrefix.Length), StringComparison.Ordinal)
			&& (LiveTest.IsHost || !CompanyRegistry.IsSeparate || companies > 1);
		return $"{target} found={(ok ? 1 : 0)} mode={CompanyRegistry.Mode} companies={companies}";
	}

	private static string ProbeResearch(string target)
	{
		int slash = target.LastIndexOf('/');
		if (FindBuiltBuilding(target.Substring(ResearchPrefix.Length, slash - ResearchPrefix.Length)) is not Lab lab)
		{
			return $"{target} missing";
		}
		int research = lab.Research?.AssetId ?? 0;
		return $"{target} found={(research.ToString() == target.Substring(slash + 1) ? 1 : 0)} research={research}";
	}

	// Счётчики по компаниям: общая сумма (LIVETEST-STATE) не видит, что деньги или заём ушли
	// не той компании. Поле компании: c<номер>=<деньги>/<займы>/<здания>/<машины>/<исследования>
	private static void LogCompanies(float elapsed, string trigger)
	{
		var companies = Manager<CompanyManager>.Current.GetAll();
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		var vehicles = LazyManager<VoxelTycoon.Tracks.VehicleManager>.Current.GetAll();
		var researches = LazyManager<ResearchManager>.Current.GetAll();
		var line = new StringBuilder();
		int orphans = 0;
		for (int i = 0; i < buildings.Count; i++)
		{
			orphans += ModeMigration.IsOrphanAfterMigration(buildings[i]) ? 1 : 0;
		}
		for (int c = 0; c < companies.Count; c++)
		{
			var company = companies[c];
			int built = 0;
			for (int i = 0; i < buildings.Count; i++)
			{
				built += buildings[i] != null && buildings[i].IsBuilt && buildings[i].Company == company ? 1 : 0;
			}
			int fleet = 0;
			for (int i = 0; i < vehicles.Count; i++)
			{
				fleet += vehicles[i] != null && vehicles[i].Company == company ? 1 : 0;
			}
			string guid = CompanyRegistry.ByGameId(company.Id)?.Guid;
			int done = 0;
			for (int i = 0; i < researches.Count; i++)
			{
				done += CompanyResearch.IsCompleted(guid, researches[i].AssetId) ? 1 : 0;
			}
			string money = double.IsPositiveInfinity(company.Money) ? "INF" : company.Money.ToString("0", CultureInfo.InvariantCulture);
			line.Append($" c{company.Id}={money}/{company.LoanCount}/{built}/{fleet}/{done}");
		}
		AppendContracts(line);
		MpLog.Info($"LIVETEST-COMPANIES t={elapsed:0} trigger={trigger} mode={CompanyRegistry.Mode} current={Company.Current?.Id ?? 0} orphans={orphans}{line}");
	}
}
