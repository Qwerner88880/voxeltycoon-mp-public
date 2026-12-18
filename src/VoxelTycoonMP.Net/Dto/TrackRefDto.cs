namespace VoxelTycoonMP.Net;

// Ссылка на соединение пути: сегмент (ассет, позиция, поворот) и номер соединения на нём.
public class TrackRefDto
{
	public int AssetId;

	public int X;

	public int Y;

	public int Z;

	public int Rotation;

	// отпечаток формы пути (0 — не задан): на стрелке прямой кусок и дуга совпадают
	// по ассету, позиции и повороту
	public int Shape;

	public int ConnectionIndex;
}
