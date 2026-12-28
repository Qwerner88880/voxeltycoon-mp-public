using System.Text;
using HarmonyLib;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Game.UI;
using VoxelTycoon.Notifications;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Банкротство в сценарии. Три месяца долга в прогон не помещаются, поэтому здесь, в отличие от
// остального драйвера, пишутся поля счётчика компании; дальше всё делает сама игра.
//   debt        name=host|guest  компания в минусе (деньги меняет хост), срок банкротства настал
//   debt_month  name=host|guest  прошёл ещё месяц долга
//   debt_choose name=finish|continue|close  кнопка окна хоста или закрытие без выбора
//   debt_state  что видно: деньги, счёт месяцев, пауза, окна, последние уведомления
//   debt_menu   кнопка окна проигрыша
public sealed partial class LiveTestScript
{
	private static bool IsDebtKind(string kind)
	{
		return kind == "debt" || kind == "debt_month" || kind == "debt_choose" || kind == "debt_state" || kind == "debt_menu";
	}

	private bool RunDebt(ScriptAction action, out string reason)
	{
		_actionTarget = action.Name;
		reason = "ok";
		switch (action.Kind)
		{
			case "debt":
			case "debt_month":
				return SetDebt(action.Name, action.Kind == "debt", out reason);
			case "debt_choose":
				return ChooseDebt(action.Name, out reason);
			case "debt_menu":
				var loosing = UIManager.Current.FindWindow<LoosingWindow>();
				reason = loosing != null ? "ok" : "loosing_window_missing";
				loosing?.OnButtonClick();
				return loosing != null;
		}
		LogDebtState(action.Index);
		return true;
	}

	private static bool SetDebt(string whose, bool first, out string reason)
	{
		Company company = null;
		var records = Manager<CompanyManager>.Current.GetAll();
		var main = CompanyRegistry.IsSeparate ? CompanyRegistry.GameCompany(CompanyRegistry.MainRecord) : Company.Current;
		for (int i = 0; i < records.Count; i++)
		{
			if (ReferenceEquals(records[i], main) == (whose == "host"))
			{
				company = records[i];
			}
		}
		if (company == null)
		{
			reason = "company_not_found";
			return false;
		}
		if (first && LiveTest.IsHost && company.Money >= 0.0)
		{
			company.AddMoney(-company.Money - 50000.0, BudgetItem.Other);
		}
		var fields = Traverse.Create(company);
		if (first)
		{
			fields.Field("_negativeMonths").SetValue(2);
		}
		int months = fields.Field("_negativeMonths").GetValue<int>();
		float? since = LazyManager<TimeManager>.Current.WorldTime - TimeManager.MonthsToGameSeconds(months + 1) - 1f;
		fields.Field("_negativeMoneyTime").SetValue(since);
		reason = "ok";
		return true;
	}

	private static bool ChooseDebt(string choice, out string reason)
	{
		var window = UnityEngine.Object.FindFirstObjectByType<MpConfirmWindow>();
		if (window == null)
		{
			reason = "dialog_missing";
			return false;
		}
		reason = "ok";
		if (choice == "close")
		{
			window.Close();
			return true;
		}
		string caption = MpStrings.Get(choice == "finish" ? "mp_bankrupt_finish_btn" : "mp_bankrupt_continue_btn");
		foreach (var button in window.GetComponentsInChildren<Button>(true))
		{
			var label = button.GetComponentInChildren<Text>(true);
			if (label != null && string.Equals(label.text, caption, System.StringComparison.OrdinalIgnoreCase))
			{
				button.onClick.Invoke();
				return true;
			}
		}
		reason = "button_missing";
		return false;
	}

	private static void LogDebtState(int id)
	{
		var line = new StringBuilder();
		var companies = Manager<CompanyManager>.Current.GetAll();
		for (int i = 0; i < companies.Count; i++)
		{
			line.Append($" c{companies[i].Id}={companies[i].Money:0}/m{Traverse.Create(companies[i]).Field("_negativeMonths").GetValue<int>()}");
		}
		var notes = Manager<NotificationManager>.Current.GetAll();
		for (int i = System.Math.Max(0, notes.Count - 4); i < notes.Count; i++)
		{
			line.Append($" | {notes[i].Title}: {notes[i].Message}");
		}
		var time = LazyManager<TimeManager>.Current;
		MpLog.Info($"LIVETEST-DEBT id={id} current={Company.Current?.Id} forcedPause={time.ForcedPause} worldTime={time.WorldTime:0} "
			+ $"dialog={UnityEngine.Object.FindFirstObjectByType<MpConfirmWindow>() != null} loosing={UIManager.Current.FindWindow<LoosingWindow>() != null} notes={notes.Count}{line}");
	}
}
