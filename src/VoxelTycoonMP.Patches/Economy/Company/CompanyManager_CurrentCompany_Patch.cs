using HarmonyLib;
using VoxelTycoon;

namespace VoxelTycoonMP.Patches;

// Подмена «текущей компании» игры на время операции, которую хост выполняет от имени другой компании (ScopedCompany).
[HarmonyPatch(typeof(CompanyManager), "CurrentCompany", MethodType.Getter)]
public static class CompanyManager_CurrentCompany_Patch
{
	private static bool Prefix(ref Company __result)
	{
		// Без проверки сети: ScopedCompany.Push работает и офлайн (требует только
		// CompanyRegistry.IsSeparate), иначе в офлайн-загруженном separate-сейве
		// деньги/наука чужих компаний уйдут компании из сейва, а не владельцу.
		var activeOverride = ScopedCompany.ActiveOverride;
		if (activeOverride != null)
		{
			__result = activeOverride;
			return false;
		}
		return true;
	}
}
