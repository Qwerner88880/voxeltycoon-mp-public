using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Deposits;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Права компаний на месторождения (режим раздельных компаний): у каждой компании
/// 3 места под добывающие здания на месторождение, ещё до 3 мест докупается (500k, 1M, 1.5M
/// по порядку), каждая покупка расширяет месторождение на 3 клетки. Состояние хранится в
/// сейве (WorldExtension) и рассылается клиентам вместе с наукой (CompanyResearchSync).</summary>
public static class DepositClaims
{
	public const int BaseSlots = 3;

	public const int MaxPurchases = 3;

	public const int RadiusStep = 3;

	/// <summary>Запас вокруг месторождения, где другие постройки запрещены.</summary>
	public const int ClearanceCells = 5;

	/// <summary>Цена первой покупки во внутренних деньгах игры (доллары). Показ в валюте
	/// игрока делает сама игра через UIFormat.Money — отдельной конвертации не нужно.</summary>
	public const double BasePrice = 500000.0;

	private static readonly object Gate = new();

	private sealed class State
	{
		public Dictionary<int, Dictionary<string, int>> Purchases = new();

		public Dictionary<int, LastPurchase> Last = new();
	}

	private static readonly PartyData<State> Party = new(Gate);

	public sealed class LastPurchase
	{
		public string CompanyGuid;

		public double Price;

		public double Day;
	}

	private sealed class Persisted
	{
		public Dictionary<int, Dictionary<string, int>> P = new();

		public Dictionary<int, LastPurchase> L = new();
	}

	/// <summary>Правила действуют только в режиме раздельных компаний («соревнование»).</summary>
	public static bool Active => CompanyRegistry.IsSeparate;

	public static int PurchasesOf(int depositId, string companyGuid)
	{
		if (string.IsNullOrEmpty(companyGuid))
		{
			return 0;
		}
		lock (Gate)
		{
			return Party.Current.Purchases.TryGetValue(depositId, out var byCompany) && byCompany.TryGetValue(companyGuid, out int count)
				? count
				: 0;
		}
	}

	public static int TotalPurchases(int depositId)
	{
		lock (Gate)
		{
			int total = 0;
			if (Party.Current.Purchases.TryGetValue(depositId, out var byCompany))
			{
				foreach (var pair in byCompany)
				{
					total += pair.Value;
				}
			}
			return total;
		}
	}

	public static int SlotsOf(int depositId, string companyGuid)
	{
		return BaseSlots + PurchasesOf(depositId, companyGuid);
	}

	public static bool CanPurchase(int depositId, string companyGuid)
	{
		return PurchasesOf(depositId, companyGuid) < MaxPurchases;
	}

	/// <summary>Цена следующей покупки этой компании: 500k, 1M, 1.5M.</summary>
	public static double NextPrice(int depositId, string companyGuid)
	{
		return BasePrice * (PurchasesOf(depositId, companyGuid) + 1);
	}

	public static float ExtraRadius(int depositId)
	{
		return RadiusStep * TotalPurchases(depositId);
	}

	public static float ZoneRadius(Deposit deposit)
	{
		return deposit.Radius + ExtraRadius(deposit.Id);
	}

	/// <summary>Радиус запретной зоны: месторождение (с расширениями) + запас.</summary>
	public static float ForbiddenRadius(Deposit deposit)
	{
		return ZoneRadius(deposit) + ClearanceCells;
	}

	/// <summary>Клетка (центр клетки) внутри зоны месторождения — той же метрикой, что
	/// Deposit.CloseEnough (расстояние в плоскости XZ).</summary>
	public static bool InZone(Deposit deposit, int cellX, int cellZ)
	{
		float dx = deposit.Position.X - cellX;
		float dz = deposit.Position.Z - cellZ;
		float radius = ForbiddenRadius(deposit);
		return dx * dx + dz * dz <= radius * radius;
	}

	public static LastPurchase LastOf(int depositId)
	{
		lock (Gate)
		{
			return Party.Current.Last.TryGetValue(depositId, out var last) ? last : null;
		}
	}

	public static void RecordPurchase(int depositId, string companyGuid, double price = 0.0)
	{
		if (string.IsNullOrEmpty(companyGuid))
		{
			return;
		}
		lock (Gate)
		{
			Party.Current.Last[depositId] = new LastPurchase { CompanyGuid = companyGuid, Price = price, Day = ContractRegistry.NowDays() };
			if (!Party.Current.Purchases.TryGetValue(depositId, out var byCompany))
			{
				byCompany = new Dictionary<string, int>();
				Party.Current.Purchases[depositId] = byCompany;
			}
			byCompany.TryGetValue(companyGuid, out int count);
			byCompany[companyGuid] = count + 1;
		}
	}

	/// <summary>Стабильный отпечаток покупок мест (порядок словарей не важен).</summary>
	public static long Fingerprint()
	{
		lock (Gate)
		{
			long hash = 19;
			var depositIds = new List<int>(Party.Current.Purchases.Keys);
			depositIds.Sort();
			foreach (int depositId in depositIds)
			{
				var byCompany = Party.Current.Purchases[depositId];
				var guids = new List<string>(byCompany.Keys);
				guids.Sort(StringComparer.Ordinal);
				foreach (string guid in guids)
				{
					hash = hash * 31 + depositId;
					hash = hash * 31 + PositionBinary.Fnv1a(guid).GetHashCode();
					hash = hash * 31 + byCompany[guid];
				}
			}
			return hash;
		}
	}

	public static string SnapshotJson()
	{
		lock (Gate)
		{
			return JsonConvert.SerializeObject(new Persisted { P = Party.Current.Purchases, L = Party.Current.Last });
		}
	}

	public static void LoadFromJson(string json)
	{
		try
		{
			var loaded = new Dictionary<int, Dictionary<string, int>>();
			var lastLoaded = new Dictionary<int, LastPurchase>();
			if (!string.IsNullOrEmpty(json))
			{
				var token = Newtonsoft.Json.Linq.JToken.Parse(json);
				if (token is Newtonsoft.Json.Linq.JObject root && root["P"] != null)
				{
					var persisted = token.ToObject<Persisted>() ?? new Persisted();
					loaded = persisted.P ?? loaded;
					lastLoaded = persisted.L ?? lastLoaded;
				}
				else
				{
					loaded = token.ToObject<Dictionary<int, Dictionary<string, int>>>() ?? loaded;
				}
			}
			lock (Gate)
			{
				Party.Current.Purchases = loaded;
				Party.Current.Last = lastLoaded;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"DepositClaims.LoadFromJson failed: {ex.Message}");
		}
	}

	public static void Clear()
	{
		Party.Reset();
	}
}

/// <summary>Проверки построек и путей против зон месторождений и лимита мест.</summary>
public static class DepositRules
{
	public static bool IsExtractor(Building building)
	{
		var mine = building as Mine;
		return mine != null && mine.SharedData != null && mine.SharedData.RequiresDeposit;
	}

	/// <summary>Инфраструктура добычи, разрешённая в зоне: без неё шахту нельзя соединить с
	/// хранилищем (конвейеры, трубы, их коннекторы и операторы).</summary>
	public static bool IsExtractionInfrastructure(Building building)
	{
		return building is VoxelTycoon.Tracks.Conveyors.Conveyor
			|| building is VoxelTycoon.Tracks.Pipes.Pipe
			|| building is VoxelTycoon.Tracks.Conveyors.ConveyorConnector
			|| building is ConveyorOperator;
	}

	public static string GuidOf(Company company)
	{
		return company == null ? null : CompanyRegistry.ByGameId(company.Id)?.Guid;
	}

	/// <summary>Точный подсчёт добывающих зданий компании на месторождении — для
	/// авторитетной валидации на хосте и призрака у клиента. Кэш на секунду убран:
	/// он пропускал серию быстрых BuildIntent поверх купленного лимита.</summary>
	public static int CountExtractorsExact(int depositId, Company company)
	{
		if (company == null)
		{
			return 0;
		}
		int count = 0;
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var mine = buildings[i] as Mine;
			if (mine != null && mine.IsBuilt && mine.Company != null && mine.Deposit != null
				&& mine.Deposit.Id == depositId && mine.Company.Id == company.Id)
			{
				count++;
			}
		}
		return count;
	}

	/// <summary>Сводка для окна: компании → число добывающих зданий на месторождении.</summary>
	public static Dictionary<int, int> ExtractorsByCompany(int depositId)
	{
		var result = new Dictionary<int, int>();
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var mine = buildings[i] as Mine;
			if (mine != null && mine.IsBuilt && mine.Company != null && mine.Deposit != null && mine.Deposit.Id == depositId)
			{
				result.TryGetValue(mine.Company.Id, out int count);
				result[mine.Company.Id] = count + 1;
			}
		}
		return result;
	}

	/// <summary>Добыто за всё время зданиями компаний на месторождении (по счётчикам шахт
	/// на этой стороне; у клиента значения приходят вместе с состоянием производства).</summary>
	public static Dictionary<int, int> MinedByCompany(int depositId)
	{
		var result = new Dictionary<int, int>();
		var buildings = LazyManager<BuildingManager>.Current.GetAll();
		for (int i = 0; i < buildings.Count; i++)
		{
			var mine = buildings[i] as Mine;
			if (mine != null && mine.IsBuilt && mine.Company != null && mine.Deposit != null && mine.Deposit.Id == depositId)
			{
				result.TryGetValue(mine.Company.Id, out int total);
				result[mine.Company.Id] = total + mine.ResourcesMinedCounter.Lifetime;
			}
		}
		return result;
	}

	/// <summary>Причина отказа или null. building — призрак или прототип рецепта; cells —
	/// клетки под постройкой; company — кто строит.</summary>
	public static string CheckBuilding(Building building, IEnumerable<Xyz> cells, Company company)
	{
		try
		{
			if (!DepositClaims.Active || building == null || cells == null)
			{
				return null;
			}
			var depositManager = Manager<DepositManager>.Current;
			if (depositManager == null)
			{
				return null;
			}
			var deposits = depositManager.GetAll();
			if (deposits.Count == 0)
			{
				return null;
			}
			Deposit zoneDeposit = null;
			foreach (var cell in cells)
			{
				for (int i = 0; i < deposits.Count && zoneDeposit == null; i++)
				{
					if (deposits[i] != null && DepositClaims.InZone(deposits[i], cell.X, cell.Z))
					{
						zoneDeposit = deposits[i];
					}
				}
				if (zoneDeposit != null)
				{
					break;
				}
			}
			if (zoneDeposit == null)
			{
				return null;
			}
			if (IsExtractionInfrastructure(building))
			{
				return null;
			}
			if (!IsExtractor(building))
			{
				return "deposit_zone_forbidden";
			}
			// добывающее здание: место под него считается на то месторождение, к которому
			// оно привяжется (то же правило поиска, что у самой шахты)
			Deposit bound = null;
			foreach (var cell in cells)
			{
				bound = depositManager.Find(cell);
				if (bound != null)
				{
					break;
				}
			}
			bound ??= zoneDeposit;
			string guid = GuidOf(company);
			if (string.IsNullOrEmpty(guid))
			{
				return null;
			}
			if (CountExtractorsExact(bound.Id, company) >= DepositClaims.SlotsOf(bound.Id, guid))
			{
				return "deposit_slots_full";
			}
			return null;
		}
		catch (Exception swallowed)
		{
			// проверка не должна запирать стройку при своём сбое
			MpLog.Swallowed("DepositRules.CheckBuilding", swallowed);
			return null;
		}
	}

	/// <summary>Путь (дорога/рельс; конвейер и труба — инфраструктура добычи) внутри зоны.</summary>
	public static string CheckTrackCells(TrackKind kind, IEnumerable<Xyz> cells)
	{
		try
		{
			if (!DepositClaims.Active || kind == TrackKind.Conveyor || kind == TrackKind.Pipe || cells == null)
			{
				return null;
			}
			var depositManager = Manager<DepositManager>.Current;
			if (depositManager == null)
			{
				return null;
			}
			var deposits = depositManager.GetAll();
			if (deposits.Count == 0)
			{
				return null;
			}
			foreach (var cell in cells)
			{
				for (int i = 0; i < deposits.Count; i++)
				{
					if (deposits[i] != null && DepositClaims.InZone(deposits[i], cell.X, cell.Z))
					{
						return "deposit_zone_forbidden";
					}
				}
			}
			return null;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("DepositRules.CheckTrackCells", swallowed);
			return null;
		}
	}

	/// <summary>Клетки под призраком/зданием (позиция + размер, минимум 1x1).</summary>
	public static List<Xyz> FootprintOf(Building building)
	{
		var cells = new List<Xyz>();
		var position = building.Position;
		var size = building.Size;
		for (int i = 0; i < Math.Max(1, size.X); i++)
		{
			for (int j = 0; j < Math.Max(1, size.Z); j++)
			{
				cells.Add(new Xyz(position.X + i, position.Y, position.Z + j));
			}
		}
		return cells;
	}
}
