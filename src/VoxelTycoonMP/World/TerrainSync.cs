using System;
using System.Collections.Generic;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tools;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;

namespace VoxelTycoonMP;

// Изменение рельефа: клиент шлёт правки, хост проверяет деньги и права, применяет и рассылает.
public class TerrainSync
{
	/// <summary>Код операции рельефа — первый int четвёрки (op, x, y, z) массива FlattenTargets.</summary>
	public enum Op : byte
	{
		Flatten,
		Lower,
		Raise,
		// Новый инструмент обновления 25.12: осушение воды в колонке (WorldManager.DrainWater).
		// В квадре (op,x,y,z) y — целевая высота грунта, как у Flatten.
		Drain,
		// Результаты новых фоновых симуляций игры. Их генерирует только хост; клиент
		// не симулирует сам и применяет эти квады через ApplyFromHost. От клиента
		// такие op в TerrainEditIntent запрещены.
		WaterFill,
		TunnelFlood,
		LavaSolidify
	}

	/// <summary>Санитарный конверт координат клетки рельефа из сети: x и z не дальше от
	/// нуля. Конверт мира самого мода — WorldZones.ZoneKey (сверка мира хост↔клиент)
	/// бесколлизионен только в клетках [-32768, 98304); реальные карты на порядки уже.</summary>
	private const int MaxCellCoordinate = 32768;

	public static bool SuppressCapture;

	public static bool InFlattenTool;

	private readonly List<int> _ops = new();

	// хост: сколько int из _ops уже записано в журнал (FlushHostJournal) —
	// незаписанный хвост _ops[_journaled..] дорабатывается следующей строкой
	private int _journaled;

	// хост: номер мира последней записи батча в журнале — им помечается рассылка батча
	private long _batchSeq;

	private double _pendingPrice;

	private float _sendAt;

	private bool _dirty;

	private static TerrainSync _instance;

	public static bool Capture(Op op, int x, int y, int z)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || SuppressCapture)
		{
			return false;
		}
		if (net.IsHost)
		{
			var instance = _instance;
			if (instance != null)
			{
				// хост: квад только буферизуется — в журнал весь батч кадра уходит ОДНОЙ
				// строкой из FlushHostJournal (первый Update после мазка). Раньше каждая
				// клетка сериализовалась в отдельный JSON со своим BumpWorldSeq и записью
				// журнала — мазок 30×30 давал 900 строк в горячем пути инструмента.
				// Порядок «журнал = порядок применения» сохранён: FlushHostJournal зовётся
				// каждый кадр в начале TickWorldSyncs, до насоса чужих команд (PumpInbox
				// ниже по ModEntry.Update) — записи клиентов ложатся в журнал строго после
				// применённых раньше них правок рельефа; своего инструмента в кадре один
				instance._ops.Add((int)op);
				instance._ops.Add(x);
				instance._ops.Add(y);
				instance._ops.Add(z);
				if (!instance._dirty)
				{
					instance._dirty = true;
					instance._sendAt = Time.unscaledTime + 0.6f;
				}
			}
			return false;
		}
		var sync = _instance;
		if (sync == null)
		{
			return false;
		}
		sync._ops.Add((int)op);
		sync._ops.Add(x);
		sync._ops.Add(y);
		sync._ops.Add(z);
		// в отличие от хоста выше (окно фиксируется первым опом батча), здесь окно
		// скользящее: каждая правка отодвигает отправку ещё на 0.6 с — непрерывный
		// мазок инструмента уходит хосту одним батчем после паузы
		sync._dirty = true;
		sync._sendAt = Time.unscaledTime + 0.6f;
		return true;
	}

	public static void NotePrice(double price)
	{
		var instance = _instance;
		if (instance != null && instance._dirty)
		{
			instance._pendingPrice += price;
		}
	}

	private static bool IsAutomaticOp(Op op)
	{
		return op >= Op.WaterFill;
	}

	/// <summary>Хост записал результат фоновой симуляции воды/лавы (FillWater,
	/// заполнение тоннеля, SolidifyLava). Идёт той же очередью и летописью, что
	/// обычный рельеф, но без денег и прав игрока — ApplyIntentOnHost узнаёт эти op
	/// и не принимает их от клиента.</summary>
	public static void RecordHostAutomatic(Op op, int x, int y, int z)
	{
		try
		{
			if (SuppressCapture || ModEntry.ReplayingJournal)
			{
				return;
			}
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost)
			{
				return;
			}
			var instance = _instance;
			if (instance == null)
			{
				return;
			}
			if (op == Op.LavaSolidify)
			{
				TerrainLinks.Touch(x, z);
			}
			instance._ops.Add((int)op);
			instance._ops.Add(x);
			instance._ops.Add(y);
			instance._ops.Add(z);
			if (!instance._dirty)
			{
				instance._dirty = true;
				instance._sendAt = Time.unscaledTime + 0.6f;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TerrainSync.RecordHostAutomatic failed: {ex.Message}");
		}
	}

	public static void Attach(TerrainSync instance)
	{
		_instance = instance;
	}

	public static void Detach()
	{
		_instance = null;
	}

	/// <summary>накопленные правки рельефа не переживают разрыв сессии — иначе
	/// устаревшая правка из прошлой игры уходит новому хосту на первом Update().</summary>
	public void Reset()
	{
		_ops.Clear();
		_journaled = 0;
		_batchSeq = 0;
		_pendingPrice = 0.0;
		_sendAt = 0f;
		_dirty = false;
	}

	public static void ResetInstance()
	{
		if (_instance != null)
		{
			_instance.Reset();
		}
	}

	public void Update(NetSession net)
	{
		// журнал хоста — каждый кадр, ДО проверки окна: ждавшая бы окна запись попадала
		// в файл ПОЗЖЕ операций, применённых после правки (например, путей по
		// выровненному рельефу), и краш-реплей восстанавливал другой мир (см. FlushHostJournal)
		if (net.IsHost)
		{
			FlushHostJournal();
		}
		if (!_dirty || Time.unscaledTime < _sendAt)
		{
			return;
		}
		_dirty = false;
		// хвост, не записанный в журнал (сбой FlushHostJournal в ЭТОМ кадре — флаш выше),
		// нельзя чистить в finally: правки уже применены к миру хоста, и без _ops/_journaled
		// обещанный ретрай следующим кадром терял бы хвост безвозвратно — и для журнала,
		// и для клиентов
		var keepBatch = net.IsHost && _journaled < _ops.Count;
		try
		{
			if (net.IsHost)
			{
				BroadcastHostBatch(net);
			}
			else if (!Permissions.Check(Permissions.Terrain, "mp_act_landscape"))
			{
				_ops.Clear();
				_pendingPrice = 0.0;
			}
			else
			{
				int total = _ops.Count;
				for (int offset = 0; offset < total; offset += CommandPayloadLimits.MaxTerrainFlattenInts)
				{
					int take = Math.Min(CommandPayloadLimits.MaxTerrainFlattenInts, total - offset);
					var chunk = new int[take];
					_ops.CopyTo(offset, chunk, 0, take);
					// Большой мазок режется на command-чанки, чтобы не превышать общий
					// array-cap CheckHostCommandGate; цена нужна только для лога хоста.
					double chunkPrice = total > 0 ? _pendingPrice * take / total : 0.0;
					net.SendToHost(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.TerrainEditIntent,
						FlattenTargets = chunk,
						BuildPrice = chunkPrice,
						CompanyId = (byte)(Company.Current != null ? Company.Current.Id : 0)
					}));
				}
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TerrainSync.Update failed: {ex.Message}");
		}
		finally
		{
			if (!keepBatch)
			{
				_ops.Clear();
				_journaled = 0;
				_pendingPrice = 0.0;
			}
		}
	}

	// Хост: батчевая рассылка батча, уже записанного в журнал (журнал пишется батчами
	// кадра во FlushHostJournal — здесь только рассылка; solo-хост без аудитории
	// журналом покрыт). Незаписанный в журнал хвост НЕ рассылаем: клиенты обязаны
	// оставаться согласованы с журналом. Батч и _dirty держим взведёнными до кадра,
	// когда журнал догнал: окно уже истекло, и первым же Update после успешной записи
	// хвост уходит клиентам
	private void BroadcastHostBatch(NetSession net)
	{
		if (_journaled >= _ops.Count)
		{
			if (net.HasAudience())
			{
				// Номер мира — как у остальных рассылок хоста: граница входа гостя
				// отбрасывает кадры, уже попавшие в его снимок. Raise и Lower
				// относительны, и правка, сделанная незадолго до снимка, применялась
				// у вошедшего гостя второй раз
				net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.TerrainEditIntent,
					FlattenTargets = _ops.ToArray(),
					BuildPrice = 0.0,
					WorldSeq = _batchSeq
				}));
			}
		}
		else
		{
			_dirty = true;
			MpLog.Error("TerrainSync.Update: батч не записан в журнал — рассылка отложена до ретрая записи");
		}
	}

	// Хост: додать текущий батч до снимка мира для входящего гостя — журнал, рассылка,
	// сброс. Иначе в батче оставались записи, уже попавшие в снимок: правки мазка,
	// начатого до снимка, уходили гостю одним кадром вместе с правками после снимка,
	// и по одному номеру мира их не отделить
	public static void FlushBeforeSnapshot()
	{
		var net = ModEntry.Net;
		var instance = _instance;
		if (instance == null || net == null || !net.IsActive || !net.IsHost)
		{
			return;
		}
		instance.SendNow(net);
	}

	private void SendNow(NetSession net)
	{
		if (_ops.Count == 0)
		{
			return;
		}
		_dirty = true;
		_sendAt = 0f;
		Update(net);
	}

	// Хост: дожать незаписанный хвост батча в журнал одной строкой — один seq на все
	// квады, накопившиеся с прошлого сброса, вместо строки на каждую клетку мазка.
	// Формат строки тот же, что у батчевой рассылки и интента клиента (много квадов
	// в одном FlattenTargets) — реплей применяет её штатным ApplyIntentOnHost.
	// Вызывается из Update каждый кадр первым в TickWorldSyncs: до насоса чужих
	// команд (PumpInbox ниже по ModEntry.Update) и до отложенных рассылок — потому
	// порядок журнала совпадает с порядком применения даже при батчировании.
	// Сбой записи: правки уже применены к миру хоста, «не применять вовсе» (как в
	// поквадратной схеме Capture) уже нельзя — хвост остаётся незаписанным и
	// ретраится каждым следующим кадром, а рассылка откладывается до кадра, когда
	// журнал догнал (Update сохраняет батч и держит _dirty): клиенты и журнал
	// не расходятся, затянувшийся сбой громко фиксируется Error-логом.
	private void FlushHostJournal()
	{
		if (_journaled >= _ops.Count)
		{
			return;
		}
		try
		{
			var slice = new int[_ops.Count - _journaled];
			_ops.CopyTo(_journaled, slice, 0, slice.Length);
			OperationStreams.BumpWorldSeq();
			OpJournal.Append(OperationStreams.WorldSeq, MpJson.Serialize(new NetMessage
			{
				Type = MsgType.TerrainEditIntent,
				FlattenTargets = slice,
				BuildPrice = 0.0
			}));
			_journaled = _ops.Count;
			_batchSeq = OperationStreams.WorldSeq;
		}
		catch (Exception ex)
		{
			MpLog.Error($"TerrainSync.FlushHostJournal failed, ретрай в следующем кадре: {ex.Message}");
		}
	}

	// Хост: правка рельефа от клиента. FlattenTargets — четвёрки (вид операции, x, высота, z).
	// Порядок: валидация значений -> права -> плательщик -> лицензия и чужие постройки -> цена
	// и деньги -> дедуп -> применение -> списание -> летопись и рассылка.
	public static void ApplyIntentOnHost(NetMessage msg)
	{
		// реплей доверяет журналу: права/владение/лицензии уже прошли до краха,
		// актора в реестре нет — валидации в реплее только отвергали бы записи
		bool replay = ModEntry.ReplayingJournal;
		try
		{
			if (msg.FlattenTargets == null || msg.FlattenTargets.Length < 4)
			{
				MpOpContext.RejectApply("terrain_intent_empty");
				return;
			}
			if (!replay)
			{
				for (int i = 0; i + 3 < msg.FlattenTargets.Length; i += 4)
				{
					if (IsAutomaticOp((Op)msg.FlattenTargets[i]))
					{
						MpOpContext.RejectApply("terrain_system_op");
						return;
					}
				}
			}
			// диапазон цели — ДО расчёта цены: ToolHelper.GetFlattenPrice циклит от текущей
			// высоты клетки до цели, и y≈±2·10⁹ из сети замораживал хост на ~10⁹ итераций
			// ещё до проверок NaN/денег (применение клампится игрой, замирание уже произошло).
			// Легитимные цели не выходят за высоты игры [-32, 31] плюс регулировки инструментов
			// (±1), диапазон ниже — двойной запас против ложных отказов, цикл цены ≤ ~96 шагов
			for (int i = 0; i + 3 < msg.FlattenTargets.Length; i += 4)
			{
				int targetHeight = msg.FlattenTargets[i + 2];
				if (targetHeight < -64 || targetHeight > 64)
				{
					MpLog.Info($"TERRAIN-DENIED: target height {targetHeight} out of range @ {msg.FlattenTargets[i + 1]},{msg.FlattenTargets[i + 3]}");
					MpOpContext.RejectApply("terrain_height_out_of_range");
					return;
				}
				// координаты — та же санитария, что и высота: игра принимает любой Xz как есть,
				// WorldManager.GetHeight/FlattenHeight лениво создают чанк и запись высоты в
				// любой точке (game_full WorldManager.cs:112-120), и квад с мусорными x/z
				// отправлял хост материализовать (и сохранять в сейв, и рассылать клиентам)
				// чанки за пределами мира. Сравнение двустороннее, как у высоты выше, а не
				// Math.Abs: |int.MinValue| не представим — Abs на нём либо бросает OverflowException
				// (ушло бы в catch снаружи как terrain_apply_error), либо молча проходит
				int cellX = msg.FlattenTargets[i + 1];
				int cellZ = msg.FlattenTargets[i + 3];
				if (cellX < -MaxCellCoordinate || cellX > MaxCellCoordinate
					|| cellZ < -MaxCellCoordinate || cellZ > MaxCellCoordinate)
				{
					MpLog.Info($"TERRAIN-DENIED: cell coordinates {cellX},{cellZ} out of range");
					MpOpContext.RejectApply("terrain_coord_out_of_range");
					return;
				}
			}
			// server-side перепроверка: клиентский гейт — самопроверка, хост обязан
			// отвергнуть интент при запрете терраформинга: это отдельное от Buildings право
			if (!replay && !Permissions.Terrain)
			{
				MpLog.Info("PERM-DENIED TerrainEditIntent");
				MpOpContext.Reject("no_rights_terrain");
				return;
			}
			var worldManager = Manager<WorldManager>.Current;
			if (!TryResolveTerrainPayer(replay, out var payer))
			{
				return;
			}
			if (!replay && !TerrainCellsAllowed(msg.FlattenTargets))
			{
				return;
			}
			double totalPrice = TerrainPrice(worldManager, msg.FlattenTargets);
			if (double.IsNaN(totalPrice) || double.IsInfinity(totalPrice))
			{
				MpOpContext.RejectApply("terrain_price_invalid");
				return;
			}
			if (!replay && payer != null && totalPrice > 0.0 && !payer.HasEnoughMoney(totalPrice))
			{
				MpLog.Info($"TERRAIN-DENIED: host price {totalPrice:F0} unaffordable (client claimed {msg.BuildPrice:F0})");
				MpOpContext.RejectApply("no_money_terrain");
				return;
			}
			MpLog.Info(
				$"TERRAIN-BEGIN ops={msg.FlattenTargets.Length / 4} client_price={msg.BuildPrice:F0} host_price={totalPrice:F0} "
					+ $"balance_before={(payer != null ? payer.Money.ToString("F0") : "?")}");
			// дедуп ДО применения: раньше ApplyOne успевал применить рельеф, и только
			// затем Post возвращал false — повторная доставка двоила Lower/Raise
			// и ретёрнила до broadcast
			long terrainEventId = ((long)ModEntry.NetSafeActorPlayerId() << 40) | MpOpContext.CurrentOpSeq;
			if (payer != null && totalPrice > 0.0 && EconomyRouter.Contains(terrainEventId))
			{
				MpLog.Info("LEDGER dup suppressed: terrain charge (pre-check)");
				return;
			}
			ApplyTerrainOps(worldManager, msg.FlattenTargets);
			if (payer != null && totalPrice > 0.0)
			{
				if (!EconomyRouter.Post(terrainEventId, CompanyRegistry.ByGameId(payer.Id)?.Guid, EconomyRouter.Category.Terrain,
					0.0 - totalPrice, "terrain opseq"))
				{
					MpLog.Info("LEDGER dup suppressed: terrain charge");
					return;
				}
				MutationJournal.NoteMoney(totalPrice, payer.Id);
				payer.AddMoney(0.0 - totalPrice, BudgetItem.Buildings, false);
				if (LiveTest.Active)
				{
					MpLog.Info($"LIVETEST-TERRAIN-CHARGE host_price={totalPrice:F2} balance_after={payer.Money:F2}");
				}
			}
			// летопись в реплее уже записана до краша — повторная запись дублировала события
			if (!ModEntry.ReplayingJournal)
			{
				Chronicle.RecordHost(Chronicle.Verb.Terrain, "terrain", msg.FlattenTargets.Length / 4, msg.FlattenTargets[1],
					msg.FlattenTargets[3], MpOpContext.CurrentOpSeq, partial: false);
				ChronicleBroadcast();
			}
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				net.Broadcast(MpJson.Serialize(msg));
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"TerrainSync.ApplyIntentOnHost failed: {ex}");
			MpOpContext.NotePartialApply($"terrain_apply_error: {ex.Message}");
		}
	}

	// Кто платит: в общем режиме — текущая компания, в раздельном — компания актора.
	// false = у актора нет компании (операция отклонена).
	private static bool TryResolveTerrainPayer(bool replay, out Company payer)
	{
		payer = null;
		if (!CompanyRegistry.IsSeparate && !replay)
		{
			payer = Company.Current;
			return true;
		}
		// В реплее (в т.ч. coop) плательщик — только компания из доверенного
		// заголовка журнала; CompanyId из записи и Company.Current не фолбэк.
		var actorCompany = CompanyRegistry.GameCompany(MpOpContext.ActorCompany());
		if (actorCompany == null)
		{
			MpLog.Info("TERRAIN-DENIED: actor without company assignment");
			MpOpContext.Reject("no_company_assignment");
			return false;
		}
		payer = actorCompany;
		return true;
	}

	// Клетки правки рельефа: только открытые регионы — правило инструмента игры; в раздельных
	// компаниях ещё лицензия и не под чужими постройками
	private static bool TerrainCellsAllowed(int[] flattenTargets)
	{
		// Без правила регионов изменённый клиент заставлял хост материализовать чанки и записи
		// высот где угодно в пределах конверта координат — они уходили в сейв и всем гостям
		if (!CellsInUnlockedRegions(flattenTargets))
		{
			MpLog.Info("TERRAIN-DENIED: cells outside unlocked regions");
			MpOpContext.Reject("region_locked");
			return false;
		}
		if (CompanyRegions.IsSeparateActive)
		{
			var cells = new List<Xyz>();
			for (int i = 0; i + 3 < flattenTargets.Length; i += 4)
			{
				cells.Add(new Xyz(flattenTargets[i + 1], flattenTargets[i + 2], flattenTargets[i + 3]));
			}
			string actorGuid = MpOpContext.ActorCompany()?.Guid;
			if (!RegionLicensePolicy.AreaLicensed(cells, actorGuid))
			{
				MpLog.Info("REGION-LICENSE-DENIED: terrain edit without license");
				MpOpContext.Reject("region_no_license");
				return false;
			}
		}
		if (CompanyRegistry.IsSeparate)
		{
			var actor = MpOpContext.ActorCompany();
			for (int i = 0; i + 3 < flattenTargets.Length; i += 4)
			{
				if (OwnershipPolicy.ForeignBuildingCovers(flattenTargets[i + 1], flattenTargets[i + 3], actor))
				{
					MpLog.Info($"OWNERSHIP-DENIED terrain: cell under foreign footprint @ {flattenTargets[i + 1]},{flattenTargets[i + 3]}");
					MpOpContext.Reject("terrain_foreign_support");
					return false;
				}
			}
		}
		return true;
	}

	// Та же проверка, что у инструмента выравнивания игры (RegionManager.IsUnlocked):
	// отладочная настройка игры о снятии регионов действует и здесь, как и у инструмента
	private static bool CellsInUnlockedRegions(int[] flattenTargets)
	{
		var regionManager = Manager<RegionManager>.Current;
		if (regionManager == null)
		{
			return true;
		}
		// четвёрка (операция, x, высота, z): x — первый элемент, z — третий
		for (int i = 1; i + 2 < flattenTargets.Length; i += 4)
		{
			if (!regionManager.IsUnlocked(new Xz(flattenTargets[i], flattenTargets[i + 2])))
			{
				return false;
			}
		}
		return true;
	}

	// Цена по высотам ДО применения (хост считает сам, заявленной клиентом не верит).
	private static double TerrainPrice(WorldManager world, int[] flattenTargets)
	{
		double totalPrice = 0.0;
		for (int i = 0; i + 3 < flattenTargets.Length; i += 4)
		{
			Op op = (Op)flattenTargets[i];
			if (IsAutomaticOp(op))
			{
				// Фоновая вода/лава — не доходная операция игрока и не списывает деньги.
				continue;
			}
			int cellX = flattenTargets[i + 1];
			int targetHeight = flattenTargets[i + 2];
			int cellZ = flattenTargets[i + 3];
			var xz = new Xz(cellX, cellZ);
			// С 25.12 высота колонки разделена на Surface и Ground. FlattenTool для обычного
			// выравнивания передаёт в GetFlattenPrice высоту грунта, а для осушения — старую
			// поверхность воды (Surface) с целью Ground. Цена обязана совпадать с инструментом.
			int height = op == Op.Lower || op == Op.Raise || op == Op.Drain
				? world.GetHeight(xz, false)
				: world.GetGroundHeight(xz, false);
			if (op == Op.Drain)
			{
				// Для DrainWater игровые координаты y не участвуют (метод берёт Xz).
				// Цель считаем сами: иначе клиент прислал бы y=64 и получил осушение даром.
				targetHeight = world.GetGroundHeight(xz, false);
			}
			totalPrice += ToolHelper.GetFlattenPrice(new Xyz(cellX, height, cellZ), targetHeight);
		}
		return totalPrice;
	}

	// Применяет операции по порядку; прежняя высота каждой клетки — в журнал мутаций (для отката).
	private static void ApplyTerrainOps(WorldManager world, int[] flattenTargets)
	{
		bool suppressCapture = SuppressCapture;
		SuppressCapture = true;
		try
		{
			for (int i = 0; i + 3 < flattenTargets.Length; i += 4)
			{
				int x = flattenTargets[i + 1];
				int z = flattenTargets[i + 3];
				Op op = (Op)flattenTargets[i];
				if (IsAutomaticOp(op))
				{
					ApplyOne(world, op, flattenTargets[i + 1], flattenTargets[i + 2], flattenTargets[i + 3]);
					continue;
				}
				// Осушение снимает воду и опускает грунт: FlattenHeight обратно поднял бы
				// грунт, а не вернул воду. Честной инверсии нет — откат обязан уйти в taint.
				if (op == Op.Drain)
				{
					MutationJournal.NoteUncovered("terrain drain water; not invertible");
				}
				else
				{
					MutationJournal.NoteTerrain(x, z, WorldManagerHeightHelper.HeightAt(x, z));
				}
				ApplyOne(world, op, flattenTargets[i + 1], flattenTargets[i + 2], flattenTargets[i + 3]);
			}
		}
		finally
		{
			SuppressCapture = suppressCapture;
		}
	}

	// Рассылка только что записанного события летописи (Chronicle.RecordHost ->
	// ChronicleEvent) — единая реализация для хостовых веток TerrainSync и WireSync
	// (раньше жила копипастой в обоих файлах с точностью до строки лога).
	// Гейт — как у основных рассылок тех же вызывателей (null/IsActive/IsHost/
	// HasAudience): без аудитории не сериализуем в пустоту, при Net==null (реплей)
	// тихо выходим вместо NRE в Dbg-лог. Летопись — уведомления игрока, не состояние
	// мира: сбой глотается с Dbg-логом и не роняет применение.
	internal static void ChronicleBroadcast()
	{
		try
		{
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			string json = Chronicle.SnapshotJsonAfter(Chronicle.LastEventId - 1)?[0];
			if (!string.IsNullOrEmpty(json))
			{
				net.Broadcast(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.ChronicleEvent,
					Reason = json
				}));
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"ChronicleBroadcast failed: {ex.Message}");
		}
	}

	public static void ApplyFromHost(NetMessage msg)
	{
		try
		{
			if (msg.FlattenTargets == null || msg.FlattenTargets.Length < 4)
			{
				return;
			}
			var worldManager = Manager<WorldManager>.Current;
			bool suppressCapture = SuppressCapture;
			SuppressCapture = true;
			try
			{
				for (int i = 0; i + 3 < msg.FlattenTargets.Length; i += 4)
				{
				ApplyOne(worldManager, (Op)msg.FlattenTargets[i], msg.FlattenTargets[i + 1],
					msg.FlattenTargets[i + 2], msg.FlattenTargets[i + 3]);
				}
			}
			finally
			{
				SuppressCapture = suppressCapture;
			}
		}
		catch (Exception ex)
		{
			// как в хостовой ветке: частичное применение помечаем, а не глотаем —
			// иначе клиент молча остаётся с наполовину применённым рельефом
			MpOpContext.NotePartialApply("terrain_client_partial");
			MpLog.Error($"TerrainSync.ApplyFromHost failed: {ex}");
		}
	}

	private static void ApplyOne(WorldManager world, Op op, int x, int y, int z)
	{
		var xyz = new Xyz(x, y, z);
		switch (op)
		{
			case Op.Lower:
				world.LowerHeight(xyz, true, false);
				break;
			case Op.Raise:
				world.RaiseHeight(xyz, true, false);
				break;
			case Op.Drain:
				world.DrainWater(new Xz(x, z), false);
				break;
			case Op.WaterFill:
				WaterSimulationSync.ApplyWaterFill(world, new Xz(x, z), y);
				break;
			case Op.TunnelFlood:
				WaterSimulationSync.ApplyTunnelFlood(world, xyz);
				break;
			case Op.LavaSolidify:
				TerrainLinks.Touch(x, z);
				WaterSimulationSync.ApplyLavaSolidify(world, xyz);
				break;
			default:
				world.FlattenHeight(xyz, true, false);
				break;
		}
	}
}
