using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Researches;
using VoxelTycoon.Serialization;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Переименование станции, депо и лаборатории: игра меняет имя только у себя, события нет.
// Хост — истина: своё переименование он записывает в журнал и рассылает (Renamed), чужое
// применяет по намерению гостя (RenameIntent). Гость имя не присваивает: заголовок окна
// меняет сама игра, а присваивание уходит хосту и возвращается подтверждением
internal static class RenameSync
{
	private const int MaxNameLength = 64;

	private const int MaxRawNameLength = 512;

	private const int MaxWaitingNames = 256;

	private sealed class State
	{
		// гость: имя пришло раньше постройки; ждёт её до конца сессии, новое имя заменяет прежнее
		public readonly Dictionary<(int AssetId, int X, int Y, int Z), string> Waiting = new();
	}

	private static readonly WorldSessionData<State> World = new();

	/// <summary>Сеттер имени вызван из окна игры — диалогом переименования. Только это
	/// действие игрока: загрузка мира читает имена через сеттер, постройка лаборатории
	/// присваивает предложенное имя, мод применяет имя хоста, краш-реплей повторяет запись.
	/// Узнаётся по непосредственному вызывающему кадру — типом интерфейса игры, а не по
	/// флагу состояния или подсчёту кадров</summary>
	internal static bool IsRenameFromUi(Type patchType)
	{
		if (ModEntry.Net == null || !ModEntry.Net.IsActive || ModEntry.ReplayingJournal
			|| SaveManager.LoadingMetadata != null)
		{
			return false;
		}
		var trace = new StackTrace(fNeedFileInfo: false);
		for (int i = 0; i < trace.FrameCount; i++)
		{
			Type type = trace.GetFrame(i).GetMethod()?.DeclaringType;
			if (type == null || type == typeof(RenameSync) || type == patchType || type.Namespace == "HarmonyLib")
			{
				continue;
			}
			return type.Namespace == "VoxelTycoon.Game.UI" || type.Namespace == "VoxelTycoon.UI.Controls";
		}
		return false;
	}

	/// <summary>Гость: игрок переименовал своё — уходит хосту. false = сеттер игры пропущен:
	/// имя гостю присвоит подтверждение хоста</summary>
	internal static bool SendIntent(Building building, string name)
	{
		// мёртвая локация (станция снесена, осталась в маршруте): постройки нет — имени
		// негде жить, локальную правку пропускаем
		if (building == null)
		{
			return false;
		}
		if (!Renameable(building))
		{
			return true;
		}
		if (!SessionController.CanSubmitCommands)
		{
			ModEntry.NotifyIntentBlocked();
			return false;
		}
		if (Permissions.Check(Permissions.Buildings, "mp_act_rename"))
		{
			ModEntry.Net.SendToHost(MpJson.Serialize(IntentOf(building, name)));
		}
		return false;
	}

	/// <summary>Хост переименовал сам: игра уже присвоила имя — записать в журнал и
	/// разослать. Собственные действия хоста не проходят поток операций</summary>
	internal static void PublishLocalRename(Building building)
	{
		// мёртвая локация: номер мира без записи в журнале стал бы дырой реплея
		if (building == null)
		{
			return;
		}
		OperationStreams.BumpWorldSeq();
		// имя хоста уходит гостям в том же виде, в каком гость его применяет (обрезка и без краевых пробелов)
		string json = MpJson.Serialize(ConfirmedOf(building, CleanName(NameOf(building))));
		OpJournal.Append(OperationStreams.WorldSeq, json);
		ModEntry.Net.Broadcast(json);
	}

	/// <summary>Имя машины. Событие игры меняет только заголовок своего окна, поэтому новое имя
	/// уходит обычным сообщением о машине: гость — как правка с прежним составом, хост — всем.
	/// false = гость сам имя не присваивает, его вернёт подтверждение</summary>
	internal static bool SendVehicleIntent(Vehicle vehicle, string name)
	{
		if (!SessionController.CanSubmitCommands)
		{
			ModEntry.NotifyIntentBlocked();
			return false;
		}
		if (Permissions.Check(Permissions.Vehicles, "mp_act_rename"))
		{
			var renamed = VehicleSync.CaptureVehicle(vehicle);
			renamed.Name = Patches.VehicleNames.Canonicalize(CleanName(name));
			ModEntry.Net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.VehicleEditIntent,
				Vehicle = renamed
			}));
		}
		return false;
	}

	/// <summary>Хост: в правке гостя сменилось только имя — это можно и вне депо.</summary>
	internal static bool IsVehicleRename(Vehicle vehicle, VehicleDto edited)
	{
		var current = VehicleSync.CaptureVehicle(vehicle);
		return current != null && !string.IsNullOrEmpty(edited.Name)
			&& !string.Equals(current.Name, edited.Name, StringComparison.Ordinal)
			&& VehicleSync.SameConsist(current.Consist, edited.Consist);
	}

	/// <summary>Хост и краш-реплей: намерение гостя. Живому хосту — проверки до изменения:
	/// цель существует и переименовываема, актор может её менять, имя не пустое</summary>
	internal static void ApplyIntent(NetMessage msg)
	{
		if (msg.RenameName != null && msg.RenameName.Length > MaxRawNameLength)
		{
			MpOpContext.Reject("rename_too_long");
			return;
		}
		var building = msg.RenameBuilding == null ? null : BuildCapture.FindByRef(msg.RenameBuilding);
		if (!Renameable(building))
		{
			DependOrRefuse(msg);
			return;
		}
		if (!ModEntry.ReplayingJournal && !OwnershipPolicy.CanModify(MpOpContext.ActorCompany(), building))
		{
			MpOpContext.Reject(OwnershipPolicy.DenyReason(MpOpContext.ActorCompany(), building));
			return;
		}
		string name = CleanName(msg.RenameName);
		if (name.Length == 0)
		{
			MpOpContext.Reject("apply_error: empty name");
			return;
		}
		// VT205-10: имя не имеет инверсии; исключение в сеттере/рассылке после
		// записи обязано дать Failed → Rollback=false (NoteUncovered) → MpTaint.
		MutationJournal.NoteUncovered("building rename; not invertible");
		ApplyName(building, name);
		// рассылка внутри операции уходит из буфера вместе с подтверждением самой операции
		if (ModEntry.Net != null && ModEntry.Net.IsActive && ModEntry.Net.IsHost && !ModEntry.ReplayingJournal)
		{
			var confirmed = ConfirmedOf(building, name);
			// чьё это эхо: по номеру операции и nonce автор закрывает своё ожидание
			confirmed.OpSeq = msg.OpSeq;
			confirmed.JoinNonce = msg.JoinNonce;
			// VT205-06: подтверждение обязано нести хост-штамп актёра — клиент сверяет его
			// со своим PlayerId, а не доверяет одному публичному nonce
			confirmed.ActorPlayerId = msg.ActorPlayerId;
			ModEntry.Net.Broadcast(MpJson.Serialize(confirmed));
		}
	}

	/// <summary>Гость и краш-реплей: подтверждение хоста. Проверок нет — имя назначил хост</summary>
	internal static void ApplyConfirmed(NetMessage msg)
	{
		var building = msg.RenameBuilding == null ? null : BuildCapture.FindByRef(msg.RenameBuilding);
		string name = CleanName(msg.RenameName);
		if (name.Length == 0)
		{
			return;
		}
		bool waits = building == null && msg.RenameBuilding != null && !ModEntry.ReplayingJournal;
		if (waits)
		{
			Wait(msg.RenameBuilding, name);
		}
		if (waits || Renameable(building))
		{
			if (!waits)
			{
				ApplyName(building, name);
			}
			// номера операций у каждого клиента свои — чужое эхо отсекают nonce и актёр
			if (PendingCommands.IsOwnConfirmation(msg, MultiplayerState.ClientJoinNonce, MultiplayerState.MyPlayerId))
			{
				PendingCommands.OnConfirmed(msg.OpSeq, MsgType.Renamed);
			}
		}
	}

	private static void Wait(BuildingRefDto target, string name)
	{
		var waiting = World.Current.Waiting;
		var key = (target.AssetId, target.X, target.Y, target.Z);
		if (waiting.Count >= MaxWaitingNames && !waiting.ContainsKey(key))
		{
			MpLog.Error($"RENAME: too many names wait for their buildings, '{name}' is dropped");
			return;
		}
		waiting[key] = name;
		MpLog.Info($"RENAME: the building is not here yet, the name waits ({waiting.Count})");
	}

	/// <summary>Гость: постройка хоста появилась — поставить имя, которое пришло раньше неё.</summary>
	internal static void OnBuildingAppeared(Building building)
	{
		if (building == null || World.Current.Waiting.Count == 0)
		{
			return;
		}
		var key = (building.AssetId, building.Position.X, building.Position.Y, building.Position.Z);
		if (!World.Current.Waiting.TryGetValue(key, out string name))
		{
			return;
		}
		World.Current.Waiting.Remove(key);
		if (Renameable(building))
		{
			ApplyName(building, name);
		}
	}

	/// <summary>Гость: хост снёс постройку — её имя не должно достаться новой на том же месте.</summary>
	internal static void ForgetRemoved(BuildingRefDto[] removed)
	{
		if (removed == null || World.Current.Waiting.Count == 0)
		{
			return;
		}
		foreach (var gone in removed)
		{
			if (gone != null)
			{
				World.Current.Waiting.Remove((gone.AssetId, gone.X, gone.Y, gone.Z));
			}
		}
	}

	// цели нет: без ссылки отказ, со ссылкой — подождать, пока постройка доедет
	private static void DependOrRefuse(NetMessage msg)
	{
		if (msg.RenameBuilding == null)
		{
			MpOpContext.Reject("apply_error: no rename target");
			return;
		}
		MpOpContext.DeferApply("rename target not found", new[] { msg.RenameBuilding });
	}

	// Имя ставится обычными сеттерами игры (индикатор обновляется как в игре). Сеттер имени
	// локации внутренний: до него достаёт делегат, построенный по открытому свойству
	private static void ApplyName(Building building, string name)
	{
		var location = LocationOf(building);
		if (location != null)
		{
			var setName = AccessTools.PropertySetter(typeof(VehicleDestinationLocation), nameof(VehicleDestinationLocation.Name));
			setName.Invoke(location, new object[] { name });
			return;
		}
		if (building is Lab lab)
		{
			lab.Name = name;
		}
	}

	// локация станции или депо; null — это не они
	private static VehicleDestinationLocation LocationOf(Building building)
	{
		if (building is VehicleStation station)
		{
			return station.Location;
		}
		return (building as VehicleDepot)?.Location;
	}

	private static string NameOf(Building building)
	{
		return LocationOf(building)?.Name ?? (building as Lab)?.Name;
	}

	// без краевых пробелов, до предела длины
	private static string CleanName(string name)
	{
		string trimmed = (name ?? string.Empty).Trim();
		return trimmed.Length <= MaxNameLength ? trimmed : trimmed.Substring(0, MaxNameLength);
	}

	private static bool Renameable(Building building)
	{
		return LocationOf(building) != null || building is Lab;
	}

	// тип задан литералом: таблица протокола собирает поля сообщений из инициализаторов
	private static NetMessage IntentOf(Building building, string name)
	{
		return new NetMessage
		{
			Type = MsgType.RenameIntent,
			RenameBuilding = BuildCapture.RefOf(building),
			RenameName = name
		};
	}

	private static NetMessage ConfirmedOf(Building building, string name)
	{
		return new NetMessage
		{
			Type = MsgType.Renamed,
			RenameBuilding = BuildCapture.RefOf(building),
			RenameName = name
		};
	}
}
