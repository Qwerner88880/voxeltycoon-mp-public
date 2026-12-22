using System;
using System.Reflection;
using HarmonyLib;
using VoxelTycoon.Researches;

namespace VoxelTycoonMP.Net;

// Перенос прогресса исследований в ванильный ResearchManager при смене режима партии.
// Ваниль держит инвариант «completed => CompletedDays == Days» неявно (через
// CompleteDay), а Complete() CompletedDays не выставляет. Публичного сеттера у
// прогресса нет (приватный _states), а CompleteDay шлёт ResearchDayCompleted на
// каждый добавляемый день и Complete/тост на последнем. Поэтому прогресс пишется
// в _states точечно.
internal static class ResearchProgressTransfer
{
	private const BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	private static int ClampCompletedDays(Research research, int completedDays)
	{
		if (completedDays < 0)
		{
			completedDays = 0;
		}
		if (research.Days > 0 && completedDays > research.Days)
		{
			completedDays = research.Days;
		}
		return completedDays;
	}

	// completed => Days (ваниль может держать Completed=true с CompletedDays=0:
	// CompletedByDefault/старый MergeResearch); частичный прогресс — в пределах [0, Days].
	internal static int NormalizeCompletedDays(Research research, bool completed, int completedDays)
	{
		if (completed)
		{
			return research.Days < 0 ? 0 : research.Days;
		}
		return ClampCompletedDays(research, completedDays);
	}

	// Пишет ванильные CompletedDays в _states[research], не уменьшая уже накопленное
	// значение (bestProgress/дни не должны регрессировать). Возвращает false, если
	// ожидаемых полей игры нет — вызывающий решает, считать ли это потерей прогресса.
	internal static bool SetCompletedDays(ResearchManager researchManager, Research research, int targetDays)
	{
		if (researchManager == null || research == null)
		{
			return false;
		}
		FieldInfo statesField = AccessTools.Field(typeof(ResearchManager), "_states");
		if (statesField == null)
		{
			return false;
		}
		object states = statesField.GetValue(researchManager);
		if (states == null)
		{
			return false;
		}
		MemberInfo[] indexerMembers = states.GetType().GetMember("Item", InstanceAny);
		if (indexerMembers.Length != 1 || indexerMembers[0] is not PropertyInfo indexer)
		{
			return false;
		}
		object state = indexer.GetValue(states, new object[] { research });
		if (state == null)
		{
			return false;
		}
		MemberInfo[] daysMembers = state.GetType().GetMember("CompletedDays", InstanceAny);
		if (daysMembers.Length != 1 || daysMembers[0] is not PropertyInfo daysProperty)
		{
			return false;
		}
		int current = (int)daysProperty.GetValue(state);
		if (current < 0)
		{
			current = 0;
		}
		int target = Math.Max(current, Math.Max(targetDays, 0));
		if (research.Days > 0 && target > research.Days)
		{
			target = research.Days;
		}
		if (target != current)
		{
			daysProperty.SetValue(state, target);
		}
		return true;
	}
}
