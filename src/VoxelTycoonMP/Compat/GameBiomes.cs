using System.Collections.Generic;
using VoxelTycoon;

namespace VoxelTycoonMP;

// Биомы в игре 0.89 и 0.90 называются по-разному.
internal static class GameBiomes
{
#if GAME_089
	public static IEnumerable<Biome> ForGeneration
	{
		get
		{
			// список игры 0.89 не перечисляется через foreach — только по номеру
			var biomes = Manager<BiomeManager>.Current.Biomes;
			for (int i = 0; i < biomes.Count; i++)
			{
				yield return biomes[i];
			}
		}
	}

	public static string Traits(Biome biome) => $"{biome.Temperature:0.##};{biome.Humidity:0.##}";

	public static string Uri(Biome biome) => Manager<AssetLibrary>.Current.GetAssetUri(biome.AssetId);

	// генератор мира в 0.89 один
	public static string Generator => "-";
#else
	public static IEnumerable<Biome> ForGeneration => Manager<BiomeManager>.Current.GenerationBiomes;

	public static string Uri(Biome biome) => biome.AssetUri;

	public static string Traits(Biome biome) =>
		$"{biome.Temperature:0.##};{biome.Humidity:0.##};{biome.Probability:0.##};{biome.ClimateTag}";

	public static string Generator => WorldSettings.Current.GeneratorId.ToString();
#endif
}
