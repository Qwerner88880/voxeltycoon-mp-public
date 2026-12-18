using System;
using System.Collections.Generic;
using System.Text;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Отпечатки состояния мода для сверки хост ↔ клиент. Ездят в том же 30-секундном
/// сообщении BuildingFleet, что и хеш зданий; при расхождении клиент пишет в лог, ЧТО именно
/// разошлось (раньше был только общий «hash mismatch» по зданиям, а лицензии, места на
/// месторождениях, контракты и авторство расходились молча).</summary>
public static class StateFingerprint
{
	public static Dictionary<string, long> Compute()
	{
		return ComputeWith(CountFreeEnds());
	}

	/// <summary>Отпечатки данных (дёшево) + уже посчитанное число свободных концов путей.</summary>
	public static Dictionary<string, long> ComputeWith(long ends)
	{
		return new Dictionary<string, long>
		{
			["lic"] = Licenses(),
			["dep"] = DepositClaims.Fingerprint(),
			["ctr"] = ContractRegistry.Fingerprint(),
			["aut"] = AuthorshipRegistry.Count,
			["ends"] = ends
		};
	}

	public static long CountEnds()
	{
		return CountFreeEnds();
	}

	public static string Serialize(Dictionary<string, long> values)
	{
		var sb = new StringBuilder();
		foreach (string key in values.Keys)
		{
			if (sb.Length > 0)
			{
				sb.Append(';');
			}
			sb.Append(key).Append('=').Append(values[key]);
		}
		return sb.ToString();
	}

	public static Dictionary<string, long> Parse(string text)
	{
		var result = new Dictionary<string, long>();
		if (string.IsNullOrEmpty(text))
		{
			return result;
		}
		foreach (string part in text.Split(';'))
		{
			int eq = part.IndexOf('=');
			if (eq > 0 && long.TryParse(part.Substring(eq + 1), out long value))
			{
				result[part.Substring(0, eq)] = value;
			}
		}
		return result;
	}

	/// <summary>Ключи групп, по которым отпечаток клиента не совпал с хостовым. local — уже
	/// посчитанный локальный отпечаток: Compute() обходит все здания (свободные концы), поэтому
	/// одна сверка зовёт его один раз и делит результат между Diff и DiffKeys.</summary>
	public static List<string> DiffKeys(string hostText, Dictionary<string, long> local)
	{
		var keys = new List<string>();
		var host = Parse(hostText);
		if (host.Count == 0)
		{
			return keys;
		}
		foreach (var pair in host)
		{
			if (local.TryGetValue(pair.Key, out long mine) && mine != pair.Value)
			{
				keys.Add(pair.Key);
			}
		}
		return keys;
	}

	/// <summary>Клиент: сверка с отпечатком хоста. Возвращает список расхождений для лога.
	/// local — уже посчитанный локальный отпечаток (см. DiffKeys).</summary>
	public static List<string> Diff(string hostText, Dictionary<string, long> local)
	{
		var host = Parse(hostText);
		var diffs = new List<string>();
		if (host.Count == 0)
		{
			return diffs;
		}
		foreach (var pair in host)
		{
			if (local.TryGetValue(pair.Key, out long mine) && mine != pair.Value)
			{
				diffs.Add($"{pair.Key}: host={pair.Value} local={mine}");
			}
		}
		return diffs;
	}

	private static long Licenses()
	{
		long hash = 17;
		var snapshot = CompanyRegions.Snapshot();
		var companies = new List<string>(snapshot.Keys);
		companies.Sort(StringComparer.Ordinal);
		foreach (string guid in companies)
		{
			hash = hash * 31 + PositionBinary.Fnv1a(guid).GetHashCode();
			var regions = snapshot[guid];
			regions.Sort();
			foreach (int regionId in regions)
			{
				hash = hash * 31 + regionId;
			}
		}
		return hash;
	}

	/// <summary>Первые свободные концы путей текстом (для лога при расхождении «ends»):
	/// «тип#ассет@x,y,z conn=i» — по ним видно, какие именно куски не соединились.</summary>
	public static string DescribeFreeEnds(int max)
	{
		try
		{
			var sb = new StringBuilder();
			int shown = 0;
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count && shown < max; i++)
			{
				var track = buildings[i] as Track;
				// Парентленные куски (embedded-дети депо/станций) — часть родительского
				// здания: хост держит их детьми игры, гость достраивает standalone и
				// парентит (EnsureEmbeddedTracksBuilt). У гостя они зарегистрированы в
				// BuildingManager и давали +2 свободных конца после постройки депо
				// (STATE-CHECK ends host=71 local=73, живой late5 15.12); FreeEndHeal и
				// WorldZones.IsTracked их уже не считают.
				if (track == null || !track.IsBuilt || track.Parent != null)
				{
					continue;
				}
				for (int c = 0; c < track.ConnectionCount && shown < max; c++)
				{
					var connection = track.GetConnection(c);
					if (connection != null && !connection.IsConnected)
					{
						if (sb.Length > 0)
						{
							sb.Append("; ");
						}
						var pos = track.Position;
						sb.Append(track.GetType().Name).Append('#').Append(track.AssetId).Append('@')
							.Append(pos.X).Append(',').Append(pos.Y).Append(',').Append(pos.Z).Append(" conn=").Append(c);
						shown++;
					}
				}
			}
			return sb.ToString();
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StateFingerprint.DescribeFreeEnds", swallowed);
			return "?";
		}
	}

	/// <summary>Число свободных концов путей: кусок есть, а соединения нет — именно то, чего не
	/// видит хеш зданий («дорога не соединяется»).</summary>
	private static long CountFreeEnds()
	{
		try
		{
			long ends = 0;
			var buildings = LazyManager<BuildingManager>.Current.GetAll();
			for (int i = 0; i < buildings.Count; i++)
			{
				var track = buildings[i] as Track;
				// тот же набор, что у DescribeFreeEnds/FreeEndHeal: парентленные
				// embedded-куски не самостоятельные пути сверки
				if (track == null || !track.IsBuilt || track.Parent != null)
				{
					continue;
				}
				for (int c = 0; c < track.ConnectionCount; c++)
				{
					var connection = track.GetConnection(c);
					if (connection != null && !connection.IsConnected)
					{
						ends++;
					}
				}
			}
			return ends;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("StateFingerprint.CountFreeEnds", swallowed);
			return -1;
		}
	}
}
