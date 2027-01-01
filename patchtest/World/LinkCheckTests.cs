using System;
using System.Collections.Generic;
using System.Linq;
using VoxelTycoonMP;
using VoxelTycoonMP.Net;

namespace PatchTest;

// Сверка светофоров, проводов, владельцев и маршрутов: отпечатки, подтверждения, очередь участков, разбор
// предметов и модель гостя, который теряет часть изменений.
internal static class LinkCheckTests
{
    private static int _failed;

    public static int Run()
    {
        _failed = 0;
        Digests();
        Confirmations();
        PartOrder();
        Items();
        Owners();
        Terrain();
        UnreadTerrain();
        Resend();
        Routes();
        Messages();
        LostChanges();
        CauseGoesAway();
        OldTriesAreDropped();
        Console.WriteLine(_failed == 0 ? "LINK-CHECK: ALL OK" : $"LINK-CHECK: {_failed} FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Digests()
    {
        var straight = DigestOf((1, 10), (1, 20), (2, 30));
        var shuffled = DigestOf((2, 30), (1, 20), (1, 10));
        Check("digest: порядок обхода не важен", straight.Matches(MessageOf(shuffled)) && straight.Count == 3);
        Check("digest: повтор ключа не гасит сам себя", !DigestOf((1, 10), (1, 10)).Matches(MessageOf(DigestOf((1, 20), (1, 20)))));
        Check("digest: одинаковые участки не расходятся", straight.DifferingFrom(MessageOf(shuffled), false).Count == 0);
        var other = DigestOf((1, 10), (1, 21), (3, 40));
        Check("digest: расходятся изменённый, пропавший и новый участки",
            straight.DifferingFrom(MessageOf(other), false).SequenceEqual(new[] { 1, 2, 3 }));
        Check("digest: только общие участки — без пропавших машин",
            straight.DifferingFrom(MessageOf(other), true).SequenceEqual(new[] { 1 }));
        // у ключа сверки построек эти два места неотличимы
        ulong place = HashAt(10, 5, 7);
        Check("digest: соседние места не слипаются", place != HashAt(10, 4, 38) && place != HashAt(9, 5, 968) && place == HashAt(10, 5, 7));
    }

    private static void Confirmations()
    {
        var lamp = new[] { "лампа" };
        var confirmations = new LinkConfirmations();
        Check("confirm: первый раз не чиним", confirmations.Confirm(lamp, 10, 100, out _).Count == 0);
        Check("confirm: сразу же не чиним", confirmations.Confirm(lamp, 11, 100, out _).Count == 0);
        Check("confirm: держится — чиним", confirmations.Confirm(lamp, 14, 100, out _).SequenceEqual(lamp));
        confirmations.Confirm(Array.Empty<string>(), 20, 100, out _);
        Check("confirm: сошлось и разошлось снова — счёт заново", confirmations.Confirm(lamp, 30, 100, out _).Count == 0);
        Check("confirm: вторая и третья попытки", confirmations.Confirm(lamp, 40, 100, out _).Count == 1 && confirmations.Confirm(lamp, 50, 100, out _).Count == 1);
        Check("confirm: после трёх попыток оставляем в покое", confirmations.Confirm(lamp, 60, 100, out int hopeless).Count == 0 && hopeless == 1);
        confirmations.Forget();
        confirmations.Confirm(lamp, 70, 100, out _);
        Check("confirm: схождение попыток не обнуляет", confirmations.Confirm(lamp, 80, 100, out hopeless).Count == 0 && hopeless == 1);
        Check("confirm: через минуту пробуем опять", confirmations.Confirm(lamp, 111, 100, out hopeless).Count == 1 && hopeless == 0);
        Check("confirm: следующая пауза длиннее", confirmations.Confirm(lamp, 200, 100, out hopeless).Count == 0 && hopeless == 1
            && confirmations.Confirm(lamp, 232, 100, out _).Count == 1);
        float at = 232;
        for (int i = 0; i < 40; i++)
        {
            at += LinkConfirmations.LongestPauseSeconds;
            if (confirmations.Confirm(lamp, at, 100, out _).Count != 1)
            {
                Check($"confirm: попытка {i} через самую длинную паузу не состоялась", false);
            }
        }

        var many = Enumerable.Range(0, 5).Select(i => i.ToString()).ToArray();
        confirmations = new LinkConfirmations();
        confirmations.Confirm(many, 0, 2, out _);
        Check("confirm: не больше предела за раз", confirmations.Confirm(many, 10, 2, out _).SequenceEqual(new[] { "0", "1" }));
        Check("confirm: остальные ждут своей очереди без лишних попыток",
            confirmations.Confirm(many.Skip(2).ToArray(), 20, 5, out hopeless).Count == 3 && hopeless == 0);
    }

    private static void PartOrder()
    {
        var tries = new Dictionary<int, int>();
        var all = Enumerable.Range(1, 40).ToList();
        Check("idle: чинить нечего — спрашиваем редко", LinkCheckGuest.NothingToDo(0, 0, 0) && LinkCheckGuest.NothingToDo(3, 0, 3));
        Check("idle: ждём подтверждения или чиним — спрашиваем часто", !LinkCheckGuest.NothingToDo(3, 0, 2) && !LinkCheckGuest.NothingToDo(3, 1, 2));
        var first = LinkCheckGuest.NextParts(tries, all);
        Check("parts: за раз не больше, чем примет хост", first.Count == WorldSyncHost.MaxZonesPerRequest);
        Check("parts: начатые участки спрашиваем подряд", LinkCheckGuest.NextParts(tries, all).SequenceEqual(first));
        var rest = LinkCheckGuest.NextParts(tries, all.Skip(16).ToList());
        Check("parts: починенные уступают место следующим", rest[0] == 17 && !tries.ContainsKey(1));
        tries.Clear();
        var asked = new HashSet<int>();
        for (int round = 0; round < 20; round++)
        {
            asked.UnionWith(LinkCheckGuest.NextParts(tries, all));
        }
        Check("parts: безнадёжные не заслоняют остальных", asked.Count == all.Count);
    }

    private static void Items()
    {
        const string rail = "812@-14,3,-250,2,-190283";
        Check("items: светофор разбирается", SignalLinks.TryParse(rail + "#1=77", out var end, out int asset) && asset == 77
            && end.AssetId == 812 && end.X == -14 && end.Z == -250 && end.Rotation == 2 && end.Shape == -190283 && end.ConnectionIndex == 1);
        Check("items: провод разбирается", WireLinks.TryParse("5@1,2,3,0,0|6@4,5,6,1,0", out var from, out var to)
            && from.AssetId == 5 && to.AssetId == 6 && to.Z == 6);
        string[] broken = { "", "=", "#", "|", "@", "812@1,2,3#1=77", rail + "=77", rail + "#x=77", rail + "#1=", "a@1,2,3,4,5#1=2", "1@1,2,3,4,99999999999#1=2" };
        Check("items: битые строки не проходят", broken.All(text => !SignalLinks.TryParse(text, out _, out _) && !WireLinks.TryParse(text, out _, out _)));
        Check("items: пустое место", LinkRef.Parse(null) == null && LinkRef.Parse("") == null);
        var missing = new List<string>();
        var extra = new List<string>();
        new WireLinks().Compare(new HashSet<string> { "a", "b" }, new HashSet<string> { "b", "c" }, missing, extra);
        Check("items: чего не хватает и что лишнее", missing.SequenceEqual(new[] { "a" }) && extra.SequenceEqual(new[] { "c" }));
        var order = LinkKind.CheckOrder(LinkKind.All()).Select(kind => kind.Name).ToList();
        Check($"kinds: светофоры и маршруты сверяются вдвое чаще ({string.Join(" ", order)})",
            order.SequenceEqual(new[] { "sig", "rte", "wire", "sig", "rte", "own", "sig", "rte", "land" }));
        Check("kinds: имена видов разные и известны хосту", LinkKind.All().Select(kind => kind.Name).Distinct().Count() == 5
            && LinkKind.Find(LinkKind.All(), "sig") is SignalLinks && LinkKind.Find(LinkKind.All(), "нет такого") == null);
    }

    private static void Terrain()
    {
        var hostLand = new Dictionary<(int, int), int>();
        var guestLand = new Dictionary<(int, int), int>();
        int Host(int x, int z) => hostLand.TryGetValue((x, z), out int height) ? height : 5;
        int Guest(int x, int z) => guestLand.TryGetValue((x, z), out int height) ? height : 5;
        var host = new TouchedCells();
        var guest = new TouchedCells();
        void Change(TouchedCells cells, Dictionary<(int, int), int> land, Func<int, int, int> read, int x, int z, int height)
        {
            cells.Touch(x, z, read);
            land[(x, z)] = height;
        }
        bool Same()
        {
            host.Refresh(Host);
            guest.Refresh(Guest);
            var mine = new LinkDigest();
            var theirs = new LinkDigest();
            host.AddTo(mine);
            guest.AddTo(theirs);
            return mine.Root == theirs.Root && mine.Count == theirs.Count && mine.Parts.Count == theirs.Parts.Count;
        }
        var zones = new HashSet<int> { WorldZones.ZoneKey(1, 1), WorldZones.ZoneKey(-40, 7) };
        (List<string> Missing, List<string> Extra) Compare()
        {
            var missing = new List<string>();
            var extra = new List<string>();
            guest.Compare(host.ItemsIn(zones), guest.ItemsIn(zones), missing, extra, Guest);
            return (missing, extra);
        }
        Change(host, hostLand, Host, 1, 1, 7);
        Change(guest, guestLand, Guest, 1, 1, 7);
        Check("land: одна и та же правка совпадает", Same());
        Change(host, hostLand, Host, -40, 7, 2);
        Check("land: потерянная правка видна", !Same());
        var found = Compare();
        Check("land: чинить надо только её", found.Missing.SequenceEqual(new[] { "-40,7=2" }) && found.Extra.Count == 0);
        Change(guest, guestLand, Guest, -40, 7, 2);
        Check("land: после починки совпадает", Same());
        Change(guest, guestLand, Guest, 2, 2, 9);
        Check("land: правка только у гостя лишняя", !Same() && Compare().Extra.SequenceEqual(new[] { "2,2=9" }) && guest.BeforeOf(2, 2) == 5);
        guestLand[(2, 2)] = 5;
        guest.Touch(2, 2, Guest);
        Check("land: возвращённая клетка забывается", !Same() && Compare().Extra.Count == 0 && Same());
        guest = new TouchedCells();
        Check("land: вошедшему позже чинить нечего", !Same() && Compare() is { Missing.Count: 0, Extra.Count: 0 } && Same());
        Check("land: битые строки не проходят", !TouchedCells.TryParse("1,2", out _, out _, out _) && !TouchedCells.TryParse("a,2=3", out _, out _, out _)
            && !TouchedCells.TryParse(null, out _, out _, out _) && TouchedCells.TryParse("-1,2=-3", out int px, out int pz, out int ph) && px == -1 && pz == 2 && ph == -3);
    }

    // Одна неудачная попытка прочитать высоту не должна навсегда оставить старую
    private static void UnreadTerrain()
    {
        var land = new Dictionary<(int, int), int> { [(1, 2)] = 10, [(1, 3)] = 20 };
        var unread = new HashSet<(int, int)>();
        var reads = new List<(int, int)>();
        int Read(int x, int z)
        {
            reads.Add((x, z));
            return unread.Contains((x, z)) ? int.MinValue : land[(x, z)];
        }
        var zones = new HashSet<int> { WorldZones.ZoneKey(1, 2), WorldZones.ZoneKey(1, 3) };
        var cells = new TouchedCells();
        cells.Touch(1, 2, Read);
        cells.Touch(1, 3, Read);
        land[(1, 2)] = 12;
        land[(1, 3)] = 22;
        unread.Add((1, 2));
        cells.Refresh(Read);
        Check("land: соседняя клетка обновляется, несмотря на сбой", cells.ItemsIn(zones).SetEquals(new[] { "1,2=10", "1,3=22" }));
        reads.Clear();
        cells.Refresh(Read);
        Check("land: повторно читается только непрочитанная клетка", reads.SequenceEqual(new[] { (1, 2) }));
        unread.Clear();
        cells.Refresh(Read);
        var clean = new TouchedCells();
        clean.Touch(1, 2, Read);
        clean.Touch(1, 3, Read);
        var digest = new LinkDigest();
        var expected = new LinkDigest();
        cells.AddTo(digest);
        clean.AddTo(expected);
        Check("land: после сбоев чтения высота догоняет настоящую", cells.ItemsIn(zones).SetEquals(new[] { "1,2=12", "1,3=22" })
            && cells.Count == 2 && digest.Count == 2 && digest.Root == expected.Root);
        reads.Clear();
        cells.Refresh(Read);
        Check("land: прочитанное заново не читается", reads.Count == 0);

        unread.Add((1, 2));
        var missing = new List<string>();
        var extra = new List<string>();
        cells.Compare(new HashSet<string>(), new HashSet<string> { "1,2=12" }, missing, extra, Read);
        cells.Compare(new HashSet<string> { "1,2=15" }, new HashSet<string>(), missing, extra, Read);
        Check("land: непрочитанную клетку не чинят наугад", missing.Count == 0 && extra.Count == 0);
    }

    private static void Resend()
    {
        var queue = new ResendQueue();
        var sent = new List<string>();
        bool broken = true;
        queue.Add("1", () => sent.Add("1"));
        queue.Add("2", () => { if (broken) throw new InvalidOperationException("test"); sent.Add("2"); });
        queue.Add("3", () => sent.Add("3"));
        var failed = new List<string>();
        Check("resend: сбой одного гостя не мешает остальным", queue.Run(0, (name, ex) => failed.Add(name)) == 1
            && sent.SequenceEqual(new[] { "1", "3" }) && failed.SequenceEqual(new[] { "2" }));
        Check("resend: несработавшее ждёт, и всё дольше", !queue.Ready(19) && queue.Ready(20) && queue.Run(20, (name, ex) => { }) == 1 && !queue.Ready(59) && queue.Ready(60));
        broken = false;
        Check("resend: потом уходит только оно", queue.Run(60, (name, ex) => { }) == 0 && sent.SequenceEqual(new[] { "1", "3", "2" }));
    }

    private static void Owners()
    {
        var missing = new List<string>();
        var extra = new List<string>();
        var host = new HashSet<string> { "1@0,0,0,0,0=2", "2@0,0,0,0,0=1", "3@0,0,0,0,0=1", "4@0,0,0,0,0=1", "4@0,0,0,0,0=2" };
        var local = new HashSet<string> { "1@0,0,0,0,0=1", "2@0,0,0,0,0=1", "5@0,0,0,0,0=2", "4@0,0,0,0,0=3" };
        new OwnerLinks().Compare(host, local, missing, extra);
        var half = new List<string>();
        new OwnerLinks().Compare(new HashSet<string> { "1@0,0,0,0,0=1" }, new HashSet<string> { "1@0,0,0,0,0=1", "1@0,0,0,0,0=2" }, half, extra);
        Check("owners: из двух кусков на одном месте чужой один — чиним", half.Count == 1);
        Check("owners: меняем только владельца общей постройки", missing.SequenceEqual(new[] { "1@0,0,0,0,0=2" }) && extra.Count == 0);
    }

    private static void Routes()
    {
        var stops = new List<RouteTaskDto> { Stop(10), Stop(20) };
        ulong hash = HashOf(stops);
        Check("routes: одинаковые расписания", hash == HashOf(new List<RouteTaskDto> { Stop(10), Stop(20) }));
        Check("routes: порядок остановок важен", hash != HashOf(new List<RouteTaskDto> { Stop(20), Stop(10) }));
        Check("routes: пропавшая остановка видна", hash != HashOf(new List<RouteTaskDto> { Stop(10) }));
        var lost = new RouteTaskDto { Building = new BuildingRefDto { X = 5 } };
        Check("routes: остановка на снесённой станции не в счёт", hash == HashOf(new List<RouteTaskDto> { Stop(10), lost, null, Stop(20) }));

        var wait = Stop(10);
        wait.SubTasks[0].LoadMode = 1;
        Check("routes: режим погрузки виден", HashOf(new List<RouteTaskDto> { Stop(10) }) != HashOf(new List<RouteTaskDto> { wait }));

        Check("routes: порядок выбранных платформ не важен", HashOf(Platforms(2, 1)) == HashOf(Platforms(1, 2)));
        Check("routes: «все платформы» и «ни одной» — разное", HashOf(Platforms(null)) != HashOf(Platforms()));
        Check("routes: у остальных машин маршрута выбор платформ и вагонов не сверяем",
            StopsDigest.Of(1, 0, Platforms(1), false) == StopsDigest.Of(1, 0, Platforms(2), false));
    }

    private static void Messages()
    {
        var digest = new NetMessage
        {
            Type = MsgType.BuildingZones,
            ZoneMode = LinkCheckHost.DigestMode,
            StateHealGroups = "wire",
            ZoneRoot = long.MinValue + 5,
            ChunkCount = 7
        };
        string json = MpJson.Serialize(digest);
        var read = MpJson.Deserialize<NetMessage>(json);
        Check($"messages: отпечаток короткий ({json.Length} байт)", json.Length < 160);
        Check("messages: отпечаток доходит целиком", read.StateHealGroups == "wire" && read.ZoneRoot == digest.ZoneRoot && read.ChunkCount == 7);
        // прежние сборки того же протокола разбирают это сообщение как список ключей и без ключей ничего не делают
        Check("messages: прежняя сборка отпечаток пропустит", read.BuildingRefs == null && read.ZoneKeys == null);
        string buildings = MpJson.Serialize(new NetMessage { Type = MsgType.BuildingZonesRequest, ZoneMode = 1 });
        Check("messages: сверка построек идёт без вида", MpJson.Deserialize<NetMessage>(buildings).StateHealGroups == null);
    }

    // Гость теряет каждое третье изменение, а отпечатки приходят и посреди стройки. Пока хост строит, лишнего
    // не трогаем; когда он закончил, миры обязаны совпасть.
    private static void LostChanges()
    {
        for (int seed = 0; seed < 20; seed++)
        {
            var random = new Random(seed);
            var host = new HashSet<string>();
            var guest = new HashSet<string>();
            var confirmations = new LinkConfirmations();
            var tries = new Dictionary<int, int>();
            var late = new List<(string Item, bool Add)>();
            int repairedWrong = 0;
            float now = 0;
            int rounds = 0;
            for (; rounds < 400; rounds++)
            {
                foreach (var change in late)
                {
                    Apply(guest, change.Item, change.Add);
                }
                late.Clear();
                for (int i = 0; rounds < 100 && i < 6; i++)
                {
                    string item = random.Next(900).ToString();
                    bool add = random.Next(3) > 0;
                    Apply(host, item, add);
                    if (random.Next(3) > 0)
                    {
                        // часть новостей придёт только после ответа хоста
                        if (random.Next(2) == 0)
                        {
                            late.Add((item, add));
                        }
                        else
                        {
                            Apply(guest, item, add);
                        }
                    }
                }
                now += 8;
                repairedWrong += Round(host, guest, confirmations, tries, now);
                if (rounds > 100 && host.SetEquals(guest))
                {
                    break;
                }
            }
            if (!host.SetEquals(guest) || repairedWrong > 0)
            {
                Check($"lost: seed {seed} не сошлись за {rounds} проверок, починено неверно {repairedWrong}", false);
                return;
            }
        }
        Check("lost: гость, терявший каждое третье изменение, сходится с хостом во всех 20 прогонах", true);
    }

    // Десять часов партии, каждые три секунды чинится новое место: память о починенных обязана освобождаться
    private static void OldTriesAreDropped()
    {
        var confirmations = new LinkConfirmations();
        long before = GC.GetTotalMemory(true);
        int most = 0;
        int repaired = 0;
        float now = 0;
        for (int i = 0; i < 12000; i++)
        {
            var place = new[] { $"-1020806626@{i},3,{i % 500},2,-{520704310 + i}#0=-2079242967" };
            confirmations.Confirm(place, now, 100, out _);
            repaired += confirmations.Confirm(place, now + 2.5f, 100, out _).Count;
            most = Math.Max(most, confirmations.RememberedTries);
            now += 3;
        }
        long kept = (GC.GetTotalMemory(true) - before) / 1024;
        Check($"memory: починено {repaired}, самое большее помним {most}, занято {kept} КБ", repaired == 12000 && most <= 700);
        GC.KeepAlive(confirmations);

        // ещё не чинящееся место старая запись держит: пауза после неудач не должна сбрасываться чисткой
        var stubborn = new[] { "лампа" };
        confirmations = new LinkConfirmations();
        int tries = 0;
        for (now = 0; now < 7200; now += 3)
        {
            tries += confirmations.Confirm(stubborn, now, 100, out _).Count;
        }
        Check($"memory: чистка не сбрасывает паузу застрявшего места ({tries} попыток за два часа)", tries is > 20 and < 35);
    }

    // Место не чинится, сколько ни пробуй, а потом причина исчезает сама. Без перезахода обязаны ожить все места,
    // в том числе когда их больше, чем хост отдаёт за один ответ.
    private static void CauseGoesAway()
    {
        foreach (var (broken, forever) in new[] { (1, 0), (40, 0), (40, 20) })
        {
            foreach (int brokenRounds in new[] { 10, 200 })
            {
                float after = SecondsToRecover(broken, forever, brokenRounds);
                Check($"stuck: мест {broken}, навсегда {forever}, причина держалась {brokenRounds} кругов — остальные ожили за {after:0} с", after <= 900);
            }
        }
    }

    // сколько секунд после исчезновения причины миры сходятся; час — не сошлись
    private static float SecondsToRecover(int broken, int forever, int brokenRounds)
    {
        var host = Enumerable.Range(0, broken).Select(i => i.ToString()).ToHashSet();
        var guest = new HashSet<string>();
        var confirmations = new LinkConfirmations();
        var tries = new Dictionary<int, int>();
        float now = 0;
        bool idle = false;
        for (int i = 0; i < brokenRounds; i++)
        {
            now += idle ? 60 : 3;
            Round(host, guest, confirmations, tries, now, out idle, broken, _ => false);
        }
        float gone = now;
        while (guest.Count < broken - forever && now - gone < 3600)
        {
            now += idle ? 60 : 3;
            Round(host, guest, confirmations, tries, now, out idle, broken, item => int.Parse(item) >= forever);
        }
        return now - gone;
    }

    // один круг сверки теми же классами, что в игре; возвращает число правок, уводящих от хоста
    private static int Round(HashSet<string> host, HashSet<string> guest, LinkConfirmations confirmations, Dictionary<int, int> tries, float now) =>
        Round(host, guest, confirmations, tries, now, out _);

    private static int Round(HashSet<string> host, HashSet<string> guest, LinkConfirmations confirmations, Dictionary<int, int> tries, float now,
        out bool idle, int partCount = 30, Func<string, bool> works = null)
    {
        idle = false;
        var local = DigestOfItems(guest, partCount);
        var answer = MessageOf(DigestOfItems(host, partCount));
        if (local.Matches(answer))
        {
            tries.Clear();
            confirmations.Forget();
            return 0;
        }
        var differing = local.DifferingFrom(answer, false);
        var parts = new HashSet<int>(LinkCheckGuest.NextParts(tries, differing));
        var missing = new List<string>();
        var extra = new List<string>();
        new WireLinks().Compare(InParts(host, parts, partCount), InParts(guest, parts, partCount), missing, extra);
        var confirmed = confirmations.Confirm(extra.Concat(missing).ToList(), now, 100, out int hopeless);
        idle = tries.Count >= differing.Count && LinkCheckGuest.NothingToDo(extra.Count + missing.Count, confirmed.Count, hopeless);
        int wrong = 0;
        foreach (string item in confirmed)
        {
            bool add = missing.Contains(item);
            wrong += host.Contains(item) != add ? 1 : 0;
            if (works == null || works(item))
            {
                Apply(guest, item, add);
            }
        }
        return wrong;
    }

    private static HashSet<string> InParts(HashSet<string> items, HashSet<int> parts, int partCount) =>
        items.Where(item => parts.Contains(PartOf(item, partCount))).ToHashSet();

    private static int PartOf(string item, int partCount) => int.Parse(item) % partCount;

    private static LinkDigest DigestOfItems(IEnumerable<string> items, int partCount) =>
        DigestOf(items.Select(item => (PartOf(item, partCount), int.Parse(item))).ToArray());

    private static void Apply(HashSet<string> world, string item, bool add)
    {
        if (add)
        {
            world.Add(item);
        }
        else
        {
            world.Remove(item);
        }
    }

    private static LinkDigest DigestOf(params (int Part, int Key)[] items)
    {
        var digest = new LinkDigest();
        foreach (var item in items)
        {
            digest.Add(item.Part, LinkDigest.Chain(17, item.Key));
        }
        return digest;
    }

    private static NetMessage MessageOf(LinkDigest digest)
    {
        return new NetMessage
        {
            ZoneRoot = digest.Root,
            ChunkCount = digest.Count,
            ZoneKeys = digest.Parts.Keys.ToArray(),
            ZoneSums = digest.Parts.Values.Select(part => unchecked((long)part.Sum)).ToArray(),
            ZoneCounts = digest.Parts.Values.Select(part => part.Count).ToArray()
        };
    }

    private static ulong HashAt(int x, int y, int z) => LinkRef.Hash(17, new BuildingRefDto { AssetId = 500, X = x, Y = y, Z = z });

    private static ulong HashOf(List<RouteTaskDto> stops) => StopsDigest.Of(1, 0, stops, true);

    private static RouteTaskDto Stop(int x) => new()
    {
        Building = new BuildingRefDto { AssetId = 7, X = x },
        SubTasks = new[] { new RouteSubTaskDto() }
    };

    private static List<RouteTaskDto> Platforms(params int[] chosen)
    {
        var stop = Stop(1);
        stop.PlatformIndexes = chosen;
        return new List<RouteTaskDto> { stop };
    }

    private static void Check(string name, bool ok)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        _failed += ok ? 0 : 1;
    }
}
