namespace VoxelTycoonMP;

// Итог проверки владения: владелец, общий объект, данные о владельце ещё не пришли, данных нет, запись повреждена.
public enum OwnershipState
{
	Owner,
	Public,
	AwaitingData,
	DataUnavailable,
	Damaged
}
