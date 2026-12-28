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

	private static readonly Dictionary<int, DeviceState> _lastDeviceStates = new();

	private static readonly FieldInfo DeviceInputBuffersField = typeof(Device).GetField("_inputBuffers",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static readonly FieldInfo DeviceOutputBuffersField = typeof(Device).GetField("_outputBuffers",
		BindingFlags.Instance | BindingFlags.NonPublic);

	private static FieldInfo _cargoesField;

	private static readonly Dictionary<int, List<StorageEntryDto>> _pendingByVehicle = new();

	private static readonly Dictionary<string, StorageEntryDto> DeferredStorageEntries = new();
}
