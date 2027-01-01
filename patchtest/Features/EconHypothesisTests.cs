using System;
using System.Collections.Generic;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Закрытие конкретных hypothesis-пунктов экономического аудита:
// H-1/R-5 (coop-прогресс исследований), H-3 (штраф без плательщика),
// H-4/H-5 (throw после частичной мутации), H-8 (битый JSON контрактов),
// H-10 (renew-only пропуск в StateFingerprint).
internal static class EconHypothesisTests
{
	private static int _failed;

	private static void Check(string name, bool ok, string detail = null)
	{
		Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name + (detail != null ? " :: " + detail : ""));
		if (!ok) _failed++;
	}

	public static int Run()
	{
		_failed = 0;
		try
		{
			string root = FindRoot();
			string intents = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Intents.cs"))
				+ File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "DeviceIntents.cs"))
				+ File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "StorageLinkIntents.cs"))
				+ File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "MoneyIntents.cs"))
				+ File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "VehicleIntents.cs"))
				+ File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "ReplacementSettingsIntents.cs"));
			string steps = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Economy", "CityFundIntentSteps.cs"));
			string contracts = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Contracts", "ContractRegistry.cs"));
			string research = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "Company", "CompanyResearch.cs"));
			string helper = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Economy", "Research", "ResearchCompanyHelper.cs"));
			string hq = intents.Substring(intents.IndexOf("static void HandleHqUpgradeIntent", StringComparison.Ordinal));
			hq = hq.Substring(0, hq.IndexOf("static void HandleLoanIntent", StringComparison.Ordinal));
			Check("H-4: NoteUncovered до HQ Upgrade/SetLevel, catch -> Fail при mutated",
				hq.Contains("MutationJournal.NoteUncovered(\"hq upgrade; not invertible\")")
				&& hq.IndexOf("NoteUncovered(\"hq upgrade; not invertible\")", StringComparison.Ordinal)
					< hq.IndexOf("headquarters.Upgrade()", StringComparison.Ordinal)
				&& hq.Contains("MpOpContext.Fail(\"apply_error\", \"HandleHqUpgradeIntent\", ex)")
				&& hq.Contains("bool mutated = false"));
			Check("H-5: CityFund NoteUncovered до Fund и catch -> Fail при fundingStarted",
				steps.Contains("MutationJournal.NoteUncovered(\"city fund; not invertible\")")
				&& steps.IndexOf("NoteUncovered(\"city fund; not invertible\")", StringComparison.Ordinal)
					< steps.IndexOf("selectedDemand.Fund()", StringComparison.Ordinal)
				&& intents.Contains("MpOpContext.Fail(\"apply_error\", \"HandleCityFundIntent\", ex)")
				&& intents.Contains("bool fundingStarted = false"));
			Check("H-3: контрактный штраф не начисляется получателю без плательщика",
				contracts.Contains("if (payer == null)")
				&& contracts.IndexOf("if (payer == null)", StringComparison.Ordinal)
					< contracts.IndexOf("receiver?.AddMoney(penalty, 0, false)", StringComparison.Ordinal)
				&& contracts.Contains("payer.AddMoney(0.0 - penalty, 0, false)"));
			Check("H-1: coop-прогресс хранится в __coop_main__, getters/client fallback и CompleteDay Postfix",
				research.Contains("SetProgressDays(string companyGuid, int researchAssetId, int days)")
				&& helper.Contains("TryCoopClientProgressDays")
				&& File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Economy", "Research",
					"ResearchManager_GetCompletedDays_Patch.cs")).Contains("TryCoopClientProgressDays")
				&& File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Economy", "Research",
					"ResearchManager_GetProgress_Patch.cs")).Contains("TryCoopClientProgressDays")
				&& File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Economy", "Research",
					"ResearchManager_GetRemainingDays_Patch.cs")).Contains("TryCoopClientProgressDays")
				&& File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Economy", "Research",
					"ResearchManager_CompleteDay_Patch.cs")).Contains("ResearchSync.SendCompanyResearchSync()"));

			// H-1: абсолютная запись прогресса не уменьшает накопленное.
			CompanyResearch.Clear();
			CompanyResearch.SetProgressDays(CompanyResearch.CoopMainKey, 77, 3);
			CompanyResearch.SetProgressDays(CompanyResearch.CoopMainKey, 77, 1);
			Check("H-1: SetProgressDays хранит max(progress) в __coop_main__",
				CompanyResearch.GetProgressDays(CompanyResearch.CoopMainKey, 77) == 3
				&& CompanyResearch.ProgressSnapshot().ContainsKey(CompanyResearch.CoopMainKey));
			CompanyResearch.Clear();

			// H-8: битый JSON не валит реестр, NaN/∞ нормализуются, null/дубли id отбрасываются/перенумеруются.
			ContractRegistry.ResetForTest();
			string broken = "{\"NextId\":2147483647,\"Contracts\":[" +
				"null," +
				"{\"Id\":1,\"ItemId\":5,\"CustomerGuid\":\"c\",\"SupplierGuid\":\"s\",\"SignedAt\":100,\"ExpiresAt\":\"NaN\",\"Satisfaction\":\"NaN\",\"VisitDays\":null,\"Active\":true}," +
				"{\"Id\":1,\"ItemId\":6,\"CustomerGuid\":\"c\",\"SupplierGuid\":\"s\",\"SignedAt\":100,\"ExpiresAt\":160,\"Satisfaction\":50,\"VisitDays\":null,\"Active\":true}" +
				"]}";
			ContractRegistry.LoadFromJson(broken);
			var loaded = ContractRegistry.Snapshot();
			bool sane = loaded.Count == 2;
			var ids = new HashSet<int>();
			foreach (var contract in loaded)
			{
				if (contract == null || contract.VisitDays == null || !ids.Add(contract.Id)
					|| contract.Id <= 0 || double.IsNaN(contract.ExpiresAt) || double.IsInfinity(contract.ExpiresAt)
					|| float.IsNaN(contract.Satisfaction) || contract.Satisfaction < 0f || contract.Satisfaction > 100f)
				{
					sane = false;
				}
			}
			Check("H-8: LoadFromJson нормализует null/NaN/дубли id, ActiveFor не падает", sane);
			bool activeForOk = true;
			try
			{
				ContractRegistry.ActiveFor("c", 5);
				ContractRegistry.ActiveFor("c", 6);
			}
			catch
			{
				activeForOk = false;
			}
			Check("H-8: ActiveFor после санитизации не бросает", activeForOk);

			// R-01: null-значения вложенных коллекций не должны давать NRE в
			// SignableFor/OnDeliveryVisit/RemoveVanishedPairs.
			ContractRegistry.ResetForTest();
			string brokenMaps = "{\"FirstRights\":{\"c|5\":null},\"Deliverers\":{\"c|5\":null},"
				+ "\"BanUntil\":{\"s|c\":\"NaN\"},\"CityClaims\":{\"c|5\":null}}";
			ContractRegistry.LoadFromJson(brokenMaps);
			ContractRegistry.NowProvider = () => 100.0;
			bool mapsOk = true;
			try
			{
				ContractRegistry.SignableFor("s");
				ContractRegistry.OnDeliveryVisit("s", "c", 5, 2.0, new ContractRegistry.DeliveryVisit { Fill = 1f, Key = "k" });
			}
			catch
			{
				mapsOk = false;
			}
			Check("R-01: LoadFromJson санитизирует null FirstRights/Deliverers/BanUntil/CityClaims", mapsOk);
			ContractRegistry.ResetForTest();

			// H-10: renew меняет только ExpiresAt — отпечаток должен измениться.
			ContractRegistry.SeedForTest(new ContractRecord
			{
				Id = 1, ItemId = 5, CustomerGuid = "c", SupplierGuid = "s",
				SignedAt = 100, ExpiresAt = 160, Satisfaction = 50, Active = true
			});
			long before = ContractRegistry.Fingerprint();
			var snap = ContractRegistry.Snapshot();
			snap[0].ExpiresAt = 220;
			long after = ContractRegistry.Fingerprint();
			Check("H-10: Fingerprint учитывает ExpiresAt (renew)", before != after);
			ContractRegistry.ResetForTest();
		}
		catch (Exception ex)
		{
			Console.WriteLine("  FAIL  econ hypothesis suite crashed: " + ex);
			return 1;
		}
		Console.WriteLine(_failed == 0 ? "ECON-HYPOTHESES: ALL OK" : $"ECON-HYPOTHESES: {_failed} FAILED");
		return _failed == 0 ? 0 : 1;
	}

	private static string FindRoot()
	{
		string dir = AppContext.BaseDirectory;
		for (int i = 0; i < 8 && dir != null; i++)
		{
			if (Directory.Exists(Path.Combine(dir, "src", "VoxelTycoonMP"))
				&& Directory.Exists(Path.Combine(dir, "patchtest")))
			{
				return dir;
			}
			var parent = Directory.GetParent(dir);
			dir = parent?.FullName;
		}
		throw new DirectoryNotFoundException("repo root not found");
	}
}
