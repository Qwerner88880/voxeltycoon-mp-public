namespace VoxelTycoonMP.Net;

// Состояние производственного здания в снимке: рецепт, стадия, буферы, назначение портов, фильтр.
public class DeviceStateDto
{
	public BuildingRefDto Building;

	public int RecipeId;

	public int State;

	public float ElapsedTime;

	public bool IsEnabled;

	public int[] InputCounts;

	public int[] OutputCounts;

	public int[] InputAssignments;

	public int[] OutputAssignments;

	public int FilterItemId;
}
