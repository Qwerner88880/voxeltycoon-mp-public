using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon.Buildings;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Ядро: интервалы, кэши последних состояний, reflection-поля устройств, отложенные записи.
public partial class ProductionSync
{
	private const float IntervalSeconds = 2.5f;

	private readonly Dictionary<string, int[]> _lastStorages = new();

	internal static readonly FieldInfo DeviceElapsedTimeField = typeof(Device).GetField("_elapsedTime",
		BindingFlags.Instance | BindingFlags.NonPublic);

	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		internal readonly Dictionary<int, DeviceState> LastDeviceStates = new();

		internal readonly Dictionary<int, List<StorageEntryDto>> PendingByVehicle = new();

		internal readonly Dictionary<string, StorageEntryDto> DeferredStorageEntries = new();

		internal readonly Dictionary<string, int> DeferredRetryCounts = new();

		internal readonly Dictionary<string, float> DeferredFirstSeenAt = new();

		internal readonly HashSet<int> FailedRestoreTargets = new();

		// момент первой откладки складов машины: машины, не заспавнившиеся на клиенте
		// (проданы/удалены до спавна), иначе держали бы свою очередь до конца сессии
		internal readonly Dictionary<int, float> PendingVehicleSeenAt = new();

		internal float LastDeferredAttempt;

		internal float LastResyncRequest;

		internal readonly Dictionary<int, float> LastVehicleResyncAt = new();

		internal float LastPendingVehiclePrune;
	}

	private static readonly SessionData<State> Session = new();

	private static readonly FieldInfo DeviceInputBuffersField = typeof(Device).GetField("_inputBuffers",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo DeviceOutputBuffersField = typeof(Device).GetField("_outputBuffers",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static FieldInfo _cargoesField;

}
