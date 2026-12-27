using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Вход в мир (протокол 39): гость ждёт у двери, хост сообщает, что делает, обрыв не конец входа.
internal static class JoinFlowTests
{
	private static int _failed;

	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static
		| BindingFlags.Public | BindingFlags.NonPublic;

	private const ulong Alice = 76561198000000001UL;

	private const ulong Bob = 76561198000000002UL;

	private static void Check(string name, bool ok, string detail = null)
	{
		Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (detail != null ? " :: " + detail : ""));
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

	public static int Run()
	{
		_failed = 0;
		Console.WriteLine("== JOIN FLOW ==");
		CheckMessage();
		CheckDoor();
		CheckHostDoor();
		CheckJoinWatch();
		CheckReconnectDriverWaits();
		CheckGameFiles();
		CheckWorldAfterLoad();
		CheckVersions();
		CheckWorldVersion();
		Console.WriteLine(_failed == 0 ? "JOIN: ALL OK" : $"JOIN: {_failed} FAILED");
		return _failed == 0 ? 0 : 1;
	}

	private static void CheckMessage()
	{
		Check("известие хоста идёт только гостю и мимо очереди входа",
			MessageClassification.DirectionOf(MsgType.JoinStatus) == MsgDirection.ToClient
			&& MessageClassification.IsPumpFlow(MsgType.JoinStatus)
			&& MessageClassification.BypassesReplay(MsgType.JoinStatus)
			&& MessageClassification.LaneOf(MsgType.JoinStatus) == MsgLane.Control);
		Check("известие разбирает и меню, и открытый мир",
			Source("src/VoxelTycoonMP.Net/SaveSync/SaveSync.Pump.cs").Contains("or MsgType.JoinStatus")
			&& Source("src/VoxelTycoonMP/ModEntry/ModEntry.Handlers.cs").Contains("[MsgType.JoinStatus] = HandleCase_SaveTransfer"));
	}

	private static void CheckDoor()
	{
		double now = 100.0;
		var door = new JoinDoor { Clock = () => now };
		Check("незнакомый гость ждёт", door.Hold(7, Alice, Hello("Alice"), JoinPhase.WaitingHost, out int replaced) && replaced == 0
			&& door.IsWaiting(7));
		var due = door.DueStatuses();
		Check("первое известие уходит сразу", due != null && due.Count == 1 && due[0].Key == 7 && due[0].Value == JoinPhase.WaitingHost);
		now += 1.0;
		Check("известия не чаще раза в 3 с", door.DueStatuses() == null);
		now += 2.5;
		Check("и не реже", door.DueStatuses()?.Count == 1);
		Check("новое соединение того же аккаунта занимает место прежнего",
			door.Hold(8, Alice, Hello("Alice"), JoinPhase.WaitingHost, out replaced) && replaced == 7 && !door.IsWaiting(7)
			&& door.WaitingBySteamId(Alice)?.PeerKey == 8);
		now += JoinDoor.HostAnswerLimitSeconds;
		Check("через пять минут без ответа гостя отпускают", door.IsExpired(door.WaitingBySteamId(Alice)));
		door.Hold(8, Alice, Hello("Alice"), JoinPhase.Queue, out _);
		Check("смена причины ожидания начинает срок заново", !door.IsExpired(door.WaitingBySteamId(Alice)));
		door.Hold(8, Alice, Hello("Alice"), JoinPhase.Preparing, out _);
		Check("допущенный больше не ждёт у двери, но известия получает",
			!door.IsWaiting(8) && door.DueStatuses()?.Single().Value == JoinPhase.Preparing);
		now += JoinDoor.PreparingLimitSeconds + 1.0;
		Check("«готовлю мир» не повторяется вечно", door.DueStatuses() == null && door.PhaseOf(8) == null);

		var crowded = new JoinDoor { Clock = () => now };
		for (int i = 0; i < JoinDoor.MaxWaiting; i++)
		{
			crowded.Hold(100 + i, Alice + 10UL + (ulong)i, Hello("g" + i), JoinPhase.WaitingHost, out _);
		}
		Check("мест у двери — ограниченное число",
			!crowded.Hold(200, Bob, Hello("Bob"), JoinPhase.WaitingHost, out _) && crowded.Waiting().Count == JoinDoor.MaxWaiting);
		Check("ушедший освобождает место", crowded.Forget(100)
			&& crowded.Hold(200, Bob, Hello("Bob"), JoinPhase.WaitingHost, out _));
		crowded.NoteDeclined(Bob);
		Check("отклонённый запрос какое-то время не повторяется", crowded.RecentlyDeclined(Bob) && !crowded.RecentlyDeclined(Alice));
		now += JoinDoor.DeclineMemorySeconds;
		Check("потом попроситься можно снова", !crowded.RecentlyDeclined(Bob));
	}

	// Настоящий путь хоста: SaveSync.OnClientJoined и TickDoor с двумя соединениями
	private static void CheckHostDoor()
	{
		var saveSyncField = typeof(ModEntry).GetField("_saveSync", Any);
		object savedSaveSync = saveSyncField.GetValue(null);
		var instanceField = typeof(SaveSync).GetField("_instance", Any);
		object savedInstance = instanceField.GetValue(null);
		var savedNet = ModEntry.Net;
		bool savedHost = SharedState.Get<bool>("VTMP.IsHost");
		bool savedActive = SharedState.Get<bool>("VTMP.IsActive");
		bool savedReplay = MultiplayerState.JoinReplay;
		int savedJoining = MultiplayerState.JoiningPeerKey;
		int[] peers = { 301, 302, 303 };
		var sent = new ConcurrentQueue<(int Peer, MsgType Type, string Reason)>();
		var closed = new ConcurrentQueue<int>();
		try
		{
			ResetHost();
			MpMeta.CurrentWhitelist.Enabled = true;
			var net = new NetSession();
			ModEntry.Net = net;
			SharedState.Set("VTMP.IsHost", true);
			SharedState.Set("VTMP.IsActive", true);
			var sync = new SaveSync(net);
			saveSyncField.SetValue(null, sync);
			double now = 1000.0;
			var door = (JoinDoor)typeof(SaveSync).GetField("_door", Any).GetValue(sync);
			door.Clock = () => now;

			Connect(301, Alice, sent, closed);
			sync.OnSteamAuthenticated(301, Hello("Alice"));
			Check("незнакомый гость не отключён и мира не получил",
				NetSession.HasPeer(301) && sync.IsWaitingAtDoor(301) && !SessionWhitelist.IsAdmitted(301)
				&& HostPeerRegistry.Find(301) == null);
			InvokePrivate(sync, "SendDueJoinStatuses");
			Check("гость знает, что ждёт решения хоста",
				Eventually(() => sent.Any(m => m.Peer == 301 && m.Type == MsgType.JoinStatus && m.Reason == JoinPhase.WaitingHost)));

			now += 1.0;
			sync.TickDoor();
			Check("без ответа хоста ничего не меняется", sync.IsWaitingAtDoor(301) && HostPeerRegistry.Find(301) == null);
			Check("хост разрешил", SessionWhitelist.Add(Alice, "Alice", null, out string addError), addError);
			now += 1.0;
			sync.TickDoor();
			Check("после «Разрешить» гость входит по тому же соединению",
				SessionWhitelist.IsAdmitted(301) && HostPeerRegistry.Find(301) != null && !sync.IsWaitingAtDoor(301));
			InvokePrivate(sync, "SendDueJoinStatuses");
			Check("и узнаёт, что хост готовит мир",
				Eventually(() => sent.Any(m => m.Peer == 301 && m.Type == MsgType.JoinStatus && m.Reason == JoinPhase.Preparing)));

			SessionWhitelist.Add(Bob, "Bob", null, out _);
			Connect(302, Bob, sent, closed);
			sync.OnSteamAuthenticated(302, Hello("Bob"));
			Check("второй гость становится в очередь, а не получает отказ",
				NetSession.HasPeer(302) && sync.IsWaitingAtDoor(302) && HostPeerRegistry.Find(302) == null
				&& door.PhaseOf(302) == JoinPhase.Queue);

			Connect(303, Alice, sent, closed);
			sync.OnSteamAuthenticated(303, Hello("Alice"));
			Check("вернувшийся гость не ждёт самого себя: старое соединение закрыто",
				closed.Contains(301) && !NetSession.HasPeer(301) && SessionWhitelist.IsAdmitted(303)
				&& HostPeerRegistry.Find(303) != null);

			HostPeerRegistry.Remove(301);
			HostPeerRegistry.Remove(303);
			now += 1.0;
			sync.TickDoor();
			Check("очередь дошла — второй гость входит сам", SessionWhitelist.IsAdmitted(302) && !sync.IsWaitingAtDoor(302));

			SessionWhitelist.Remove(Bob, null, out _);
			NetSession.DisconnectPeer(302, "test");
			sync.ForgetJoiner(302);
			HostPeerRegistry.Remove(302);
			Connect(302, Bob, sent, closed);
			sync.OnSteamAuthenticated(302, Hello("Bob"));
			bool waited = sync.IsWaitingAtDoor(302);
			sync.DeclineJoinRequest(Bob);
			Check("«Отклонить» — отказ сразу, с понятной причиной", waited && !sync.IsWaitingAtDoor(302)
				&& Eventually(() => sent.Any(m => m.Peer == 302 && m.Type == MsgType.AdmissionDenied && m.Reason == "host_declined")
					&& !NetSession.HasPeer(302)));
		}
		finally
		{
			foreach (int peer in peers)
			{
				NetSession.DisconnectPeer(peer, "test over");
				SessionWhitelist.ForgetPeer(peer);
			}
			ResetHost();
			saveSyncField.SetValue(null, savedSaveSync);
			instanceField.SetValue(null, savedInstance);
			ModEntry.Net = savedNet;
			SharedState.Set("VTMP.IsHost", savedHost);
			SharedState.Set("VTMP.IsActive", savedActive);
			MultiplayerState.JoinReplay = savedReplay;
			MultiplayerState.JoiningPeerKey = savedJoining;
			MpMeta.ResetRulesToDefaults();
		}
	}

	private static void ResetHost()
	{
		OperationStreams.OnWorldStarted();
		PlayerRegistry.Clear();
		HostPeerRegistry.Clear();
		SteamIdentityRegistry.Clear();
		while (MultiplayerState.MainThreadActions.TryDequeue(out _))
		{
		}
	}

	private static NetMessage Hello(string name)
	{
		return new NetMessage
		{
			Type = MsgType.Hello,
			ProtocolVersion = MpLog.Version,
			BuildId = MpLog.BuildId,
			PlayerIdentityGuid = Guid.NewGuid().ToString("N"),
			JoinNonce = Guid.NewGuid().ToString("N"),
			JoinAttemptId = Guid.NewGuid().ToString("N"),
			PlayerName = name,
			AssemblyHash = VoxelTycoonMP.AntiTamper.OwnHashHexForHello()
		};
	}

	private static void Connect(int peerKey, ulong steamId, ConcurrentQueue<(int, MsgType, string)> sent, ConcurrentQueue<int> closed)
	{
		NetSession.RegisterPeerDelegates(peerKey, new object(), (kind, payload) =>
		{
			if (kind != 1)
			{
				return;
			}
			var message = MpJson.Deserialize<NetMessage>(Encoding.UTF8.GetString(payload));
			sent.Enqueue((peerKey, message.Type, message.Reason));
		}, () => closed.Enqueue(peerKey), null, "join-test-" + peerKey, steamId);
		SteamIdentityRegistry.Bind(peerKey, steamId, Hello("p" + peerKey));
	}

	private static bool Eventually(Func<bool> condition)
	{
		for (int i = 0; i < 300; i++)
		{
			if (condition())
			{
				return true;
			}
			Thread.Sleep(10);
		}
		return false;
	}

	private static object InvokePrivate(object target, string method)
	{
		return target.GetType().GetMethod(method, Any).Invoke(target, null);
	}

	private static JoinWatch.Facts Waiting(double hostSilent, bool link = true, int signals = 0)
	{
		return new JoinWatch.Facts
		{
			State = SessionState.Connecting,
			LinkUp = link,
			HostSignalAge = hostSilent,
			HostSignals = signals
		};
	}

	private static JoinWatch.Facts Receiving(long bytes, double silent = 0.0, bool link = true)
	{
		return new JoinWatch.Facts
		{
			State = SessionState.ReceivingCheckpoint,
			LinkUp = link,
			HostSignalAge = double.PositiveInfinity,
			TransferSilence = silent,
			ReceivedBytes = bytes
		};
	}

	private static void CheckJoinWatch()
	{
		// хост готовит большой мир полторы минуты и всё это время подаёт известия
		var patient = new JoinWatch(0.0);
		bool gaveUp = false;
		for (double t = 0.0; t < 90.0; t += 0.5)
		{
			gaveUp |= patient.Next(Waiting(t % 3.0, signals: (int)(t / 3.0)), t) != JoinWatch.Step.Wait;
		}
		Check("хост готовит мир 90 с и сообщает об этом — гость ждёт", !gaveUp);
		Check("хост замолчал — вход заканчивается с объяснением",
			patient.Next(Waiting(JoinWatch.HostSilenceSeconds), 131.0) == JoinWatch.Step.HostSilent);
		Check("мир пошёл в загрузку — следить больше не за чем",
			patient.Next(new JoinWatch.Facts { State = SessionState.LoadingWorld }, 132.0) == JoinWatch.Step.Done);

		var broken = new JoinWatch(0.0);
		broken.Next(Receiving(0), 0.0);
		broken.Next(Receiving(8000000), 10.0);
		Check("обрыв посреди скачивания — сразу новая попытка",
			broken.Next(Receiving(8000000, link: false), 11.0) == JoinWatch.Step.Reconnect);
		Check("следующая — после паузы, а не каждый шаг",
			broken.Next(Waiting(1.0, link: false), 11.2) == JoinWatch.Step.Wait
			&& broken.Next(Waiting(3.0, link: false), 13.5) == JoinWatch.Step.Reconnect);
		double now = 13.5;
		int attempts = 0;
		JoinWatch.Step step;
		while ((step = broken.Next(Waiting(now - 10.0, link: false), now)) != JoinWatch.Step.GiveUp && now < 1000.0)
		{
			attempts += step == JoinWatch.Step.Reconnect ? 1 : 0;
			now += 0.2;
		}
		Check("две минуты без движения — попытки кончаются", now is > 120.0 and < 140.0 && attempts is > 5 and < 20,
			$"{now:0} с, попыток {attempts}");

		// соединение Steam поднимается и к выключенному хосту: Hello уходит, ответа нет
		var dead = new JoinWatch(0.0);
		dead.Next(Receiving(8000000), 10.0);
		dead.Next(Waiting(0.0, link: false), 11.0);
		Check("после обрыва молчание хоста — повод для новой попытки",
			dead.Next(Waiting(JoinWatch.HostSilenceSeconds), 52.0) == JoinWatch.Step.Reconnect);
		Check("но не бесконечно: свой запрос движением вперёд не считается",
			dead.Next(Waiting(JoinWatch.HostSilenceSeconds), 131.0) == JoinWatch.Step.HostSilent);

		var stalled = new JoinWatch(0.0);
		stalled.Next(Receiving(1000), 1.0);
		Check("медленная передача не перезапускается", stalled.Next(Receiving(1000, 60.0), 61.0) == JoinWatch.Step.Wait);
		Check("вставшая — перезапускается", stalled.Next(Receiving(1000, 75.0), 76.0) == JoinWatch.Step.Reconnect);

		var assembling = new JoinWatch(0.0);
		var all = Receiving(5000, 80.0, link: false);
		all.AllReceived = true;
		Check("мир получен целиком: обрыв связи его распаковке не мешает", assembling.Next(all, 90.0) == JoinWatch.Step.Wait);

		var damaged = new JoinWatch(0.0);
		var failed = Receiving(5000);
		failed.TransferFailed = true;
		var steps = new List<JoinWatch.Step>();
		for (int i = 0; i < 3; i++)
		{
			steps.Add(damaged.Next(failed, i * 30.0));
		}
		Check("мир пришёл повреждённым — ещё две попытки, потом честный отказ",
			steps.SequenceEqual(new[] { JoinWatch.Step.Reconnect, JoinWatch.Step.Reconnect, JoinWatch.Step.GiveUp }));

		string menu = Source("src/VoxelTycoonMP.Patches/Windows/Menu/MainMenuFrame_AddMenuItems_Patch.cs");
		Check("вход из меню ведёт JoinWatch, а не счёт до 20 секунд",
			menu.Contains("WatchJoin(net, attemptId, generation, displayName, reasonTag);") && !menu.Contains("waitSeconds"));
	}

	// Версия игры одна, а файлы биомов разные: раньше такой гость входил и видел другую землю
	private static void CheckGameFiles()
	{
		string root = Path.Combine(Path.GetTempPath(), "vtmp-gamefiles-" + Guid.NewGuid().ToString("N"));
		string Copy(string name, string biome, string newline)
		{
			string dir = Path.Combine(root, name);
			Directory.CreateDirectory(Path.Combine(dir, "biomes", "arctic"));
			Directory.CreateDirectory(Path.Combine(dir, "roads"));
			File.WriteAllText(Path.Combine(dir, "biomes", "arctic", "arctic.biome"), "{" + newline + biome + newline + "}");
			File.WriteAllText(Path.Combine(dir, "roads", "road.road"), "{}");
			return dir;
		}
		try
		{
			string hostDir = Copy("host", "\"Humidity\": 0.062", "\r\n");
			var host = GameFiles.FingerprintsOf(hostDir);
			Check("одинаковые файлы игры совпадают, даже с другими переводами строк",
				host.Count == 2 && GameFiles.Differences(host, GameFiles.FingerprintsOf(Copy("same", "\"Humidity\": 0.062", "\n"))).Count == 0);
			File.WriteAllText(Path.Combine(hostDir, "Thumbs.db"), "x");
			File.WriteAllText(Path.Combine(hostDir, "ru.strings"), "x");
			Check("посторонние файлы, звук и переводы входу не мешают",
				GameFiles.Differences(host, GameFiles.FingerprintsOf(hostDir)).Count == 0);
			var other = GameFiles.FingerprintsOf(Copy("other", "\"Humidity\": 0.062\"", "\n"));
			var different = GameFiles.Differences(host, other);
			Check("другой биом той же версии игры замечен и назван",
				different.SequenceEqual(new[] { "biome" }) && GameFiles.IsLandKind("biome") && !GameFiles.IsLandKind("road"));
			Check("непрочитанные файлы входу не мешают", GameFiles.Differences(host, null).Count == 0
				&& GameFiles.Differences(new Dictionary<string, string>(), other).Count == 0);

			var manifest = ModCompatibility.Serialize("1.0", host.Select(pair => new ModCompatibility.Entry
			{
				Key = GameFiles.KeyPrefix + pair.Key,
				Title = "",
				Fingerprint = pair.Value
			}).ToList());
			var none = new Dictionary<string, ModCompatibility.Entry>();
			var report = ModCompatibility.Compare(manifest, "1.0", none, other);
			Check("сверка манифеста закрывает вход именно из-за файлов игры",
				!report.Ok && report.OnlyGameFiles && report.Missing.Count == 0 && report.GameFiles.Single() == "biome");
			Check("при тех же файлах вход открыт", ModCompatibility.Compare(manifest, "1.0", none, host).Ok);
			var updated = ModCompatibility.Compare(manifest, "2.0", none, other);
			Check("разные версии игры — говорим про версию, а не про файлы", updated.GameDiffers && updated.GameFiles.Count == 0);
		}
		finally
		{
			Directory.Delete(root, true);
		}
		string source = Source("src/VoxelTycoonMP/Mods/ModCompatibility.cs");
		Check("хост кладёт отпечатки в манифест, гость сверяет со своими",
			source.Contains("GameFiles.KeyPrefix + file.Key") && source.Contains("installed, GameFiles.Current())"));
	}

	// Мир загрузился: та же ли это земля и все ли постройки на месте
	private static void CheckWorldAfterLoad()
	{
		int[] Land(int changed, Action<int[], int> change)
		{
			var land = new int[WorldCheck.Points * 3];
			for (int i = 0; i < WorldCheck.Points; i++)
			{
				land[i * 3] = 7;
				land[i * 3 + 1] = i % 20;
				land[i * 3 + 2] = 0x406080;
				if (i < changed)
				{
					change(land, i * 3);
				}
			}
			return land;
		}
		var host = new WorldCheck(Land(0, null), 1000, 5);
		var received = WorldCheck.Parse(host.Serialize());
		Check("тот же мир проходит сверку", received != null && !new WorldCheck(Land(0, null), 1000, 5).CompareWith(received).Any);

		var desert = new WorldCheck(Land(200, (land, at) => land[at] = 8), 1000, 5).CompareWith(received);
		Check("другие биомы: у хоста лес, у гостя пустыня — играть не начинаем",
			desert.Land && desert.MessageKey == "mp_world_differs_land", desert.Details);
		var sand = new WorldCheck(Land(200, (land, at) => land[at + 2] = 0x40A0C0), 1000, 5).CompareWith(received);
		var hills = new WorldCheck(Land(200, (land, at) => land[at + 1] += 5), 1000, 5).CompareWith(received);
		Check("те же биомы, но другой цвет или рельеф — тоже замечены", sand.Land && hills.Land);
		var rounding = new WorldCheck(Land(WorldCheck.Points, (land, at) =>
		{
			land[at + 1]++;
			land[at + 2] += 0x010101;
		}), 1000, 5).CompareWith(received);
		var border = new WorldCheck(Land(20, (land, at) => land[at] = 8), 1000, 5).CompareWith(received);
		Check("погрешность расчёта на другой машине за другой мир не считается", !rounding.Any && !border.Any);

		var half = new WorldCheck(Land(0, null), 500, 1).CompareWith(received);
		Check("мир загрузился без половины построек — играть не начинаем",
			half.Buildings && !half.Land && half.MessageKey == "mp_world_differs_buildings");
		Check("единичные отличия построек оставлены обычной сверке", !new WorldCheck(Land(0, null), 990, 1).CompareWith(received).Any);
		Check("снимка нет или он чужого вида — вход не закрывается",
			WorldCheck.Parse(null) == null && WorldCheck.Parse("") == null && WorldCheck.Parse("AAAA") == null && WorldCheck.Parse("не base64") == null);

		MultiplayerState.HostWorldCheck = null;
		var same = typeof(ModEntry).GetMethod("SameWorldAsHost", Any);
		object entry = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ModEntry));
		Check("хост без снимка — гость входит как раньше", (bool)same.Invoke(entry, null));

		string source = Source("src/VoxelTycoonMP/ModEntry/ModEntry.Lifecycle.cs");
		int check = source.IndexOf("sameWorld = SameWorldAsHost()", StringComparison.Ordinal);
		int ready = source.IndexOf("AnnounceClientReady();", StringComparison.Ordinal);
		Check("гость сообщает о готовности только после сверки",
			check > 0 && ready > check && source.Substring(check, ready - check).Contains("if (sameWorld)")
				&& source.Contains("StartupStep(\"client ready announce\", AnnounceReadyInSameWorld);"));
		int reload = source.IndexOf("_saveSync?.ForgetPieces();", StringComparison.Ordinal);
		int freeze = source.IndexOf("MultiplayerState.ClientFrozen = true;", check, StringComparison.Ordinal);
		int stop = source.IndexOf("_reconnect.Stop();", Math.Max(reload, 0), StringComparison.Ordinal);
		int start = source.IndexOf("_reconnect.Start();", Math.Max(reload, 0), StringComparison.Ordinal);
		Check("пока мир качается заново, прежний стоит и команд не шлёт", freeze > 0 && freeze < reload && stop > reload && start > stop);
		Check("второй раз подряд мир заново не качается",
			source.Contains("bool again = !MultiplayerState.WorldDownloadedAgain;") && source.Contains("MultiplayerState.WorldDownloadedAgain = again;"));
	}

	// Обе стороны видят обе пары версий и что обновлять
	private static void CheckVersions()
	{
		var host = new SideVersions("0.90.0.0", "v212+aaaaaaaa");
		Check("одинаковые версии входу не мешают", host.Matches(new SideVersions("0.90.0.0", "v212+aaaaaaaa")));
		var oldGame = new SideVersions("0.89.0.26", "v212+aaaaaaaa");
		Check("другая версия игры при том же моде — отказ и совет обновить игру",
			!host.Matches(oldGame) && host.AdviceKey(oldGame) == "mp_versions_fix_game" && oldGame.OlderThan(host) && !host.OlderThan(oldGame));
		var oldMod = new SideVersions("", "v211+bbbbbbbb");
		Check("старый мод не сообщает версию игры, но сам назван и совет верный",
			!host.Matches(oldMod) && oldMod.Mod == "v211" && host.AdviceKey(oldMod) == "mp_versions_fix_mod" && oldMod.OlderThan(host));
		var oldBoth = new SideVersions("0.89.0.26", "v207.1+cccccccc");
		Check("отличаются и игра, и мод", host.AdviceKey(oldBoth) == "mp_versions_fix_both" && oldBoth.OlderThan(host));
		var otherBuild = new SideVersions("0.90.0.0", "v212+dddddddd");
		Check("та же версия мода из другой сборки", !host.Matches(otherBuild)
			&& host.AdviceKey(otherBuild) == "mp_versions_fix_build" && !otherBuild.OlderThan(host) && !host.OlderThan(otherBuild));
		Check("версии сравниваются числами, а не буквами", SideVersions.CompareNumbers("0.90.0.9", "0.90.0.10") < 0
			&& SideVersions.CompareNumbers("v207.1", "v211") < 0 && SideVersions.CompareNumbers("0.90", "0.90.0.0") == 0
			&& SideVersions.CompareNumbers(null, "") == 0);

		foreach (string file in new[]
		{
			"src/VoxelTycoonMP/Core/Session/ReconnectDriver.cs",
			"src/VoxelTycoonMP.Patches/Windows/Menu/MainMenuFrame_AddMenuItems_Patch.cs",
			"src/VoxelTycoonMP.Net/NetSession/NetSession.Peers.cs",
			"src/VoxelTycoonMP.Net/SaveSync/SaveSync.Door.cs",
			"src/VoxelTycoonMP.Net/SaveSync/SaveSync.Pump.cs"
		})
		{
			Check($"версия игры отправляется: {Path.GetFileName(file)}", Source(file).Contains("GameVersion = ModCompatibility.GameVersion()"));
		}
		string pump = Source("src/VoxelTycoonMP.Net/SaveSync/SaveSync.Pump.cs");
		Check("хост сверяет версии раньше билета Steam и списка допуска",
			pump.IndexOf("!own.Matches(guest)", StringComparison.Ordinal) is > 0 and var at
				&& pump.IndexOf("SteamAuth.Begin(peerKey", StringComparison.Ordinal) > at);
	}

	// Мир начинали на другой версии игры: предупреждение один раз окном, дальше напоминание
	private static void CheckWorldVersion()
	{
		const string old = "0.89.0.26";
		const string now = "0.90.0.0";
		WorldVersion.Begin(newWorld: true, savedGame: null, currentGame: now);
		Check("новый мир: предупреждать не о чем", WorldVersion.TakeFirstOpening(now) == null && !WorldVersion.FromOtherGame(now));

		WorldVersion.Begin(newWorld: false, savedGame: old, currentGame: now);
		WorldVersion.FromSave(null);
		Check("старый мир без записи мода: версия взята из самого сейва",
			WorldVersion.FromOtherGame(now) && WorldVersion.TakeFirstOpening(now) == old);
		Check("окно показывается один раз", WorldVersion.TakeFirstOpening(now) == null);

		// мир пересохранён на новой версии: игра помнит только её, старую помнит мод
		string kept = WorldVersion.ToSave();
		WorldVersion.Begin(newWorld: false, savedGame: now, currentGame: now);
		WorldVersion.FromSave(kept);
		Check("после пересохранения окна нет, а напоминание остаётся",
			WorldVersion.TakeFirstOpening(now) == null && WorldVersion.FromOtherGame(now) && WorldVersion.OriginGame == old);
		WorldVersion.FromSave("{не json");
		Check("испорченная запись прежнюю версию не стирает", WorldVersion.OriginGame == old);

		MultiplayerState.WorldInstanceId = "versionworld00000000000000000000";
		using var stream = new MemoryStream();
		var writer = new VoxelTycoon.Serialization.StateBinaryWriter(stream, leaveOpen: true);
		WorldExtension.Write(writer);
		writer.WriteInt(0xBEEF);
		stream.Position = 0;
		WorldVersion.Begin(newWorld: false, savedGame: now, currentGame: now);
		var reader = new VoxelTycoon.Serialization.StateBinaryReader(stream, leaveOpen: true);
		WorldExtension.Read(reader);
		Check("версия мира переживает запись и чтение сейва, соседние данные на месте",
			WorldVersion.OriginGame == old && WorldExtension.Pending.HasData && reader.ReadInt() == 0xBEEF);
		WorldExtension.ResetPending();
		Check("формат данных мода в сейве прежний: старый мод их прочитает",
			Source("src/VoxelTycoonMP/World/WorldExtension.cs").Contains("private const int SchemaVersion = 6;"));
	}

	// Переподключение из открытого мира: пока хост сообщает о себе, запрос входа не повторяется
	private static void CheckReconnectDriverWaits()
	{
		float now = 100f;
		double signal = double.PositiveInfinity;
		var next = typeof(ReconnectDriver).GetField("_reconnectNextAttemptAt", Any);
		var awaiting = typeof(ReconnectDriver).GetMethod("AwaitingOffer", Any);
		var driver = new ReconnectDriver { Clock = () => now, HostSignalAge = () => signal };
		bool Waits() => (bool)awaiting.Invoke(driver, new object[] { now });
		driver.NoteHelloSent();
		now = 114f;
		bool early = Waits();
		now = 116f;
		Check("без известий хоста запрос повторяется через 15 с", early && !Waits());
		signal = 2.0;
		now = 180f;
		Check("хост ещё готовит мир — повторять нечего", Waits());
		next.SetValue(driver, 100f);
		driver.RequestNow();
		Check("и кнопка вход не перезапускает", (float)next.GetValue(driver) == 100f);
		signal = 16.0;
		Check("хост замолчал — снова повтор", !Waits());

		string source = Source("src/VoxelTycoonMP/Core/Session/ReconnectDriver.cs");
		Check("предел в две минуты считается от последнего движения",
			source.Contains("now - _advancedAt >= DeadlineSeconds") && source.Contains("now < _reconnectNextAttemptAt || AwaitingOffer(now)"));
	}
}
