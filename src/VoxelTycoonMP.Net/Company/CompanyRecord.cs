namespace VoxelTycoonMP.Net;

// Запись о компании партии: постоянный guid, id компании в игре, имя, цвет.
public class CompanyRecord
{
	public string Guid = "";

	public byte CompanyId;

	public string Name = "";

	public string ColorHex = "";

	public bool StartupGranted;

	public bool IsMain;
}
