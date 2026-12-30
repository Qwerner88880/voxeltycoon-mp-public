using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Поломки из логов живых игроков: потерянные дороги, вход в мир и снос гостем.
internal static class PlayerBugTests
{
	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static
		| BindingFlags.Public | BindingFlags.NonPublic;

	private static int _failed;

	public static int Run()
	{
		_failed = 0;
		Console.WriteLine("-- player bugs --");
		CheckHostSilenceAfterLoad();
		CheckOwnEditsAreNotStale();
		CheckFrequentRemovalIsRetried();
		CheckForeignTargetIsSkipped();
		CheckRetriesEndInRejection();
		CheckAllowInUnsavedWorld();
		CheckReconnectButtonDoesNotRepeatHello();
		return _failed == 0 ? 0 : 1;
	}

	private static void Check(string name, bool ok, string detail = null)
	{
		Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name + (ok || detail == null ? "" : $" ({detail})"));
		if (!ok) _failed++;
	}

	private static string Source(string relative)
	{
		string dir = AppContext.BaseDirectory;
		while (dir != null && !File.Exists(Path.Combine(dir, "tools", "verify_all.cmd")))
		{
			dir = Directory.GetParent(dir)?.FullName;
		}
		return File.ReadAllText(Path.Combine(dir ?? ".", relative)).Replace("\r\n", "\n");
	}
	private static NetMessage Command(string nonce, long expected)
	{
		return new NetMessage
		{
			JoinNonce = nonce,
			ExpectedKeys = new[] { "Z:17,6" },
			ExpectedVersions = new[] { expected },
		};
	}

	private static void CheckHostSilenceAfterLoad()
	{
		var monitor = new PeerLivenessMonitor(timeoutSeconds: 30f);
		monitor.Clear();
		try
		{
			monitor.NoteConnected(0, 100f);
			Check("загрузка 39 с: без сброса хост считается пропавшим", monitor.DeadPeers(139f)?.Contains(0) ?? false);
			monitor.RestartSilence(0, 139f);
			Check("после загрузки отсчёт тишины хоста начинается заново", monitor.DeadPeers(140f) == null);
			Check("хост, молчащий и дальше, всё равно считается пропавшим", monitor.DeadPeers(170f)?.Contains(0) ?? false);
			monitor.NoteGone(0);
			monitor.RestartSilence(0, 171f);
			Check("сброс не оживляет уже закрытое соединение", monitor.TrackedCount == 0);
		}
		finally
		{
			monitor.Clear();
		}
		string ready = Source("src/VoxelTycoonMP/ModEntry/ModEntry.Lifecycle.cs");
		int announce = ready.IndexOf("private void AnnounceClientReady()", StringComparison.Ordinal);
		int restart = announce < 0 ? -1 : ready.IndexOf("NetSession.RestartHostSilence();", announce, StringComparison.Ordinal);
		int sent = announce < 0 ? -1 : ready.IndexOf("Type = MsgType.ClientReady", announce, StringComparison.Ordinal);
		Check("гость сбрасывает отсчёт, объявляя готовность", restart > announce && sent > restart);
	}

	private static void CheckOwnEditsAreNotStale()
	{
		var zone = new HashSet<string> { "Z:17,6" };
		ObjectVersions.Clear();
		try
		{
			for (int i = 0; i < 11; i++)
			{
				ObjectVersions.BumpAll(zone, "host");
			}
			int accepted = 0;
			for (int op = 0; op < 17; op++)
			{
				if (CommandPipeline.FindVersionMismatch(zone, Command("guest", 11)) == null)
				{
					accepted++;
					ObjectVersions.BumpAll(zone, "guest");
				}
			}
			Check("дорога через 16 помех: хост принимает все 17 команд с первого раза", accepted == 17, accepted.ToString());
			Check("чужая команда с той же старой версией — «нужно обновить»",
				CommandPipeline.FindVersionMismatch(zone, Command("other", 11)) == "Z:17,6");
			Check("версия старее своей цепочки правок — «нужно обновить»",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 10)) == "Z:17,6");
			Check("версия из будущего — «нужно обновить»",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 99)) == "Z:17,6");
			ObjectVersions.BumpAll(zone, "other");
			Check("после чужой правки зоны прежняя версия гостя устарела",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 28)) == "Z:17,6");
			ObjectVersions.BumpAll(zone, "guest");
			Check("чужая правка внутри своей цепочки не теряется",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 28)) == "Z:17,6"
				&& CommandPipeline.FindVersionMismatch(zone, Command("guest", 29)) == null);
			ObjectVersions.BumpAll(zone);
			Check("правка без автора обрывает цепочку",
				CommandPipeline.FindVersionMismatch(zone, Command("guest", 29)) == "Z:17,6");
		}
		finally
		{
			ObjectVersions.Clear();
		}
		Check("обе точки применения называют автора правки",
			Source("src/VoxelTycoonMP/ModEntry/ModEntry.Update.cs").Contains("BumpAll(MpOpContext.ActualTouched, netMessage.JoinNonce)")
			&& Source("src/VoxelTycoonMP/ModEntry/ModEntry.Dependencies.cs").Contains("BumpAll(MpOpContext.ActualTouched, cmd.Msg.JoinNonce)"));
	}

	// Два сноса быстрее 10 с: хост отказывал, а гость ждал план 150 с, и следующие сносы стояли
	private static void CheckFrequentRemovalIsRetried()
	{
		var ops = (System.Collections.IDictionary)typeof(RemovalFlow).GetField("PendingOps", Any).GetValue(null);
		var opType = typeof(RemovalFlow).GetNestedType("PendingOp", Any);
		var stateField = opType.GetField("State", Any);
		object Add(int requestId, string state, byte kind = RemovalPlanStore.KindDemolish)
		{
			object op = Activator.CreateInstance(opType, true);
			opType.GetField("Kind", Any).SetValue(op, kind);
			stateField.SetValue(op, Enum.Parse(stateField.FieldType, state));
			ops[requestId] = op;
			return op;
		}
		NetMessage Request(int requestId, MsgType type = MsgType.RemovalAnalysisRequest)
		{
			return new NetMessage { Type = type, RequestId = requestId };
		}
		ops.Clear();
		try
		{
			object op = Add(1, "AwaitingAnalysis");
			Check("частый снос: отказ хоста — повтор, а не тупик",
				RemovalFlow.OnRequestRejected(Request(1), "removal_rate_limited") > 0 && stateField.GetValue(op).ToString() == "WaitingRetry");
			Check("частый снос: повторный отказ ждущего запроса ничего не меняет",
				RemovalFlow.OnRequestRejected(Request(1), "removal_rate_limited") == 0 && ops.Contains(1));
			int retries = 1;
			while (ops.Contains(1) && retries < 50)
			{
				stateField.SetValue(op, Enum.Parse(stateField.FieldType, "AwaitingAnalysis"));
				if (RemovalFlow.OnRequestRejected(Request(1), "removal_rate_limited") > 0) retries++;
			}
			Check("частый снос: повторы конечны, очередь освобождается",
				retries == RemovalFlow.MaxRequestRetries && !RemovalFlow.HasPendingOp);
			long interval = (long)typeof(RemovalFlow).GetField("RetryInterval", Any).GetValue(null);
			Check("частый снос: повторы перекрывают окно хоста в 10 с",
				interval * RemovalFlow.MaxRequestRetries > 10 * System.Diagnostics.Stopwatch.Frequency);

			Add(2, "AwaitingAnalysis");
			Check("другой отказ сразу освобождает очередь сноса",
				RemovalFlow.OnRequestRejected(Request(2), "no_rights_demolish") == 0 && !RemovalFlow.HasPendingOp);
			op = Add(3, "AwaitingOutcome");
			Check("частое подтверждение сноса тоже повторяется",
				RemovalFlow.OnRequestRejected(Request(3, MsgType.RemovalConfirm), "removal_rate_limited") > 0
				&& stateField.GetValue(op).ToString() == "WaitingRetry");
			op = Add(4, "AwaitingDecision");
			Check("открытое окно подтверждения поздний отказ не трогает",
				RemovalFlow.OnRequestRejected(Request(4), "removal_rate_limited") == 0
				&& stateField.GetValue(op).ToString() == "AwaitingDecision");
		}
		finally
		{
			ops.Clear();
		}

		// OnAck вне игры не исполнить (часы и строки Unity) — связь проверяется по исходнику
		string acks = Source("src/VoxelTycoonMP/Core/Pipeline/PendingCommands.cs");
		int onAck = acks.IndexOf("public static void OnAck(", StringComparison.Ordinal);
		int next = acks.IndexOf("public static void OnConfirmed(", StringComparison.Ordinal);
		string body = acks.Substring(onAck, next - onAck);
		Check("отказ хоста доходит до очереди сноса",
			body.Contains("if (IsRemovalRequest(pending.Kind))") && body.Contains("RejectRemovalRequest(removalJson, removalReasonId)")
			&& acks.Contains("RemovalFlow.OnRequestRejected(MpJson.Deserialize<NetMessage>(json), reasonId)"));
	}

	// Чужая лаборатория среди 17 выделенных объектов отменяла весь снос гостя
	private static void CheckForeignTargetIsSkipped()
	{
		static BuildingRefDto[] Refs(params int[] xs) => xs.Select(x => new BuildingRefDto { X = x }).ToArray();
		static string Xs(NetMessage payload) => string.Join(",", payload.Obstacles.Select(o => o.X));

		// null — объекта в мире уже нет: хост и раньше пропускал такие молча
		string[] found = { "own", "foreign", null, "own", "foreign" };
		var skipped = RemovalFlow.ForeignTargets(found, owner => owner == "own");
		Check("смешанный снос: пропускаются только чужие", skipped.SequenceEqual(new[] { 1, 4 }));
		var payload = new NetMessage { Type = MsgType.DemolishConfirmed, Obstacles = Refs(10, 11, 12, 13, 14) };
		RemovalFlow.DropTargets(payload, skipped);
		Check("смешанный снос: своё остаётся в запросе", Xs(payload) == "10,12,13", Xs(payload));
		Check("только чужое: пропускать нечего, хост отказывает как раньше",
			RemovalFlow.ForeignTargets(new[] { "foreign", null }, owner => owner == "own").Count == 0);
		Check("только своё: запрос не меняется", RemovalFlow.ForeignTargets(new[] { "own", "own" }, owner => owner == "own").Count == 0);

		var report = new OperationImpact.RemovalReport();
		report.SkippedTargets.AddRange(skipped);
		Check("номера пропущенных доходят до гостя",
			RemovalFlow.ParseReport(RemovalFlow.SerializeReport(report)).SkippedTargets.SequenceEqual(skipped));
		Check("ответ старого хоста без номеров читается", RemovalFlow.ParseReport("{\"IsForbidden\":false}").SkippedTargets.Count == 0);

		string host = Source("src/VoxelTycoonMP/World/RemovalFlow/RemovalFlow.Host.cs");
		int skip = host.IndexOf("var skipped = SkipForeignTargets(payload, actor);", StringComparison.Ordinal);
		int stored = host.IndexOf("string payloadJson = MpJson.Serialize(payload);", StringComparison.Ordinal);
		int validated = host.IndexOf("OperationImpact.ValidateRemoval(targets, actor)", StringComparison.Ordinal);
		Check("чужое убрано до записи плана, а остаток проверяется целиком", skip > 0 && stored > skip && validated > stored);
		Check("чужое определяет прежнее правило прав", host.Contains("target => OwnershipPolicy.CanModify(actor, target)"));
	}

	private static void CheckRetriesEndInRejection()
	{
		Check("повторы конечны: два ещё есть, после трёх — отказ",
			!PendingCommands.RefreshExhausted(2) && PendingCommands.RefreshExhausted(3));
		Check("кончившиеся повторы закрывают команду отказом с откатом",
			Source("src/VoxelTycoonMP/Core/Pipeline/PendingCommands.cs")
				.Contains("resultCode == NetSession.OpResultCodes.NeedsRefresh && RefreshExhausted(pending.Retries)"));
	}

	// Хост в только что созданном мире жал «Разрешить» 5 раз подряд и получал whitelist_save_failed
	private static void CheckAllowInUnsavedWorld()
	{
		const ulong guest = 76561197960265729;
		MpMeta.ResetRulesToDefaults();
		try
		{
			Check("новый мир закрыт для незнакомых", SessionWhitelist.Enabled && !SessionWhitelist.Contains(guest));
			bool added = SessionWhitelist.Add(guest, "Гость", null, out string error);
			Check("«Разрешить» в ещё не сохранённом мире впускает гостя",
				added && error == null && SessionWhitelist.Contains(guest), error);
			Check("убрать гостя там же тоже можно",
				SessionWhitelist.Remove(guest, null, out _) && !SessionWhitelist.Contains(guest));
			Check("переключатель допуска там же не откатывается",
				SessionWhitelist.SetEnabled(false, null) && !SessionWhitelist.Enabled);
			Check("неверный Steam-ID по-прежнему отклоняется",
				!SessionWhitelist.Add(1, "x", null, out string bad) && bad == "whitelist_bad_id");
		}
		finally
		{
			MpMeta.ResetRulesToDefaults();
		}
		string marked = Source("src/VoxelTycoonMP.Net/Session/MpMeta.cs");
		marked = marked.Substring(marked.IndexOf("public static void MarkSaved(", StringComparison.Ordinal));
		int captured = marked.IndexOf("WhitelistData whitelist = CurrentWhitelist;", StringComparison.Ordinal);
		int loaded = marked.IndexOf("LoadOrCreate(saveFilename)", StringComparison.Ordinal);
		int stored = marked.IndexOf("meta.Whitelist = whitelist;", StringComparison.Ordinal);
		Check("первый сейв мира уносит список из памяти в файл", captured >= 0 && captured < loaded && loaded < stored);
	}

	// Кнопка «Переподключиться» через 5–7 с после Hello: второй оффер посреди скачивания, мир выброшен
	private static void CheckReconnectButtonDoesNotRepeatHello()
	{
		float now = 100f;
		var next = typeof(ReconnectDriver).GetField("_reconnectNextAttemptAt", Any);
		var driver = new ReconnectDriver { Clock = () => now };
		driver.NoteHelloSent();
		next.SetValue(driver, 115f);
		now = 107f;
		driver.RequestNow();
		Check("хост ещё готовит мир: кнопка не шлёт второй запрос входа", (float)next.GetValue(driver) == 115f);
		now = 116f;
		driver.RequestNow();
		Check("хост так и не ответил: кнопка начинает попытку сразу", (float)next.GetValue(driver) == 116f);
		driver.NoteHelloSent();
		next.SetValue(driver, 131f);
		now = 118f;
		driver.OnLinkLost(true, _ => { });
		driver.RequestNow();
		Check("связь оборвалась: кнопка начинает попытку сразу", (float)next.GetValue(driver) == 118f);
	}
}
