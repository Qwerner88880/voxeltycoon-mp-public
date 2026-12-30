using System;
using System.Collections;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.AssetManagement;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Моды хоста из Workshop, которых нет у гостя или версия которых другая: подписка на них из
/// окна отказа и ход загрузки.
///
/// Номер мода присылает хост, поэтому название берётся у Steam: игрок видит, на что подписывается, до
/// нажатия, а чужой или удалённый номер подписаться не даёт. Всё — на главном потоке.</summary>
internal sealed class WorkshopMods : IDisposable
{
	internal enum Step
	{
		Checking,
		NotFound,
		Offered,
		Downloading,
		Installed,
		Failed
	}

	internal sealed class Item
	{
		public ulong Id;

		/// <summary>До ответа Steam — название со слов хоста.</summary>
		public string Title;

		/// <summary>Мода нет вовсе; иначе он есть, но другой версии.</summary>
		public bool Missing;

		public Step Step;

		public int Percent;
	}

	// Steam отдаёт описания страницами, больше за один запрос не принимает
	private const int DetailsPerQuery = 50;

	private readonly List<Item> _items;

	private readonly List<object> _calls = new();

	private Callback<DownloadItemResult_t> _downloaded;

	internal WorkshopMods(List<Item> items)
	{
		_items = items;
	}

	internal IReadOnlyList<Item> Items => _items;

	internal bool CanSubscribe => _items.Exists(item => item.Step == Step.Offered || item.Step == Step.Failed)
		&& !_items.Exists(item => item.Step == Step.Checking);

	internal bool Started { get; private set; }

	/// <summary>Загрузка начата и закончена для всех, на кого можно подписаться.</summary>
	internal bool AllInstalled => Started && _items.Exists(item => item.Step == Step.Installed)
		&& _items.TrueForAll(item => item.Step is Step.Installed or Step.NotFound);

	/// <summary>Ключ пака в манифесте хоста: у мода из Workshop это его номер, у локального — имя папки.</summary>
	internal static bool TryParseId(string packKey, out ulong id)
	{
		id = 0;
		return !string.IsNullOrEmpty(packKey) && packKey.Length >= 5
			&& ulong.TryParse(packKey, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out id);
	}

	/// <summary>Перенести итог загрузки в отчёт повторной сверки: моды там те же, а шаги в нём ещё не пройдены.</summary>
	internal static void CarrySteps(IReadOnlyList<Item> from, List<Item> to)
	{
		foreach (var known in from)
		{
			var item = to.Find(left => left.Id == known.Id);
			if (item != null)
			{
				item.Step = known.Step;
			}
		}
	}

	/// <summary>Состояние по флагам Steam. Уже установленный мод ждёт обновления, только если Steam о нём знает.</summary>
	internal static Step StepOf(uint state)
	{
		bool busy = (state & (uint)(EItemState.k_EItemStateDownloading | EItemState.k_EItemStateDownloadPending
			| EItemState.k_EItemStateNeedsUpdate)) != 0;
		return !busy && (state & (uint)EItemState.k_EItemStateInstalled) != 0 ? Step.Installed : Step.Downloading;
	}

	/// <summary>Спросить у Steam, что это за моды.</summary>
	internal void RequestDetails()
	{
		for (int from = 0; from < _items.Count; from += DetailsPerQuery)
		{
			var page = _items.GetRange(from, Math.Min(DetailsPerQuery, _items.Count - from));
			var ids = page.ConvertAll(item => new PublishedFileId_t(item.Id)).ToArray();
			var query = SteamUGC.CreateQueryUGCDetailsRequest(ids, (uint)ids.Length);
			var call = CallResult<SteamUGCQueryCompleted_t>.Create((result, failed) => ReadDetails(page, query, result, failed));
			_calls.Add(call);
			call.Set(SteamUGC.SendQueryUGCRequest(query));
		}
	}

	private static void ReadDetails(List<Item> page, UGCQueryHandle_t query, SteamUGCQueryCompleted_t result, bool failed)
	{
		try
		{
			if (!failed && result.m_eResult == EResult.k_EResultOK)
			{
				for (uint i = 0; i < result.m_unNumResultsReturned; i++)
				{
					if (!SteamUGC.GetQueryUGCResult(query, i, out var details))
					{
						continue;
					}
					var item = page.Find(known => known.Id == details.m_nPublishedFileId.m_PublishedFileId);
					// мод этой же игры, живой и не снятый с публикации
					if (item != null && details.m_eResult == EResult.k_EResultOK && !details.m_bBanned
						&& details.m_nConsumerAppID == SteamUtils.GetAppID())
					{
						item.Title = details.m_rgchTitle;
						item.Step = Step.Offered;
					}
				}
			}
			else
			{
				MpLog.Error($"WORKSHOP: details are unavailable: {(failed ? "no answer from Steam" : result.m_eResult.ToString())}");
			}
		}
		finally
		{
			SteamUGC.ReleaseQueryUGCRequest(query);
			foreach (var item in page)
			{
				if (item.Step == Step.Checking)
				{
					item.Step = Step.NotFound;
					MpLog.Info($"WORKSHOP: item {item.Id} is not available");
				}
			}
		}
	}

	/// <summary>Подписаться на недостающие и обновить устаревшие.</summary>
	internal void SubscribeAll()
	{
		Started = true;
		_downloaded ??= Callback<DownloadItemResult_t>.Create(result => OnDownloaded(result, SteamUtils.GetAppID()));
		foreach (var item in _items)
		{
			if (item.Step is not (Step.Offered or Step.Failed))
			{
				continue;
			}
			item.Step = Step.Downloading;
			item.Percent = 0;
			MpLog.Info($"WORKSHOP: {(item.Missing ? "subscribing to" : "updating")} {item.Id} '{item.Title}'");
			if (!item.Missing)
			{
				Download(item);
				continue;
			}
			var wanted = item;
			var call = CallResult<RemoteStorageSubscribePublishedFileResult_t>.Create((result, failed) =>
			{
				if (failed || result.m_eResult != EResult.k_EResultOK)
				{
					wanted.Step = Step.Failed;
					MpLog.Error($"WORKSHOP: subscribing to {wanted.Id} failed: {(failed ? "no answer from Steam" : result.m_eResult.ToString())}");
					return;
				}
				Download(wanted);
			});
			_calls.Add(call);
			call.Set(SteamUGC.SubscribeItem(new PublishedFileId_t(item.Id)));
		}
	}

	private static void Download(Item item)
	{
		// без этого Steam откладывает загрузку, пока игра запущена
		if (!SteamUGC.DownloadItem(new PublishedFileId_t(item.Id), bHighPriority: true))
		{
			item.Step = Step.Failed;
			MpLog.Error($"WORKSHOP: Steam refused to download {item.Id}");
		}
	}

	/// <summary>Steam закончил загрузку. Об ошибке он говорит только здесь: в состоянии мода остаётся «ждёт
	/// обновления», и строка вечно показывала бы загрузку, а кнопка не нажималась. Успех видит Refresh.</summary>
	internal void OnDownloaded(DownloadItemResult_t result, AppId_t game)
	{
		if (result.m_unAppID != game || result.m_eResult == EResult.k_EResultOK)
		{
			return;
		}
		var item = _items.Find(known => known.Id == result.m_nPublishedFileId.m_PublishedFileId);
		if (item?.Step != Step.Downloading)
		{
			return;
		}
		item.Step = Step.Failed;
		MpLog.Error($"WORKSHOP: downloading {item.Id} failed: {result.m_eResult} ({(int)result.m_eResult})");
	}

	/// <summary>Обновить ход загрузки. Пока Steam не ответил на подписку, мода в его состоянии нет вовсе.</summary>
	internal void Refresh()
	{
		foreach (var item in _items)
		{
			if (item.Step != Step.Downloading)
			{
				continue;
			}
			var id = new PublishedFileId_t(item.Id);
			uint state = SteamUGC.GetItemState(id);
			if (state == 0)
			{
				continue;
			}
			item.Step = StepOf(state);
			if (item.Step == Step.Downloading && SteamUGC.GetItemDownloadInfo(id, out ulong done, out ulong total) && total > 0)
			{
				item.Percent = (int)(done * 100 / total);
			}
		}
	}

	/// <summary>Начатые загрузки Steam продолжит сам.</summary>
	public void Dispose()
	{
		_downloaded?.Dispose();
		_downloaded = null;
	}

	internal static void OpenPage(ulong id)
	{
		SteamWorkshopHelper.OpenItemUrl(id);
	}

	/// <summary>Перечитать список модов игры. Она делает это сама на каждый установленный мод, но несколько
	/// подряд накладываются друг на друга и оставляют в списке повторы.</summary>
	internal static void ReloadPacks(Action done)
	{
		// объект отдельный: закрытое на полпути окно оборвало бы чтение, и список остался бы неполным
		var root = new GameObject("VTMP_PackReload");
		UnityEngine.Object.DontDestroyOnLoad(root);
		root.AddComponent<PackReload>().Run(done);
	}

	private sealed class PackReload : MonoBehaviour
	{
		internal void Run(Action done)
		{
			StartCoroutine(Reload(done));
		}

		private IEnumerator Reload(Action done)
		{
			var manager = LazyManager<PackManager>.Current;
			// чтения самой игры начинаются с задержкой после последнего мода
			float quietSince = Time.unscaledTime;
			while (Time.unscaledTime - quietSince < 2f)
			{
				if (manager.Loading)
				{
					quietSince = Time.unscaledTime;
				}
				yield return null;
			}
			yield return manager.Load();
			Destroy(gameObject);
			done();
		}
	}
}
