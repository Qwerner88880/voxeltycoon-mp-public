using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

internal static class WorldGenerationLog
{
	// Игроки сообщали о разных биомах у хоста и гостя. Биом игра считает из настроек мира (они приходят
	// в сейве) и файлов биомов на диске, а файлы базовой игры при входе не сверяются: разные файлы под
	// одним номером версии дают разную землю. map — биомы сеткой вокруг старта: совпал у хоста и гостя —
	// земля одна; разошёлся — виноватого видно в остальной строке
	internal static void LogWorldGeneration()
	{
		var settings = WorldSettings.Current;
		var biomes = new List<string>();
		foreach (var biome in GameBiomes.ForGeneration)
		{
			biomes.Add($"{Path.GetFileNameWithoutExtension(GameBiomes.Uri(biome))}({GameBiomes.Traits(biome)};"
				+ $"{ColorUtility.ToHtmlStringRGB(biome.CoverColor)})");
		}
		const int step = 100;
		const int radius = 10 * step;
		var map = new StringBuilder();
		for (int x = -radius; x <= radius; x += step)
		{
			for (int z = -radius; z <= radius; z += step)
			{
				map.Append(GameBiomes.Uri(Manager<WorldManager>.Current.GetBiome(new Xz(x, z)))).Append('|');
			}
		}
		MpLog.Info($"WORLD-GEN: game {Application.version}/{Application.buildGUID} seed={settings.Seed} generator={GameBiomes.Generator} "
			+ $"region={settings.RegionSizeMultiplier:0.##} map={PositionBinary.Fnv1a(map.ToString()):x16} biomes={string.Join(", ", biomes)}");
	}
}
