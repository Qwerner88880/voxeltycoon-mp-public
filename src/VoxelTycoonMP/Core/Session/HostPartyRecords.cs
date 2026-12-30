using System;
using System.Collections.Generic;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

/// <summary>Что хост помнит о партии между запусками: авторы построек, личности гостей, хвост
/// летописи и политика автозамены. Возвращается из меты сейва при начале хостинга.</summary>
internal static class HostPartyRecords
{
	internal static void Restore()
	{
		// host-only персистентность ниже — только при привязке меты к слоту сейва: без файла
		// Current*-снимки ещё содержали бы прошлый мир процесса. Каскад тот же, что в
		// ModEntry.LoadPartyRulesOnWorldStart (обоснование «слот — первый источник» — там): MetaSaveFilename читает
		// те же чистые геттеры в тот же момент и даёт то же имя слота
		string saveFilename = Permissions.MetaSaveFilename;
		if (!string.IsNullOrEmpty(saveFilename))
		{
			try
			{
				var authorshipEntries = MpMeta.CurrentAuthorship?.Entries;
				var authorRecords = new List<AuthorshipRegistry.AuthorRecord>();
				if (authorshipEntries != null)
				{
					foreach (var authorship in authorshipEntries)
					{
						if (authorship != null && !string.IsNullOrEmpty(authorship.ObjectKey))
						{
							authorRecords.Add(new AuthorshipRegistry.AuthorRecord
							{
								ObjectKey = authorship.ObjectKey,
								AuthorGuid = authorship.AuthorGuid ?? "",
								AtUtcTicks = authorship.AtUtcTicks
							});
						}
					}
				}
				AuthorshipRegistry.LoadFrom(authorRecords);
				if (authorRecords.Count > 0)
				{
					MpLog.Info($"AUTHORSHIP: {authorRecords.Count} записей загружено из меты мира");
				}
				// старый мир без записей авторства: владелец компании — автор её
				// существующих построек и машин (бейдж «кто построил» не должен
				// молча писать «Автор не записан» на станции/депо из сейва)
				AuthorshipBackfill.Run();
				// персистентные привязки steamId→guid (схема 3): без них первый входящий
				// после рестарта успевал заявить GUID жертвы своим — закрепление
				// SteamIdentityRegistry жило только в памяти процесса
				try
				{
					SteamIdentityRegistry.LoadPersisted(MpMeta.CurrentIdentities?.Entries);
				}
				catch (Exception identityError)
				{
					MpLog.Error($"HostPartyRecords identities: {identityError.Message}");
				}
			}
			catch (Exception ex)
			{
				MpLog.Error($"HostPartyRecords authorship: {ex.Message}");
			}
			// roadmap-персистентность: хвост летописи (идемпотентно по EventId) и
			// per-company политика автозамены
			try
			{
				var chronicleTail = MpMeta.CurrentChronicleEvents;
				if (chronicleTail != null)
				{
					for (int c = 0; c < chronicleTail.Count; c++)
					{
						Chronicle.Apply(chronicleTail[c]);
					}
					if (chronicleTail.Count > 0)
					{
						MpLog.Info($"CHRONICLE: {chronicleTail.Count} событий восстановлено из меты");
					}
				}
			}
			catch (Exception exChron)
			{
				MpLog.Error($"Chronicle meta restore: {exChron.Message}");
			}
			try
			{
				ReplacementPolicy.LoadFromJson(MpMeta.CurrentReplacementPoliciesJson);
			}
			catch (Exception exRepl)
			{
				MpLog.Error($"ReplacementPolicy meta restore: {exRepl.Message}");
			}
		}
	}}
