using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using VoxelTycoon.Serialization;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Данные мода внутри сейва игры: id мира, компании, исследования, лицензии, авторство.
public static class WorldExtension
{
	public static class Pending
	{
		public static bool HasData;

		public static string WorldId;

		public static long CheckpointId;

		public static long BaseWorldSeq;

		public static string Mode;

		public static List<CompanyRecord> Companies;

		public static List<PlayerBinding> Bindings;

		public static List<KeyValuePair<int, string>> Routes;

		public static string ResearchJson;

		public static string ResearchProgressJson;

		public static string ResearchBaseJson;

		public static string RegionsJson;

		public static string DepositSlotsJson;

		public static string ContractsJson;
	}

	private const int SchemaVersion = 6;

	public static void ResetPending()
	{
		Pending.HasData = false;
		Pending.WorldId = null;
		Pending.CheckpointId = 0;
		Pending.BaseWorldSeq = 0;
		Pending.Mode = null;
		Pending.Companies = null;
		Pending.Bindings = null;
		Pending.Routes = null;
		Pending.ResearchJson = null;
		Pending.ResearchProgressJson = null;
		Pending.ResearchBaseJson = null;
		Pending.RegionsJson = null;
		Pending.DepositSlotsJson = null;
		Pending.ContractsJson = null;
	}

	public static void Write(StateBinaryWriter writer)
	{
		try
		{
			string worldInstanceId = MultiplayerState.WorldInstanceId;
			if (string.IsNullOrEmpty(worldInstanceId))
			{
				worldInstanceId = MultiplayerState.WorldInstanceId = Guid.NewGuid().ToString("N");
			}
			long ticks = DateTime.UtcNow.Ticks;
			long worldSeq = OperationStreams.WorldSeq;
			string mode = CompanyRegistry.Mode;
			using var stream = new MemoryStream();
			var stateWriter = new StateBinaryWriter(stream, true);
			try
			{
				stateWriter.WriteInt(SchemaVersion);
				stateWriter.WriteString(worldInstanceId);
				stateWriter.WriteLong(ticks);
				stateWriter.WriteLong(worldSeq);
				stateWriter.WriteString(mode);
				stateWriter.WriteString(MpJson.Serialize(CompanyRegistry.Companies));
				// VT205-01: сырой PlayerIdentityGuid — креденшал личности (non-Steam), и
				// передаваемый гостю снимок не должен его содержать. Хост-слот пишется
				// первым обычным сейвом (TransferPrivacy.Active=false) и остаётся полным;
				// своя привязка приходит гостю CompanyAssignment-снапшотом.
				var bindingsForSave = TransferPrivacy.Active
					? new List<PlayerBinding>()
					: CompanyRegistry.Bindings;
				stateWriter.WriteString(MpJson.Serialize(bindingsForSave));
				stateWriter.WriteString(MpJson.Serialize(RouteOwnership.Snapshot()));
				stateWriter.WriteString(MpJson.Serialize(CompanyResearch.Snapshot()));
				stateWriter.WriteString(MpJson.Serialize(CompanyResearch.InheritanceBase));
				stateWriter.WriteString(MpJson.Serialize(CompanyResearch.ProgressSnapshot()));
				stateWriter.WriteString(MpJson.Serialize(CompanyRegions.Snapshot()));
				stateWriter.WriteString(DepositClaims.SnapshotJson());
				stateWriter.WriteString(ContractRegistry.SnapshotJson());
				// хвост без смены схемы: мод постарше читает только свои поля, а незнакомую схему
				// пропускал бы целиком — вместе с компаниями
				stateWriter.WriteString(WorldVersion.ToSave());
			}
			finally
			{
				((IDisposable)stateWriter)?.Dispose();
			}
			byte[] payload = stream.ToArray();
			writer.WriteInt(payload.Length);
			writer.WriteBytes(payload);
			MultiplayerState.LastCheckpointId = ticks;
			MultiplayerState.LastSavedWorldSeq = worldSeq;
			MpLog.Info(
				$"EXT write: schema={SchemaVersion} world={worldInstanceId.Substring(0, 8)} "
					+ $"checkpoint={ticks} baseWorldSeq={worldSeq} payload={payload.Length}B");
		}
		catch (Exception ex)
		{
			MpLog.Error($"WorldExtension.Write failed: {ex.Message}");
		}
	}

	public static void Read(StateBinaryReader reader)
	{
		MpWorldSave.CaptureLoadOrigin();
		// сброс через общий метод: раньше 14 полей дублировались здесь вручную,
		// и при добавлении поля его легко было забыть — данные прошлого мира
		// протекали в staging нового
		ResetPending();
		try
		{
			int payloadLength = reader.ReadInt();
			if (payloadLength is <= 0 or > 67108864)
			{
				MpLog.Error($"EXT read: invalid payload length {payloadLength} — ignored");
				return;
			}
			byte[] payload = new byte[payloadLength];
			reader.ReadBytes(payload);
			using var stream = new MemoryStream(payload);
			var stateReader = new StateBinaryReader(stream, true);
			try
			{
				int schemaVersion = stateReader.ReadInt();
				if (schemaVersion is < 1 or > SchemaVersion)
				{
					MpLog.Info($"EXT read: unknown schema {schemaVersion} (supported {SchemaVersion}) — skipped, defaults kept");
					return;
				}
				string worldInstanceId = stateReader.ReadString();
				long checkpointId = stateReader.ReadLong();
				long baseWorldSeq = stateReader.ReadLong();
				string mode = stateReader.ReadString();
				string companiesJson = schemaVersion >= 2 ? stateReader.ReadString() : null;
				string bindingsJson = schemaVersion >= 2 ? stateReader.ReadString() : null;
				string routesJson = schemaVersion >= 3 ? stateReader.ReadString() : null;
				string researchJson = schemaVersion >= 4 ? stateReader.ReadString() : null;
				string researchBaseJson = schemaVersion >= 4 ? stateReader.ReadString() : null;
				string researchProgressJson = schemaVersion >= 4 ? stateReader.ReadString() : null;
				string regionsJson = schemaVersion >= 4 ? stateReader.ReadString() : null;
				string depositSlotsJson = schemaVersion >= 5 ? stateReader.ReadString() : null;
				string contractsJson = schemaVersion >= 6 ? stateReader.ReadString() : null;
				WorldVersion.FromSave(schemaVersion >= 6 && stream.Position < stream.Length ? stateReader.ReadString() : null);
				if (string.IsNullOrEmpty(worldInstanceId))
				{
					MpLog.Error("EXT read: empty WorldId — ignored");
					return;
				}
				if (worldInstanceId.Length < 8)
				{
					// Substring(0,8) ниже ронял чтение целиком, а catch наружу путал
					// это с «данных нет» (HasData=false при реально существующих данных)
					MpLog.Error($"EXT read: malformed WorldId (len={worldInstanceId.Length}) — ignored");
					return;
				}
				Pending.HasData = true;
				Pending.WorldId = worldInstanceId;
				Pending.CheckpointId = checkpointId;
				Pending.BaseWorldSeq = baseWorldSeq;
				Pending.Mode = mode;
				// секционный парс: сбой одной секции НЕ стирает уже распарсенные
				// (раньше исключение в Routes затирало успешные Companies/Bindings пустыми)
				Pending.Companies = ParseSection<List<CompanyRecord>>(companiesJson, "Companies") ?? new List<CompanyRecord>();
				Pending.Bindings = ParseSection<List<PlayerBinding>>(bindingsJson, "Bindings") ?? new List<PlayerBinding>();
				Pending.Routes = ParseSection<List<KeyValuePair<int, string>>>(routesJson, "Routes")
					?? new List<KeyValuePair<int, string>>();
				Pending.ResearchJson = researchJson;
				Pending.ResearchBaseJson = researchBaseJson;
				Pending.ResearchProgressJson = researchProgressJson;
				Pending.RegionsJson = regionsJson;
				Pending.DepositSlotsJson = depositSlotsJson;
				Pending.ContractsJson = contractsJson;
				MpLog.Info(
					$"EXT read: schema={schemaVersion} world={worldInstanceId.Substring(0, 8)} checkpoint={checkpointId} "
						+ $"baseWorldSeq={baseWorldSeq} mode={mode}");
			}
			finally
			{
				((IDisposable)stateReader)?.Dispose();
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"EXT read failed (treated as absent): {ex.Message}");
			Pending.HasData = false;
		}
	}

	private static T ParseSection<T>(string json, string what)
	{
		if (string.IsNullOrEmpty(json))
		{
			return default;
		}
		try
		{
			return JsonConvert.DeserializeObject<T>(json);
		}
		catch (Exception ex)
		{
			// секция потеряна, но остальные живут; применится дефолт (пусто) + громкий лог
			MpLog.Error($"EXT read: {what} JSON parse failed (section dropped): {ex.Message}");
			return default;
		}
	}

	// главная компания регистрируется до сверки: иначе её контракты считались бы
	// контрактами исчезнувшей компании
	private static void AnnulStaleContracts()
	{
		CompanyRegistry.EnsureMain();
		int annulled = ContractRegistry.AnnulForVanishedCompanies();
		if (annulled > 0)
		{
			MpLog.Info($"EXT apply: {annulled} contract(s) of gone companies annulled");
		}
	}

	public static void ApplyOnGameStarted()
	{
		try
		{
			if (!Pending.HasData)
			{
				string freshWorldId = MultiplayerState.WorldInstanceId.Substring(0, 8);
				MpLog.Info($"EXT apply: no extension data (legacy world) — fresh WorldId kept: {freshWorldId}");
				return;
			}
			MultiplayerState.WorldInstanceId = Pending.WorldId;
			MultiplayerState.LastCheckpointId = Pending.CheckpointId;
			MultiplayerState.LastSavedWorldSeq = Pending.BaseWorldSeq;
			OperationStreams.SeedWorldSeq(Pending.BaseWorldSeq);
			if (SessionController.Role == SessionRole.Client && Pending.Bindings != null)
			{
				// VT205-01: раньше сравнивали PlayerGuid с CompanyClient.MyCompanyGuid — это
				// GUID компании, а не личности, поэтому фильтр удалял ВСЕ привязки (и прятал
				// тот факт, что файл уже нёс чужие сырые GUID). Своя личность — назначенная
				// хостом в CompanyAssignment (PlayerIdentityGuid), до неё — локальная заявка.
				string mine = CompanyClient.MyIdentityGuid;
				if (string.IsNullOrEmpty(mine))
				{
					mine = MpSettings.IdentityGuid;
				}
				int before = Pending.Bindings.Count;
				if (!string.IsNullOrEmpty(mine))
				{
					Pending.Bindings.RemoveAll(pb => pb == null
						|| !string.Equals(pb.PlayerGuid, mine, StringComparison.Ordinal));
				}
				else
				{
					// личность неизвестна — fail-closed: чужой с биндингами не грузим
					Pending.Bindings.Clear();
				}
				int dropped = before - Pending.Bindings.Count;
				if (dropped > 0)
				{
					MpLog.Info($"EXT apply: dropped {dropped} foreign player binding(s) from client save");
				}
			}
			CompanyRegistry.LoadFrom(Pending.Companies, Pending.Bindings, Pending.Mode);
			RouteOwnership.LoadFrom(Pending.Routes);
			try
			{
				if (!string.IsNullOrEmpty(Pending.ResearchJson))
				{
					var data = JsonConvert.DeserializeObject<Dictionary<string, List<int>>>(Pending.ResearchJson);
					var inheritanceBase = JsonConvert.DeserializeObject<HashSet<int>>(Pending.ResearchBaseJson);
					CompanyResearch.LoadFrom(data, inheritanceBase);
					if (!string.IsNullOrEmpty(Pending.ResearchProgressJson))
					{
						var progress =
							JsonConvert.DeserializeObject<Dictionary<string, Dictionary<int, int>>>(Pending.ResearchProgressJson);
						if (progress != null)
						{
							foreach (var pair in progress)
							{
								foreach (var researchProgress in pair.Value)
								{
									for (int progressStep = 0; progressStep < researchProgress.Value; progressStep++)
									{
										CompanyResearch.IncrementProgress(pair.Key, researchProgress.Key);
									}
								}
							}
						}
					}
				}
				else if (CompanyRegistry.IsSeparate)
				{
					CompanyResearch.SeedFromGlobalOnSeparation();
					CompanyRegions.SeedFromUnlocked();
				}
			}
			catch (Exception ex)
			{
				// частичный replay research — расхождение с хостом. Прежний NotePartialApply
				// здесь был мёртв: все читатели флага сбрасывают его в BeginApply/BeginOp
				// раньше, чем до него кто-то доходит (Load — вне операции). Живое действие:
				// клиент просит хост прислать науку заново (группа «lic» тянет и лицензии
				// с месторождениями); хосту пересылать неоткуда — только громкий лог
				MpLog.Error($"EXT research apply failed (partial): {ex.Message}");
				var net = ModEntry.Net;
				if (net != null && net.IsActive && !net.IsHost)
				{
					net.SendToHost(MpJson.Serialize(new NetMessage
					{
						Type = MsgType.StateHealRequest,
						StateHealGroups = "lic"
					}));
					MpLog.Info("EXT research apply failed — asked host to resend research (state heal 'lic')");
				}
			}
			try
			{
				if (!string.IsNullOrEmpty(Pending.RegionsJson))
				{
					CompanyRegions.LoadFrom(JsonConvert.DeserializeObject<Dictionary<string, List<int>>>(Pending.RegionsJson));
				}
				else if (!CompanyRegions.HasAnyLicense())
				{
					CompanyRegions.Clear();
				}
			}
			catch (Exception regionsError)
			{
				MpLog.Error($"EXT regions apply failed: {regionsError.Message}");
			}
			// покупки мест на месторождениях (schema 5; в старых мирах строки нет — пусто)
			DepositClaims.LoadFromJson(Pending.DepositSlotsJson);
			ContractRegistry.LoadFromJson(Pending.ContractsJson);
			// хост и соло: контракты компаний, которых в мире больше нет, аннулируются — так
			// исправляются и миры, сменённые до этой проверки; у гостя состояние — с хоста
			if (ModEntry.Net == null || !ModEntry.Net.IsActive || ModEntry.Net.IsHost)
			{
				AnnulStaleContracts();
				ModeMigration.RepairMergedWorldOnLoad();
			}
			try
			{
				MpMeta.Current.Mode = CompanyRegistry.Mode;
			}
			catch (Exception modeSyncError)
			{
				// зеркалирование режима в мету мира: перепишется при следующем сохранении
				MpLog.Swallowed("WorldExtension.ApplyOnGameStarted: mode sync", modeSyncError);
			}
			MpLog.Info(
				$"EXT apply: world identity inherited {Pending.WorldId.Substring(0, 8)} (checkpoint "
					+ $"{Pending.CheckpointId}, baseWorldSeq {Pending.BaseWorldSeq})");
			Pending.HasData = false;
		}
		catch (Exception applyError)
		{
			MpLog.Error($"WorldExtension.ApplyOnGameStarted failed: {applyError.Message}");
		}
	}
}
