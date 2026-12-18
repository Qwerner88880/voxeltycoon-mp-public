using System.Runtime.Serialization;

namespace VoxelTycoonMP.Net;

// Сегмент пути в сообщении о стройке: ассет, позиция, поворот, тип, насыпь, электрификация, разворот.
public class TrackSegmentDto
{
	public int AssetId;

	public int X;

	public int Y;

	public int Z;

	public int Rotation;

	public int TrackType;

	public bool WithEmbankment;

	public int Electrification;

	public bool[] Flipped;

	// RebuildMode игры (0 Default, 1 Handle, 2 Immutable): мосты, туннели и куски станций
	// неизменяемы для перестройщика дорог; без этого поля другая сторона строила их как Default,
	// и первая же дорога рядом превращала мост/станцию в обычный перекрёсток
	public int RebuildMode;

	// Город куска пути: id города + 1, 0 = не городской. Кусок, заменивший городскую улицу
	// (перекрёсток при подключении дороги, путь станции поверх улицы), наследует город. Без
	// этого поля на другой стороне он строился «ничьим», сверка зон (WorldZones считает только
	// негородские) видела его лишним и сносила — дорога рвалась у станций и на стыках с городом.
	// +1 — потому что id 0 у города возможен, а нулевые поля компактный JSON выбрасывает.
	public int CityRef;

	// Владелец СНЁСЕННОГО куска (id игровой компании; заполняется только у RemovedSegments,
	// у TrackSegments владелец — CompanyId самого сообщения). Оптимистичная перестройка
	// сносит и чужие куски; без поля откат (RemovalFlow.RollbackLocalTrackRebuild)
	// восстанавливал их компанией игрока — владение расходилось с хостом навсегда
	// (адресный ресинк владельца уже стоящего совпавшего куска не исправляет).
	public byte CompanyId;

	[IgnoreDataMember]
	public TrackKind TrackKindForRebuild;

	public BuildingRefDto ToBuildingRef()
	{
		return new BuildingRefDto
		{
			AssetId = AssetId,
			X = X,
			Y = Y,
			Z = Z,
			Rotation = Rotation
		};
	}
}
