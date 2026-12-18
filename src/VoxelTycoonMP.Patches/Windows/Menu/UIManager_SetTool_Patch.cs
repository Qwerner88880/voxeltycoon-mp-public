using HarmonyLib;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Patches;

// Клиент не может взять инструмент без нужного права (стройка, пути, снос, рельеф, провода) и инструменты, которые по сети не поддержаны.
[HarmonyPatch(typeof(UIManager), "SetTool")]
public static class UIManager_SetTool_Patch
{
	private static bool Prefix(ITool value, ref bool __result)
	{
		try
		{
			if (value == null)
			{
				return true;
			}
			var net = ModEntry.Net;
			if (net == null || !net.IsActive || net.IsHost)
			{
				return true;
			}
			string denyKey = DenyKeyFor(value);
			if (denyKey == null)
			{
				return true;
			}
			if (!Permissions.Check(denyKey switch
			{
				"mp_act_demolish" => Permissions.Demolish,
				"mp_act_build_tracks_tool" => Permissions.Tracks,
				"mp_act_build_buildings" => Permissions.Buildings,
				"mp_act_electrify" => Permissions.Electrification,
				"mp_act_landscape" => Permissions.Terrain,
				// без.intent-пути клиенту нельзя НИКОГДА: мутация ушла бы только в
				// его локальный мир
				"mp_act_unsupported_tool" => false,
				_ => true,
			}, denyKey))
			{
				__result = false;
				return false;
			}
			return true;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("UIManager_SetTool_Patch.Prefix", swallowed);
			return true;
		}
	}

	// Инструмент постройки закрыт (Esc, смена инструмента, value == null): отменяем превью у других игроков.
	// Раньше отмену ловили только по кадрам инструмента, а их после закрытия уже нет — призрак оставался.
	// какой строительный инструмент был открыт: смена здания <-> пути тоже закрывает превью прежнего
	private static string _openBuildKey;

	private static void Postfix(ITool value, bool __runOriginal)
	{
		try
		{
			// Prefix запретил смену инструмента (нет права) — старый инструмент жив, его превью не трогаем
			if (!__runOriginal)
			{
				return;
			}
			string key = value == null ? null : DenyKeyFor(value);
			bool isBuildTool = key == "mp_act_build_buildings" || key == "mp_act_build_tracks_tool";
			if (_openBuildKey != null && key != _openBuildKey)
			{
				ModEntry.BuildPreview?.CancelOnToolClosed();
			}
			_openBuildKey = isBuildTool ? key : null;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("UIManager_SetTool_Patch.Postfix", swallowed);
		}
	}

	private static string DenyKeyFor(ITool tool)
	{
		try
		{
			string name = tool.GetType().Name;
			if (name.Contains("RoadBuilderTool")
				|| name.Contains("RailBuilderTool")
				|| name.Contains("ConveyorBuilderTool")
				|| name.Contains("PipeBuilderTool"))
			{
				return "mp_act_build_tracks_tool";
			}
			if (name.Contains("BuilderTool"))
			{
				return "mp_act_build_buildings";
			}
			if (name.Contains("WiringTool") || name.Contains("RailElectrificationTool"))
			{
				return "mp_act_electrify";
			}
			if (name.Contains("FlattenTool"))
			{
				return "mp_act_landscape";
			}
			if (name.Contains("TNTTool") || name.Contains("ObjectRemoverTool"))
			{
				return "mp_act_demolish";
			}
			// LiquidTool (эмиттеры воды), PlantTool (растительность), ConveyorCleanerTool
			// (деспавн грузов) — мутации без интент-пути: на клиенте запрещены целиком,
			// иначе мир расходился с хостом навсегда
			if (name.Contains("LiquidTool") || name.Contains("PlantTool") || name.Contains("ConveyorCleanerTool"))
			{
				return "mp_act_unsupported_tool";
			}
			return null;
		}
		catch (System.Exception swallowed)
		{
			MpLog.Swallowed("UIManager_SetTool_Patch.DenyKeyFor", swallowed);
			return null;
		}
	}
}
