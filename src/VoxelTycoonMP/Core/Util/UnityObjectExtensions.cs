namespace VoxelTycoonMP;

/// <summary>Работа с объектами Unity: неявное приведение к bool — та же проверка
/// «жив», что и != null (уничтоженный объект равен null), но допускает ?.</summary>
public static class UnityObjectExtensions
{
	/// <summary>null, если объект Unity уничтожен или не задан; иначе сам объект.</summary>
	public static T OrNull<T>(this T obj) where T : UnityEngine.Object => obj ? obj : null;
}
