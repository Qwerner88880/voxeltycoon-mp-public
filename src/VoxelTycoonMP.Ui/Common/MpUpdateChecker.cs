using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

// Проверка новой версии по version.json в публичном репозитории. Сеть — только в фоне;
// результат кладётся в SharedState, а UI забирает его в Tick() из OnUpdate главного меню
// или окна настроек. Никаких токенов и данных игрока не отправляется.
internal sealed class MpUpdateManifest
{
	public string Version = "";

	public int Protocol;
}

internal static class MpUpdateChecker
{
	internal const string WorkshopUrl = "https://steamcommunity.com/sharedfiles/filedetails/?id=3821840070";

	internal const string VersionFileUrl = "https://raw.githubusercontent.com/Qwerner88880/voxeltycoon-mp-public/main/version.json";

	private const string LineKey = "0.89";

	private const string KeyPrefix = "VTMP.UpdateCheck." + LineKey + ".";

	private const string StatusKey = KeyPrefix + "Status";

	private const string RevisionKey = KeyPrefix + "Revision";

	private const string HandledRevisionKey = KeyPrefix + "HandledRevision";

	private const string LatestVersionKey = KeyPrefix + "LatestVersion";

	private const string LatestProtocolKey = KeyPrefix + "LatestProtocol";

	private const string ErrorKey = KeyPrefix + "Error";

	private const string PrefLastCheckedTicks = KeyPrefix + "LastCheckedTicks";

	private const string PrefLatestVersion = KeyPrefix + "CachedLatestVersion";

	private const string PrefLatestProtocol = KeyPrefix + "CachedLatestProtocol";

	private const string PrefNotifiedVersion = KeyPrefix + "NotifiedVersion";

	private const long CacheTicks = 6L * TimeSpan.TicksPerHour;

	internal static string LatestVersion
	{
		get
		{
			string shared = SharedState.Get<string>(LatestVersionKey);
			return string.IsNullOrEmpty(shared) ? PlayerPrefs.GetString(PrefLatestVersion, "") : shared;
		}
	}

	internal static int LatestProtocol
	{
		get
		{
			int shared = SharedState.Get<int>(LatestProtocolKey);
			return shared != 0 ? shared : PlayerPrefs.GetInt(PrefLatestProtocol, 0);
		}
	}

	internal static bool IsChecking => SharedState.Get<string>(StatusKey) == "checking";

	internal static bool HasFailed => SharedState.Get<string>(StatusKey) == "failed";

	internal static int Revision => SharedState.Get<int>(RevisionKey);

	internal static void EnsureAutomaticCheck()
	{
		if (LiveTest.Active || IsChecking)
		{
			return;
		}
		long now = DateTime.UtcNow.Ticks;
		if (long.TryParse(PlayerPrefs.GetString(PrefLastCheckedTicks, ""), NumberStyles.Integer,
				CultureInfo.InvariantCulture, out long last) && last <= now && now - last < CacheTicks)
		{
			return;
		}
		StartCheck();
	}

	internal static bool CheckNow()
	{
		if (LiveTest.Active || IsChecking)
		{
			return false;
		}
		return StartCheck();
	}

	private static bool StartCheck()
	{
		try
		{
			SharedState.Set(StatusKey, "checking");
			SharedState.Set(ErrorKey, "");
			BumpRevision();
			ThreadPool.QueueUserWorkItem(FetchOnPool);
			return true;
		}
		catch (Exception ex)
		{
			SharedState.Set(StatusKey, "failed");
			SharedState.Set(ErrorKey, ex.Message);
			BumpRevision();
			MpLog.Info($"Update check start failed: {ex.Message}");
			return false;
		}
	}

	private static void FetchOnPool(object state)
	{
		try
		{
			var manifest = ParseManifestForLine(FetchManifest(), LineKey);
			SharedState.Set(LatestVersionKey, manifest.Version);
			SharedState.Set(LatestProtocolKey, manifest.Protocol);
			SharedState.Set(ErrorKey, "");
			SharedState.Set(StatusKey, "done");
		}
		catch (Exception ex)
		{
			SharedState.Set(ErrorKey, ex.Message);
			SharedState.Set(StatusKey, "failed");
			MpLog.Info($"Update check failed: {ex.Message}");
		}
		BumpRevision();
	}

	private static string FetchManifest()
	{
		ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
		var request = (HttpWebRequest)WebRequest.Create(VersionFileUrl);
		request.Method = "GET";
		request.Timeout = 6000;
		request.ReadWriteTimeout = 6000;
		request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
		request.UserAgent = "VoxelTycoonMP/" + MpLog.ModVersion;
		request.Accept = "application/json";
		using (var response = (HttpWebResponse)request.GetResponse())
		using (var stream = response.GetResponseStream())
		using (var reader = new StreamReader(stream, Encoding.UTF8))
		{
			return reader.ReadToEnd();
		}
	}

	internal static MpUpdateManifest ParseManifest(string json)
	{
		var root = JObject.Parse(json ?? "");
		string version = ((string)root["version"] ?? "").Trim();
		if (version.Length == 0 || !TryParseVersion(version, out _))
		{
			throw new FormatException("version.json has no valid version");
		}
		int protocol = root["protocol"] != null ? (int)root["protocol"] : MpLog.Version;
		return new MpUpdateManifest { Version = version, Protocol = protocol };
	}

	// Общий version.json main: 0.89 читает только свою запись, а корневые
	// version/protocol остаются для 0.90. Нет записи — обновлений нет.
	internal static MpUpdateManifest ParseManifestForLine(string json, string line)
	{
		var root = JObject.Parse(json ?? "");
		JObject entry = (root["lines"] as JObject)?[line] as JObject;
		if (entry == null)
		{
			return new MpUpdateManifest();
		}
		string version = ((string)entry["version"] ?? "").Trim();
		if (version.Length == 0 || !TryParseVersion(version, out _))
		{
			throw new FormatException("version.json has no valid version");
		}
		int protocol = entry["protocol"] != null ? (int)entry["protocol"] : MpLog.Version;
		return new MpUpdateManifest { Version = version, Protocol = protocol };
	}

	internal static int CompareVersions(string left, string right)
	{
		if (!TryParseVersion(left, out int[] a) || !TryParseVersion(right, out int[] b))
		{
			return string.CompareOrdinal(left ?? "", right ?? "");
		}
		int count = Math.Max(a.Length, b.Length);
		for (int i = 0; i < count; i++)
		{
			int x = i < a.Length ? a[i] : 0;
			int y = i < b.Length ? b[i] : 0;
			if (x != y)
			{
				return x > y ? 1 : -1;
			}
		}
		return 0;
	}

	private static bool TryParseVersion(string value, out int[] parts)
	{
		parts = null;
		if (string.IsNullOrWhiteSpace(value))
		{
			return false;
		}
		string text = value.Trim();
		if (text[0] == 'v' || text[0] == 'V')
		{
			text = text.Substring(1);
		}
		if (text.Length == 0)
		{
			return false;
		}
		string[] pieces = text.Split('.');
		var result = new int[pieces.Length];
		for (int i = 0; i < pieces.Length; i++)
		{
			if (!int.TryParse(pieces[i], NumberStyles.None, CultureInfo.InvariantCulture, out result[i]) || result[i] < 0)
			{
				return false;
			}
		}
		parts = result;
		return true;
	}

	internal static bool IsNewerAvailable(out bool protocolMismatch)
	{
		var manifest = new MpUpdateManifest { Version = LatestVersion, Protocol = LatestProtocol };
		return IsNewerAvailable(manifest, MpLog.ModVersion, MpLog.Version, out protocolMismatch);
	}

	internal static bool IsNewerAvailable(MpUpdateManifest manifest, string currentVersion, int currentProtocol,
		out bool protocolMismatch)
	{
		protocolMismatch = false;
		string latest = manifest?.Version ?? "";
		if (string.IsNullOrEmpty(latest))
		{
			return false;
		}
		bool newer = CompareVersions(latest, currentVersion) > 0;
		int protocol = manifest.Protocol;
		protocolMismatch = newer && protocol != 0 && protocol != currentProtocol;
		return newer;
	}

	// Вызывать из OnUpdate на главном потоке. Забирает результат фоновой проверки,
	// обновляет кэш и один раз показывает уведомление о новой версии.
	internal static bool Tick(bool showToast)
	{
		if (LiveTest.Active)
		{
			return false;
		}
		int revision = Revision;
		if (revision == SharedState.Get<int>(HandledRevisionKey))
		{
			return false;
		}
		SharedState.Set(HandledRevisionKey, revision);
		string status = SharedState.Get<string>(StatusKey);
		if (status == "done")
		{
			string latest = SharedState.Get<string>(LatestVersionKey) ?? "";
			int protocol = SharedState.Get<int>(LatestProtocolKey);
			PlayerPrefs.SetString(PrefLastCheckedTicks, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
			PlayerPrefs.SetString(PrefLatestVersion, latest);
			PlayerPrefs.SetInt(PrefLatestProtocol, protocol);
			bool newer = IsNewerAvailable(out bool protocolMismatch);
			bool notify = showToast && newer && PlayerPrefs.GetString(PrefNotifiedVersion, "") != latest;
			if (notify)
			{
				PlayerPrefs.SetString(PrefNotifiedVersion, latest);
			}
			PlayerPrefs.Save();
			if (notify)
			{
				MpCornerNotifications.ShowUpdateAvailable(latest, protocolMismatch);
			}
			return true;
		}
		if (status == "failed")
		{
			PlayerPrefs.SetString(PrefLastCheckedTicks, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
			PlayerPrefs.Save();
			return true;
		}
		return false;
	}

	private static void BumpRevision()
	{
		lock (typeof(MpUpdateChecker))
		{
			SharedState.Set(RevisionKey, SharedState.Get<int>(RevisionKey) + 1);
		}
	}
}
