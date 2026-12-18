using System;

namespace VoxelTycoonMP.Net;

/// <summary>Состояние сессии, общее для ВСЕХ копий сборки мода в процессе.
/// Игра может загрузить сборку мода не один раз (меню и мир — разные экземпляры мода), и у
/// каждой копии свои static-поля. Всё, что обязано пережить такую перезагрузку или быть
/// видимым обеим копиям (роль, активность сессии, счётчики ключей пиров, очереди), лежит в
/// слотах AppDomain под ключами "VTMP.*". Обращаться к слотам только через этот класс и
/// через типизированные свойства (MultiplayerState, SessionController, NetSession) — не по
/// строковому ключу из произвольного места.
/// Блокировки для составных операций над слотами — на AppDomain.CurrentDomain или на объекте,
/// который сам лежит в слоте: обычный static-объект у каждой копии сборки свой.</summary>
internal static class SharedState
{
	/// <summary>Значение слота, если оно типа T; иначе default(T) (слот пуст или другого типа).</summary>
	public static T Get<T>(string key)
	{
		return AppDomain.CurrentDomain.GetData(key) is T value ? value : default;
	}

	/// <summary>Значение слота как есть (для составных проверок типа на месте).</summary>
	public static object Raw(string key)
	{
		return AppDomain.CurrentDomain.GetData(key);
	}

	public static void Set(string key, object value)
	{
		AppDomain.CurrentDomain.SetData(key, value);
	}

	/// <summary>Общий для всех загруженных копий сборки объект по ключу; создаётся один раз.
	/// Блокировка — AppDomain: единственный объект, общий для всех копий. typeof(T) любой
	/// копии собственный, lock на нём не общий (так терялась очередь SaveSync: две копии
	/// создавали по очереди, одна затирала другую).</summary>
	public static T GetOrCreate<T>(string key, Func<T> create) where T : class
	{
		var domain = AppDomain.CurrentDomain;
		if (domain.GetData(key) is T shared)
		{
			return shared;
		}
		lock (domain)
		{
			if (domain.GetData(key) is T again)
			{
				return again;
			}
			var created = create();
			domain.SetData(key, created);
			return created;
		}
	}

	/// <summary>Именованная блокировка, общая для всех копий сборки (составные операции над слотами).</summary>
	public static object Gate(string key)
	{
		return GetOrCreate(key, () => new object());
	}
}
