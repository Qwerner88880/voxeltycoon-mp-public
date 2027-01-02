using System;
using System.Reflection;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP;

// Перестановка прикреплённой машины с сохранением реестра путей.
//
// TrackUnit держит на каждом пути (TrackPath) число своих отрезков на нём: Attach, Detach и
// MoveBounds снимают и ставят его согласованно, а Place на уже прикреплённом юните очищает
// список соединений и реестр не трогает. В самой игре Place на прикреплённой машине каждый
// кадр не зовётся; у гостя мод ставит машину по снимку хоста каждый кадр — навсегда
// «занятыми транспортом» оставались пути, где машина стояла при загрузке мира, а пути, где
// она едет, её не числили, и снос такого пути на госте задевал машину, которая ехала
// в другом месте.
internal static class TrackUnitPaths
{
	// Методы реестра protected — берутся по имени и открываются делегатами (без упаковки
	// аргументов в кадровом пути). Оба имени сверяются с игрой в patchtest (Bound)
	private static readonly TrackPathSpanMethod Release = Bind(
		typeof(TrackUnit).GetMethod("ReleaseTrackPath", BindingFlags.Instance | BindingFlags.NonPublic));

	private static readonly TrackPathSpanMethod Capture = Bind(
		typeof(TrackUnit).GetMethod("CaptureTrackPath", BindingFlags.Instance | BindingFlags.NonPublic));

	// оба метода игры нашлись: пропажа после обновления игры означает, что машина у гостя
	// больше не переставляется
	internal static bool Bound => Release != null && Capture != null;

	// Ставит юнит на позицию как TrackUnit.Place и приводит реестр путей в соответствие с новым
	// пролётом: до перестановки снимается записанный пролёт (список соединений ещё прежний),
	// после — записывается новый. Результат — как у Place
	internal static bool PlaceAttached(TrackUnit unit, TrackPosition position)
	{
		Release(unit, unit.FrontBound.ConnectionIndex, unit.RearBound.ConnectionIndex, false);
		bool unobstructed = unit.Place(position);
		Capture(unit, unit.FrontBound.ConnectionIndex, unit.RearBound.ConnectionIndex, false);
		return unobstructed;
	}

	private static TrackPathSpanMethod Bind(MethodInfo method)
	{
		return method != null ? (TrackPathSpanMethod)Delegate.CreateDelegate(typeof(TrackPathSpanMethod), method) : null;
	}

	/// <summary>Путь от головы гостя до хвоста хоста короче пути до его головы — хост смотрит в другую
	/// сторону. Половина длины машины — запас на разницу снимков. Чистая функция — покрыто PositionStreamTests.</summary>
	public static bool HostFacesAway(float toHostFront, float toHostRear, float length)
	{
		return toHostRear + length * 0.5f < toHostFront;
	}
}

// protected-метод реестра юнита: диапазон соединений его списка Path
internal delegate void TrackPathSpanMethod(TrackUnit unit, int index1, int index2, bool excludeIndex1);
