namespace VoxelTycoonMP;

// Исход применения операции на хосте: применена, отложена, отклонена, сбой.
public enum ApplyResult
{
	Applied,
	Deferred,
	Rejected,
	Failed
}
