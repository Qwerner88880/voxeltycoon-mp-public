namespace VoxelTycoonMP.Net;

// Связь «дочерний путь — родительское здание» в сообщении о стройке путей.
public class ParentLinkDto
{
	public BuildingRefDto Child;

	public BuildingRefDto Parent;
}
