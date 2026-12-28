using System;
using System.Collections.Concurrent;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace VoxelTycoonMP.Net;

// Сериализация сообщений в JSON: поля со значением по умолчанию не пишутся, поэтому сообщение весит сотни байт, а не килобайты.
public static class MpJson
{
	// Настройки — часть wire-формата: не отдаются наружу, иначе любой код мог бы
	// мутировать JsonSerializerSettings (и резолвера в нём) и перекроить глобальный JSON-контракт.
	private static readonly JsonSerializerSettings Settings;

	public static string Serialize(object value)
	{
		return JsonConvert.SerializeObject(value, Formatting.None, Settings);
	}

	public static T Deserialize<T>(string json)
	{
		return JsonConvert.DeserializeObject<T>(json, Settings);
	}

	static MpJson()
	{
		Settings = new JsonSerializerSettings
		{
			NullValueHandling = NullValueHandling.Ignore,
			DefaultValueHandling = DefaultValueHandling.Include,
			ContractResolver = new CompactResolver(),
			// Входящий JSON не должен бесконечно строить вложенные массивы/объекты
			// до полной материализации. 64 — с большим запасом для плоского NetMessage
			// и его DTO; глубже — JsonReaderException, кадр отбрасывается.
			MaxDepth = NetSession.InboundJsonMaxDepth
		};
	}

	/// <summary>Не пишет поля-значения, совпадающие с инициализатором своего класса.
	/// NetMessage — ~115 числовых/флаговых полей, и при Include КАЖДОЕ сообщение несло их
	/// все: камера/TimeSync/пинг весили ~2 КБ вместо сотни байт (лог: "TX CameraPosition
	/// 2048ch"). Глобальный DefaultValueHandling.Ignore опасен: он сравнивает с default(T),
	/// а у полей есть инициализаторы (Perm* = true, LoanCount = -1, CityId = -1, NaN…) —
	/// опущенный false/0 на приёме превращался бы в true/-1. Здесь «по умолчанию» =
	/// значение в свежесозданном экземпляре того же класса: поле опускается ровно тогда,
	/// когда десериализатор и так его восстановит. Тип «Type» пишется всегда — на него
	/// опираются строковые парсеры (NetSession.ExtractType, HostPeerRegistry).</summary>
	private sealed class CompactResolver : DefaultContractResolver
	{
		private static readonly ConcurrentDictionary<Type, object> _fresh = new();

		protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization)
		{
			var property = base.CreateProperty(member, memberSerialization);
			try
			{
				var owner = member.ReflectedType ?? member.DeclaringType;
				// по сборке, а не по пространству имён: свои типы лежат в нескольких пространствах имён
				if (owner == null || owner.Assembly != typeof(MpJson).Assembly)
				{
					return property;
				}
				if (property.PropertyName == "Type"
					|| property.PropertyType == null
					|| !property.PropertyType.IsValueType
					|| property.DefaultValueHandling.HasValue)
				{
					return property;
				}
				object fresh = FreshOf(owner);
				if (fresh == null)
				{
					return property;
				}
				object initial = (member is FieldInfo field)
					? field.GetValue(fresh)
					: ((member is PropertyInfo prop && prop.CanRead && prop.GetIndexParameters().Length == 0)
						? prop.GetValue(fresh, null)
						: null);
				if (initial == null && Nullable.GetUnderlyingType(property.PropertyType) == null)
				{
					return property;
				}
				property.DefaultValue = initial;
				property.DefaultValueHandling = DefaultValueHandling.Ignore;
			}
			catch (Exception swallowed)
			{
				// без компактной схемы поле просто пишется всегда — безопасный откат,
				// но не молча: какие поля откатились — видно в SwallowedSummary
				MpLog.Swallowed($"CompactResolver.CreateProperty: {member.DeclaringType?.Name}.{member.Name}", swallowed);
			}
			return property;
		}

		private static object FreshOf(Type type)
		{
			return _fresh.GetOrAdd(type, t =>
			{
				try
				{
					if (t.IsAbstract || t.IsInterface || t.ContainsGenericParameters)
					{
						return null;
					}
					if (t.IsValueType)
					{
						return Activator.CreateInstance(t);
					}
					var ctor = t.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
						null, Type.EmptyTypes, null);
					return ctor?.Invoke(null);
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("CompactResolver.FreshOf", swallowed);
					return null;
				}
			});
		}
	}
}
