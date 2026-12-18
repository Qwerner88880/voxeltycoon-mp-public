namespace VoxelTycoonMP.Net;

// Единица состава в сообщении: рецепт, окраска, число секций, груз хранилища.
public class VehicleConsistItemDto
{
	public int RecipeId;

	public string Livery;

	public bool Flipped;

	public int[] SectionCounts;

	public int StorageItemId;
}
