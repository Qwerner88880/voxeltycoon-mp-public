using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Диагностика: Describe DTO, визуальное состояние, защита свойств.
public partial class VehicleSync
{
	private static string Describe(VehicleDto dto)
	{
		if (dto == null)
		{
			return "<null>";
		}
		var sb = new StringBuilder();
		sb.Append("id=").Append(dto.Id).Append(" train=")
			.Append(dto.IsTrain)
			.Append(" co=")
			.Append(dto.CompanyId)
			.Append(" name='")
			.Append(dto.Name)
			.Append("'");
		if (dto.Consist != null)
		{
			sb.Append(" consist=[");
			for (int i = 0; i < dto.Consist.Length; i++)
			{
				var consistItem = dto.Consist[i];
				if (i > 0)
				{
					sb.Append("; ");
				}
				sb.Append(consistItem.RecipeId).Append(" liv=").Append(consistItem.Livery)
					.Append(" flip=")
					.Append(consistItem.Flipped)
					.Append(" sect=[")
					.Append(consistItem.SectionCounts != null ? string.Join(",", consistItem.SectionCounts) : "-")
					.Append("]")
					.Append(" stor=")
					.Append(consistItem.StorageItemId);
			}
			sb.Append("]");
		}
		else
		{
			sb.Append(" consist=<null>");
		}
		return sb.ToString();
	}

	private static string Describe(VehiclePositionDto pos)
	{
		if (pos == null)
		{
			return "<null>";
		}
		return $"id={pos.VehicleId} front=[{Describe(pos.Front)}] rear=[{Describe(pos.Rear)}] flip={pos.Flipped} vel={pos.Velocity:0.##}";
	}

	private static string Describe(VehicleBoundDto b)
	{
		if (b == null || b.Connection == null)
		{
			return "<null>";
		}
		return $"{b.Connection.AssetId}@{b.Connection.X},{b.Connection.Y},{b.Connection.Z} r{b.Connection.Rotation} "
			+ $"c{b.Connection.ConnectionIndex} pos={b.Position:0.###}";
	}

	private static string VisualState(Vehicle vehicle)
	{
		try
		{
			if (vehicle == null)
			{
				return "<null>";
			}
			var position = vehicle.transform.position;
			string visual =
				$"go={((vehicle.gameObject != null && vehicle.gameObject.activeSelf) ? "on" : "OFF")} "
					+ $"root=({position.x:0.#},{position.y:0.#},{position.z:0.#})";
			if (vehicle.Units.Count > 0 && vehicle.Units[0] != null)
			{
				var unitPosition = vehicle.Units[0].transform.position;
				visual = $"{visual} unit0=({unitPosition.x:0.#},{unitPosition.y:0.#},{unitPosition.z:0.#})";
			}
			else
			{
				visual += " unit0=<none>";
			}
			return visual;
		}
		catch (Exception ex)
		{
			return $"<visual? {ex.Message}>";
		}
	}

	// Жалоба на недоступное свойство — однократна на свойство (шаблон WorldStateSync/
	// CounterSyncHelper): флит зовёт SetProtected для каждой машины раз в 8 с, и после
	// обновления игры без счётчика один сломанный флаг заливал бы лог каждым флитом
	private static readonly HashSet<string> _missingPropsLogged = new();

	private static void SetProtected(object target, string property, bool value)
	{
		try
		{
			var type = target.GetType();
			// Флаги объявлены в базовом Vehicle (Train их только наследует). CLR с NonPublic
			// не возвращает унаследованные не-публичные члены, а SetValue не достаёт до
			// приватного сеттера («IsWaitingForOpenSignal { get; private set; }»): поиск идём
			// по цепочке базовых типов с DeclaredOnly и вызываем сеттер напрямую
			PropertyInfo info = null;
			for (var t = type; t != null && info == null; t = t.BaseType)
			{
				info = t.GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
			}
			var setter = info?.GetSetMethod(nonPublic: true);
			if (setter == null)
			{
				// прежде здесь был молчаливый выход: после обновления игры (переименование/
				// удаление свойства) флаги флита тихо переставали применяться без следа в mp-логе
				if (_missingPropsLogged.Add($"{type.Name}.{property}"))
				{
					MpLog.Error($"SetProtected: свойство не найдено или без сеттера {type.Name}.{property} — обновление игры? Флаг флита не применяется.");
				}
				return;
			}
			setter.Invoke(target, new object[] { value });
		}
		catch (Exception ex)
		{
			MpLog.Error($"SetProtected({property}) failed: {ex.Message}");
		}
	}
}
