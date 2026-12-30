using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tools.Builder;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoon.Tracks.Tasks;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace PatchTest;

// Аудит v205: fix/vt205-misc — VT205-13/15/17/24/25.
// Детерминированные поведенческие проверки чистых частей + source-контракты
// для путей, требующих Unity-мир (ApplyExtra, host-конвейер).
internal static class MiscV205FixesTests
{
    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- misc v205 fixes (13/15/17/24/25) --");
        try
        {
            CheckWorldScopedMetaReset();
            CheckExtraRefValidation();
            CheckWorldSeqSanitized();
            CheckPlannedVersionsBumped();
            CheckBoundedNames();
            CheckGuestDraftsAndStopOrders();
            CheckLostStops();
            CheckNewRouteNumber();
            CheckOpenEditorDrafts();
            CheckReplayKeepsVehicleNumbers();
            CheckHostRestartIsNotDuplicate();
            CheckWagonCargoPairs();
            CheckToolRemovalKeepsNeighbours();
            CheckBeltRemovalWaitsForHost();
            CheckLargestStationFits();
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  misc v205 fixes suite crashed: " + ex);
            return 1;
        }
        finally
        {
            MpOpContext.SetPlannedTouched(null);
            MpOpContext.EndOp();
            ObjectVersions.Clear();
            MpMeta.ResetRulesToDefaults();
        }
    }

    // Черновик машины в окне покупки гостя не занимает номер, который хост выдаст следующей покупке;
    // каждый способ изменить задания остановки помечает расписание для отправки
    private static void CheckGuestDraftsAndStopOrders()
    {
        Check("черновики гостя: свой диапазон номеров",
            VehicleDrafts.GuestId(1) > 1000000000 && VehicleDrafts.GuestId(1) != VehicleDrafts.GuestId(2) && VehicleDrafts.GuestId(int.MaxValue) > 0);
        foreach (string patch in new[]
        {
            "VehicleStationTask_AddSubTask_Patch", "VehicleStationTask_MoveSubTask_Patch", "VehicleStationTask_RemoveSubTask_Patch",
            "VehicleStationDestination_Read_Patch", "VehicleDepotDestination_Read_Patch"
        })
        {
            Check($"остановки маршрута: {patch} подключён", Array.Exists(ModEntry.PatchClasses, type => type.Name == patch));
        }
    }

    // Остановка на снесённой станции идёт в сообщении одним местом, без ассета; живая станция за неё не принимается
    private static void CheckLostStops()
    {
        Check("снесённая станция: ссылка без ассета узнаётся", LostStops.Is(new RouteTaskDto { Building = new BuildingRefDto { X = 5, Y = 2, Z = 7 } }));
        Check("снесённая станция: живая и пустая ссылки за неё не принимаются",
            !LostStops.Is(new RouteTaskDto { Building = new BuildingRefDto { AssetId = -107301227 } }) && !LostStops.Is(new RouteTaskDto()) && !LostStops.Is(null));
    }

    // Хост продал последнюю машину маршрута, гость сохраняет свой новый: у хоста под тем же номером остался пустой
    private static void CheckNewRouteNumber()
    {
        VehicleRoute Route(params Vehicle[] vehicles)
        {
            var route = (VehicleRoute)RuntimeHelpers.GetUninitializedObject(typeof(VehicleRoute));
            EconRegionLabTests.SetInstanceField(typeof(VehicleRoute).GetField("_vehicles", BindingFlags.Instance | BindingFlags.NonPublic), route, new List<Vehicle>(vehicles));
            return route;
        }
        var train = (Train)RuntimeHelpers.GetUninitializedObject(typeof(Train));
        var created = new RouteDto { Id = 5, ClientCreated = true };
        Check("новый маршрут гостя: номер пустого маршрута хоста занят", RouteEditSync.IsNumberTaken(created, Route(), train));
        Check("новый маршрут гостя: свободный номер свободен", !RouteEditSync.IsNumberTaken(created, null, train));
        Check("новый маршрут гостя: повторная правка попадает в тот же маршрут", !RouteEditSync.IsNumberTaken(created, Route(train), train));
        Check("маршрут хоста: гость может посадить в пустой свою машину", !RouteEditSync.IsNumberTaken(new RouteDto { Id = 5 }, Route(), train));
    }

    // Машина в открытом окне гостя — черновик: груз ей меняют на месте, а сверка парка её не удаляет.
    // У черновика правки время покупки настоящее, поэтому узнаётся он только по номеру
    private static void CheckOpenEditorDrafts()
    {
        Check("черновик гостя: узнаётся по номеру", VehicleDrafts.IsGuestDraft(VehicleDrafts.GuestId(41)));
        Check("черновик гостя: машина хоста за него не принимается", !VehicleDrafts.IsGuestDraft(41) && !VehicleDrafts.IsGuestDraft(0));
        string root = FindRoot();
        string client = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "VehicleSync", "VehicleSync.Client.cs"));
        Check("черновик гостя: сверка парка его пропускает", client.Contains("VehicleDrafts.IsGuestDraft(localVehicle.Id) || hostIdSet.Contains"));
        string depot = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Patches", "Vehicles", "VehicleDepot_AddVehicle_Patch.cs"));
        Check("журнал хоста: заезд купленной машины в депо не записан покупкой", depot.Contains("vehicle.Units.Count > 0 && !vehicle.IsBought"));
    }

    // Машину, купленную после сохранения, остальной журнал знает по номеру хоста. Гость присылает номер черновика,
    // а окна покупки занимают номера, которых в журнале нет, — при восстановлении маршруты доставались чужим машинам
    private static void CheckReplayKeepsVehicleNumbers()
    {
        var purchase = new NetMessage { Type = MsgType.VehiclePurchaseIntent, Vehicle = new VehicleDto { Id = VehicleDrafts.GuestId(7), Name = "Train" } };
        string received = MpJson.Serialize(purchase);
        purchase.Vehicle.Id = 36;
        var restored = MpJson.Deserialize<NetMessage>(OpJournal.TextOf(purchase, received));
        Check("журнал хоста: у покупки гостя записан номер, который дал хост", restored.Vehicle.Id == 36 && restored.Vehicle.Name == "Train");
        Check("журнал хоста: остальные команды записаны как пришли", OpJournal.TextOf(new NetMessage { Type = MsgType.VehicleEditIntent }, received) == received);
        string root = FindRoot();
        Check("восстановление: машина получает записанный номер", File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Vehicles.cs"))
            .Contains("? VehicleSync.CreateWithId(depot, msg.Vehicle.Id)"));
    }

    // Хост после вылета нумерует постройки и сносы с начала. Гость, вернувшийся сам, помнил номера прошлой партии
    // и молча пропускал первые операции хоста
    private static void CheckHostRestartIsNotDuplicate()
    {
        string root = FindRoot();
        string lifecycle = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Lifecycle.cs"));
        string shutdown = lifecycle.Substring(lifecycle.IndexOf("private static void ShutdownStaticSubsystems", StringComparison.Ordinal));
        Check("возврат к поднятому хосту: номера построек и сносов забыты вместе с миром",
            shutdown.Contains("ShutdownStep(TrackSync.ResetSessionState);") && shutdown.Contains("ShutdownStep(DemolitionSync.ResetSessionState);"));
        var applied = (HashSet<long>)typeof(TrackSync).GetField("_appliedTrackOps", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        applied.Add(1);
        TrackSync.ResetSessionState();
        Check("возврат к поднятому хосту: первая постройка не считается повтором", !applied.Contains(1));
    }

    // Гость в своей компании не мог снести ленту: игра снимала её с учёта раньше, чем мод останавливал снос
    private static void CheckBeltRemovalWaitsForHost()
    {
        var known = new[] { "Conveyor", "Road", "Track" };
        var own = typeof(Building).Assembly.GetTypes().Where(type => type.IsSubclassOf(typeof(Building))
            && type.GetMethod("Remove", BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(bool) }, null) != null);
        string unknown = string.Join(",", own.Select(type => type.Name).Where(name => Array.IndexOf(known, name) < 0));
        Check($"снос: нет новых построек, которые что-то делают до общего сноса ({unknown})", unknown == "");
        Check("снос ленты ждёт хоста до снятия с учёта", Array.IndexOf(ModEntry.PatchClasses, typeof(Conveyor_Remove_Patch)) >= 0);
    }

    // Гость в своей компании перекладывал ленту: хост при попутном сносе сам менял соседей, и стык рвался
    private static void CheckToolRemovalKeepsNeighbours()
    {
        object PlanId(int player, long counter) => typeof(RemovalFlow).GetMethod("PlanOperationId", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { player, counter });
        Check("снос по плану хоста: соседей меняет хост", RemovalFlow.IsPlanOperation((long)PlanId(3, 1)) && RemovalFlow.IsPlanOperation((long)PlanId(1, uint.MaxValue)));
        Check("попутный снос инструмента стройки: соседей хост не трогает", !RemovalFlow.IsPlanOperation((3L << 40) | 1) && !RemovalFlow.IsPlanOperation((200L << 40) | 5000000));
        Check("номер сноса по плану принадлежит своему игроку", (long)PlanId(3, 7) >> 40 == 3);
        string apply = File.ReadAllText(Path.Combine(FindRoot(), "src", "VoxelTycoonMP", "World", "DemolitionSync.cs"));
        Check("хост спрашивает, чей это снос, до замены соседей", apply.Contains("RemovalFlow.IsPlanOperation(msg.OperationId))"));
    }

    // Гость сменил груз пятому вагону на такой, какой уже везёт последний: хост менял груз не тому вагону
    private static void CheckWagonCargoPairs()
    {
        int[] Pairs(string was, string now) => ConsistPairs.InOrder(was.Length, now.Length, (j, i) => (was[j] == 'E') == (now[i] == 'E'), (j, i) => was[j] == now[i]);
        string Text(int[] pairs) => string.Join(",", pairs);
        Check("груз вагона: меняется у того вагона, который выбрал гость", Text(Pairs("EAAAAABAC", "EAAACABAC")) == "0,1,2,3,4,5,6,7,8");
        Check("груз вагона: после снятия среднего вагона остальные при своём грузе", Text(Pairs("EABC", "EAC")) == "0,1,3");
        Check("груз вагона: новый вагон встаёт на своё место", Text(Pairs("EAC", "EABC")) == "0,1,-1,2");
        Check("груз вагона: снятый и добавленный вагон не путает порядок", Text(Pairs("EAE", "AEA")) == "1,2,-1");
        Check("груз вагона: пустой и новый составы", Pairs("", "EA").All(p => p == -1) && Pairs("EA", "").Length == 0);
    }

    // Станция игры — до 8 путей по 50 клеток с торцами: гость должен мочь её поставить, а раздутую заявку хост отклоняет
    private static void CheckLargestStationFits()
    {
        NetMessage Station(int tracks) => new() { Type = MsgType.BuildIntent, Extra = new BuildingExtraDto { EmbeddedTracks = new TrackSegmentDto[tracks], RemovedEmbeddedTracks = new TrackSegmentDto[tracks] } };
        Check("станция: самая большая в игре проходит", !ModEntry.BuildIntentPayloadOverCap(Station(8 * 52)));
        Check("станция: раздутый список рельсов отклоняется", ModEntry.BuildIntentPayloadOverCap(Station(5000)));
    }

    private static void CheckWorldScopedMetaReset()
    {
        MpMeta.CurrentWhitelist.Enabled = false;
        MpMeta.CurrentWhitelist.Entries.Add(new MpMeta.WhitelistEntry
        {
            SteamId = 76561198000000017UL,
            Name = "OldWorldFriend"
        });
        MpMeta.CurrentAuthorship.Entries.Add(new MpMeta.AuthorshipEntry
        {
            ObjectKey = "1@1,1,1",
            AuthorGuid = "old-guid",
            AtUtcTicks = 1
        });
        MpMeta.CurrentIdentities.Entries.Add(new MpMeta.IdentityEntry
        {
            Guid = "old-guid",
            SteamId = 76561198000000017UL,
            Name = "OldWorldFriend"
        });
        MpMeta.CurrentChronicleEvents.Add("old-chronicle");
        MpMeta.Current.AutosaveMinutes = 77;

        MpMeta.ResetRulesToDefaults();

        Check("VT205-13: new world resets whitelist Enabled=true",
            MpMeta.CurrentWhitelist != null && MpMeta.CurrentWhitelist.Enabled);
        Check("VT205-13: new world resets whitelist entries to zero",
            SessionWhitelist.Count == 0 && SessionWhitelist.Snapshot().Count == 0);
        Check("VT205-13: new world resets authorship/identities/chronicle/policies/rules",
            MpMeta.CurrentAuthorship.Entries.Count == 0
            && MpMeta.CurrentIdentities.Entries.Count == 0
            && MpMeta.CurrentChronicleEvents.Count == 0
            && string.IsNullOrEmpty(MpMeta.CurrentReplacementPoliciesJson)
            && MpMeta.Current.AutosaveMinutes == 10);

        string root = FindRoot();
        string lifecycle = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Lifecycle.cs"));
        string settings = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Ui", "Windows", "MpSettingsWindow.cs"));
        string meta = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "Session", "MpMeta.cs"));
        Check("VT205-13: new-world branch calls the world-scoped reset",
            lifecycle.Contains("MpMeta.ResetRulesToDefaults();"));
        Check("VT205-13: reset covers whitelist/authorship/identities/chronicle/cache",
            meta.Contains("CurrentWhitelist = new WhitelistData();")
            && meta.Contains("CurrentAuthorship = new AuthorshipData();")
            && meta.Contains("CurrentIdentities = new IdentitiesData();")
            && meta.Contains("CurrentChronicleEvents = new List<string>();")
            && meta.Contains("_cache = null;"));
        Check("VT205-13: settings no longer LoadOrCreate(resumeSlot) as a side effect",
            !settings.Contains("MpMeta.LoadOrCreate(resumeSlot)")
            && settings.Contains("AddRulesBar(root, MpMeta.Current)"));
    }

    private static void CheckExtraRefValidation()
    {
        var roadRecipe = new RoadStationRecipe
        {
            Roads = new[]
            {
                new RoadStationRecipe.RoadStationRecipeRoad { TrackIndex = 0 },
                new RoadStationRecipe.RoadStationRecipeRoad { TrackIndex = 0 },
                new RoadStationRecipe.RoadStationRecipeRoad { TrackIndex = 1 },
                new RoadStationRecipe.RoadStationRecipeRoad { TrackIndex = null }
            }
        };
        Check("VT205-15: road station expected platform count = distinct TrackIndex",
            BuildingExtraSync.ExpectedPlatformCount(roadRecipe) == 2);
        var emptyRecipe = new BuildingRecipe();
        Check("VT205-15: unknown recipe does not invent a platform count",
            BuildingExtraSync.ExpectedPlatformCount(emptyRecipe) == -1);

        string root = FindRoot();
        string validation = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "BuildingExtraSync",
            "BuildingExtraSync.ExtraValidation.cs"));
        string buildApply = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.BuildApply.cs"));
        Check("VT205-15: Extra refs ownership-checked via OwnershipPolicy.CanModify",
            validation.Contains("OwnershipPolicy.CanModify(ctx.Actor, existingTrack)"));
        Check("VT205-15: parented (embedded) track refs are rejected",
            validation.Contains("existingTrack.Parent != null"));
        Check("VT205-15: track kind checked (rail/road/conveyor)",
            validation.Contains("ExtraTrackMatchesKind")
            && validation.Contains("TrackKind.Rail => track is Rail")
            && validation.Contains("TrackKind.Road => track is Road")
            && validation.Contains("TrackKind.Conveyor => track is Conveyor"));
        Check("VT205-15: all Extra connection families validated",
            validation.Contains("extra.DepotSpawn")
            && validation.Contains("extra.DepotDespawn")
            && validation.Contains("extra.StationPlatforms")
            && validation.Contains("platform.Stop1")
            && validation.Contains("platform.Stop2")
            && validation.Contains("platform.Tracks")
            && validation.Contains("extra.ConveyorSpawnConnections"));
        Check("VT205-15: platform count/16/64 caps and recipe membership enforced",
            validation.Contains("platforms.Length != expectedPlatforms")
            && validation.Contains("platforms.Length > 16")
            && validation.Contains("platform.Tracks.Length > 64")
            && validation.Contains("RecipeEmbeddedKeys = recipeTracks ?? new HashSet<string>()")
            && validation.Contains("platformTrackKeys.Contains(TrackRefKey(stop))"));
        Check("VT205-15: host validates BEFORE ApplyExtra and rejects",
            buildApply.Contains("BuildingExtraSync.ValidateRequestedExtra(msg, newBuilding, buildRecipe, out extraProblem)")
            && buildApply.IndexOf("ValidateRequestedExtra", StringComparison.Ordinal)
                < buildApply.IndexOf("if (!ApplyExtra(msg, newBuilding, out var recipeTracks))", StringComparison.Ordinal)
            && buildApply.Contains("MpOpContext.Reject(extraProblem ?? \"apply_error\");"));
    }

    private static void CheckWorldSeqSanitized()
    {
        var msg = new NetMessage
        {
            Type = MsgType.TrackBuildConfirmed,
            OpSeq = 7,
            JoinNonce = "nonce",
            ActorPlayerId = 3,
            WorldSeq = long.MaxValue
        };
        MpOpContext.ClearClientWorldSeq(msg);
        Check("VT205-17: client WorldSeq long.MaxValue is cleared",
            msg.WorldSeq == 0 && msg.OpSeq == 7 && msg.JoinNonce == "nonce" && msg.ActorPlayerId == 3);
        var negative = new NetMessage { WorldSeq = -5 };
        MpOpContext.ClearClientWorldSeq(negative);
        Check("VT205-17: negative WorldSeq also cleared", negative.WorldSeq == 0);

        string root = FindRoot();
        string send = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "NetSession", "NetSession.Send.cs"));
        string update = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs"));
        string track = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "TrackSync", "TrackSync.cs"));
        Check("VT205-17: WrapCommand clears client WorldSeq before serializing",
            send.Contains("MpOpContext.ClearClientWorldSeq(message);"));
        Check("VT205-17: BeginHostOperation clears untrusted WorldSeq",
            update.Contains("MpOpContext.ClearClientWorldSeq(netMessage);"));
        Check("VT205-17: live host TrackSync.Apply clears before broadcast (incl. removal payload)",
            track.Contains("if (IsLiveHost && !ModEntry.ReplayingJournal && msg != null)")
            && track.Contains("MpOpContext.ClearClientWorldSeq(msg);"));
        Check("VT205-17: EndOpBuffer still restamps the host-assigned seq",
            File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP.Net", "NetSession", "NetSession.Outbox.cs"))
                .Contains("message.WorldSeq = worldSeq;"));
    }

    private static void CheckPlannedVersionsBumped()
    {
        ObjectVersions.Clear();
        MpOpContext.EndOp();
        MpOpContext.SetPlannedTouched(new[] { "Z:1,2", "S:7", "C:7" });
        Check("VT205-24: planned keys start with empty actual set",
            MpOpContext.ActualTouched.Count == 0);
        MpOpContext.NotePlannedTouchedAsActual();
        Check("VT205-24: applied planned keys become actual without PartialApply",
            MpOpContext.ActualTouched.Contains("Z:1,2")
            && MpOpContext.ActualTouched.Contains("S:7")
            && MpOpContext.ActualTouched.Contains("C:7")
            && !MpOpContext.PartialApply);
        ObjectVersions.BumpAll(MpOpContext.ActualTouched);
        Check("VT205-24: ObjectVersions.Get grows for planned zone/vehicle keys",
            ObjectVersions.Get("Z:1,2") == 1UL
            && ObjectVersions.Get("S:7") == 1UL
            && ObjectVersions.Get("C:7") == 1UL);

        string root = FindRoot();
        string update = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Update.cs"));
        string deps = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Dependencies.cs"));
        string ctx = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Core", "Pipeline", "MpOpContext.cs"));
        Check("VT205-24: CompleteHostOperation bumps planned keys on Applied",
            update.Contains("MpOpContext.NotePlannedTouchedAsActual();")
            && update.IndexOf("NotePlannedTouchedAsActual", StringComparison.Ordinal)
                < update.IndexOf("ObjectVersions.BumpAll(MpOpContext.ActualTouched, netMessage.JoinNonce);", StringComparison.Ordinal));
        Check("VT205-24: deferred retry path also bumps planned keys",
            deps.Contains("MpOpContext.NotePlannedTouchedAsActual();"));
        Check("VT205-24: helper only adds planned keys (never PartialApply)",
            ctx.Contains("NotePlannedTouchedAsActual")
            && ctx.Contains("foreach (string key in _plannedTouched)"));
    }

    private static void CheckBoundedNames()
    {
        Check("VT205-25: overlong raw name is rejected (513 chars)",
            !NetText.TryCleanName(new string('x', 513), out string rejected)
            && rejected.Length <= NetText.MaxNameLength);
        Check("VT205-25: 200-char name is bounded to MaxNameLength",
            NetText.TryCleanName(new string('y', 200), out string bounded)
            && bounded.Length == NetText.MaxNameLength);
        Check("VT205-25: control characters are removed and whitespace trimmed",
            NetText.TryCleanName("  ab\ncd\tef  ", out string sanitized)
            && sanitized == "ab cd ef");

        string root = FindRoot();
        string buildApply = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.BuildApply.cs"));
        string validation = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "World", "BuildingExtraSync",
            "BuildingExtraSync.ExtraValidation.cs"));
        string routeEdit = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "Routes", "RouteEditSync.cs"));
        string routeSync = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "Routes", "RouteSync.cs"));
        string vehicles = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "ModEntry", "ModEntry.Vehicles.cs"));
        string vehicleClient = File.ReadAllText(Path.Combine(root, "src", "VoxelTycoonMP", "Vehicles", "VehicleSync",
            "VehicleSync.Client.cs"));
        Check("VT205-25: BuildIntent LocationName validated + cleaned on host",
            validation.Contains("NetText.TryCleanName(extra.LocationName, out _)")
            && buildApply.Contains("msg.Extra.LocationName = NetText.CleanName(msg.Extra.LocationName);"));
        Check("VT205-25: RouteEditIntent.Route.Name validated + cleaned on host",
            routeEdit.Contains("NetText.TryCleanName(dto.Name, out var cleanRouteName)")
            && routeEdit.Contains("MpOpContext.Reject(\"rename_too_long\");"));
        Check("VT205-25: vehicle intent names validated + cleaned on host",
            vehicles.Contains("private static bool ValidateAndCleanVehicleName(NetMessage msg)")
            && vehicles.Contains("NetText.TryCleanName(name, out string clean)")
            && Count(vehicles, "ValidateAndCleanVehicleName(msg)") >= 2);
        Check("VT205-25: host->client snapshots bounded as defense in depth",
            routeSync.Contains("dto.Name = NetText.CleanName(dto.Name);")
            && vehicleClient.Contains("string name = NetText.CleanName(dto.Name ?? string.Empty);"));
    }

    private static int Count(string text, string value)
    {
        int count = 0, at = 0;
        while ((at = text.IndexOf(value, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += value.Length;
        }
        return count;
    }

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd"))) return folder;
            folder = Directory.GetParent(folder)?.FullName;
        }
        throw new InvalidOperationException("repo root not found");
    }
}
