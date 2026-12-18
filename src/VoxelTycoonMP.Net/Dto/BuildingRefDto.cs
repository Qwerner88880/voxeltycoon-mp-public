namespace VoxelTycoonMP.Net;

// Ссылка на здание по ассету, позиции и повороту — так объекты мира называются в сообщениях (id у хоста и клиента разные).
public class BuildingRefDto
{
	public int AssetId;

	public int X;

	public int Y;

	public int Z;

	public int Rotation;

	// отпечаток формы пути (0 — не задан): на стрелке прямой кусок и дуга совпадают
	// по ассету, позиции и повороту
	public int Shape;
}
