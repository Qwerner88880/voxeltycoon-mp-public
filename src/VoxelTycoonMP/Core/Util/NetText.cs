using System;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// VT205-25: имена, приходящие из сетевых интентов, ограничиваются ПО ДЛИНЕ И
// ОЧИЩАЮТСЯ до записи в мир/сейв/журнал. Сырой предел отделяет честное длинное
// имя (усечём) от многосоткилобайтного payload'а (живой хост отвергает).
internal static class NetText
{
	// InputDialog игры ограничивает пользовательский ввод 100 символами — 128 не
	// режет легитимные имена, но закрывает многокиловые строки из сети.
	public const int MaxNameLength = 128;

	public const int MaxRawNameLength = 512;

	public static string CleanName(string raw)
	{
		if (string.IsNullOrEmpty(raw))
		{
			return "";
		}
		string bounded = raw.Length > MaxRawNameLength ? raw.Substring(0, MaxRawNameLength) : raw;
		return MpUi.Sanitize(bounded, MaxNameLength);
	}

	public static bool TryCleanName(string raw, out string clean)
	{
		clean = CleanName(raw);
		return raw == null || raw.Length <= MaxRawNameLength;
	}
}
