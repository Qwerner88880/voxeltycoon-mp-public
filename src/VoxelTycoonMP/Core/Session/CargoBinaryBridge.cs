using System;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Мостик бинарного пакета груза (клиент, только главный поток) в обычный хендлер конвейеров.
internal sealed class CargoBinaryBridge
{
	// переиспользуемое сообщение мостика бинарного груза (клиент, только главный
	// поток — HandleCargoBinary зовётся из TickClientStreams): без него каждый
	// бинарный пакет груза собирал бы свежий NetMessage с 6–9 массивами, а батчи
	// идут почти каждым кадром хоста (FlushHost без частотного гейта)
	private NetMessage _cargoBatchMessage;

	// Мостик бинарного пакета груза в обычный хендлер. Сообщение и «широкие» массивы
	// (все, кроме массивов id) переиспользуются между пакетами: батчи идут почти
	// каждым кадром хоста (FlushHost без частотного гейта), и свежие 6–9 массивов
	// на пакет — постоянный мусор в кадровом пути. Массивы id обязаны быть точной
	// длины — с них читатель батча (ConveyorSync.HandleCargoBatch) берёт счётчик
	// (Length/foreach); остальные массивы он адресует только индексами ниже счётчика
	// под защитой «i < Length» (тот же контракт, что у JSON-батча с отсутствующими
	// массивами), поэтому им достаточно ёмкости, а не точного размера.
	internal void HandleCargoBinary(byte[] payload)
	{
		try
		{
			if (!CargoBatchBinary.TryUnpack(payload, out var spawns, out var despawns))
			{
				MpLog.Error($"CargoBin: unpack failed ({payload.Length}B)");
				return;
			}
			_cargoBatchMessage ??= new NetMessage
			{
				Type = MsgType.ConveyorCargoBatch
			};
			var message = _cargoBatchMessage;
			int spawnCount = spawns?.Length ?? 0;
			int despawnCount = despawns?.Length ?? 0;
			message.CargoBatchSeqIds = spawnCount > 0 ? new int[spawnCount] : null;
			message.CargoBatchDespawnIds = despawnCount > 0 ? new int[despawnCount] : null;
			message.CargoBatchItemIds = GrowCargoBuffer(message.CargoBatchItemIds, spawnCount);
			message.CargoBatchPositions = GrowCargoBuffer(message.CargoBatchPositions, spawnCount);
			message.CargoBatchConnections = GrowCargoBuffer(message.CargoBatchConnections, spawnCount);
			message.CargoBatchRevs = GrowCargoBuffer(message.CargoBatchRevs, spawnCount);
			message.CargoBatchKeys = GrowCargoBuffer(message.CargoBatchKeys, spawnCount);
			message.CargoBatchDespawnKeys = GrowCargoBuffer(message.CargoBatchDespawnKeys, despawnCount);
			message.CargoBatchDespawnRevs = GrowCargoBuffer(message.CargoBatchDespawnRevs, despawnCount);
			for (int i = 0; i < spawnCount; i++)
			{
				message.CargoBatchSeqIds[i] = spawns[i].SeqId;
				message.CargoBatchItemIds[i] = spawns[i].ItemId;
				message.CargoBatchPositions[i] = spawns[i].Position;
				message.CargoBatchConnections[i] = spawns[i].Connection;
				message.CargoBatchRevs[i] = spawns[i].Rev;
				message.CargoBatchKeys[i] = spawns[i].SegmentKey;
			}
			for (int i = 0; i < despawnCount; i++)
			{
				message.CargoBatchDespawnIds[i] = despawns[i].SeqId;
				message.CargoBatchDespawnKeys[i] = despawns[i].SegmentKey;
				message.CargoBatchDespawnRevs[i] = despawns[i].Rev;
			}
			ModEntry.Conveyor?.Handle(message);
		}
		catch (Exception ex)
		{
			MpLog.Error($"HandleCargoBinary failed: {ex.Message}");
		}
	}

	// Ёмкость переиспользуемого массива мостика груза: растёт с запасом (х2 от
	// текущей), пустая пачка (size=0) буфер не трогает — читатель его не адресует.
	// После выхода на самую крупную пачку (128 спавнов / 256 деспавнов) аллокаций нет
	private static T[] GrowCargoBuffer<T>(T[] current, int size)
	{
		if (size <= 0)
		{
			return current;
		}
		if (current != null && current.Length >= size)
		{
			return current;
		}
		return new T[Math.Max(size, (current?.Length ?? 0) * 2)];
	}
}
