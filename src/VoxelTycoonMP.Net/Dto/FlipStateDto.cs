namespace VoxelTycoonMP.Net;

// Разворот направления конвейера: ссылка на сегмент и какие из его путей перевёрнуты.
public class FlipStateDto
{
	public BuildingRefDto Ref;

	public bool[] PathFlips;
}
