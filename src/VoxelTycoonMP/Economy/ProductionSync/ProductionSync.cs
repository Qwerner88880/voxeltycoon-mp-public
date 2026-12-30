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
		public readonly Dictionary<int, DeviceState> LastDeviceStates = new();

		public readonly Dictionary<int, List<StorageEntryDto>> PendingByVehicle = new();

		public readonly Dictionary<string, StorageEntryDto> DeferredStorageEntries = new();

		public readonly Dictionary<string, int> DeferredRetryCounts = new();

		public readonly Dictionary<string, float> DeferredFirstSeenAt = new();

		public readonly HashSet<int> FailedRestoreTargets = new();

		// момент первой откладки складов машины: машины, не заспавнившиеся на клиенте
		// (проданы/удалены до спавна), иначе держали бы свою очередь до конца сессии
		public readonly Dictionary<int, float> PendingVehicleSeenAt = new();

		public float LastDeferredAttempt;

		public float LastResyncRequest;

		public readonly Dictionary<int, float> LastVehicleResyncAt = new();

		public float LastPendingVehiclePrune;
	}

	private static readonly SessionData<State> Session = new();

	private static readonly FieldInfo DeviceInputBuffersField = typeof(Device).GetField("_inputBuffers",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo DeviceOutputBuffersField = typeof(Device).GetField("_outputBuffers",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static FieldInfo _cargoesField;

}
