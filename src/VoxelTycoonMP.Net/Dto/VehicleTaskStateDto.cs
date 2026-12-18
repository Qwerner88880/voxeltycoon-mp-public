namespace VoxelTycoonMP.Net;

// На какой задаче и подзадаче расписания находится машина — чтобы клиент показывал то же, что хост.
public class VehicleTaskStateDto
{
	public int VehicleId;

	public int TaskIndex;

	public bool Inversed;

	public bool HasCurrent;

	public bool IsOverride;

	public BuildingRefDto OverrideDepot;

	public int SubTaskIndex = -1;

	public int SubTaskState = -1;

	public float SubTaskEndTime;

	public int Stage;
}
