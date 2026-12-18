using System;
using System.Collections.Generic;
using System.Reflection;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Чтение и запись внутренних счётчиков статистики игры (через рефлексию).
internal static class CounterSyncHelper
{
	private static readonly HashSet<string> _missingLogged = new();

	private static FieldInfo _intDataField;

	private static FieldInfo _doubleDataField;

	private static FieldInfo _floatDataField;

	private static PropertyInfo _floatLifetimeProp;

	private static FieldInfo _currentDayFieldFloat;

	private static FieldInfo _currentIndexFieldFloat;

	private static bool _readFloatFailedLogged;

	private static FieldInfo _currentDayFieldInt;

	private static FieldInfo _currentIndexFieldInt;

	private static FieldInfo _currentDayFieldDouble;

	private static FieldInfo _currentIndexFieldDouble;

	private static PropertyInfo _intLifetimeProp;

	private static PropertyInfo _doubleLifetimeProp;

	private static FieldInfo _periodCurrentField;

	private static FieldInfo _periodPreviousField;

	private static FieldInfo _periodIndexField;

	private static PropertyInfo _periodLifetimeProp;

	private static bool _readIntFailedLogged;

	private static bool _readDoubleFailedLogged;

	private static bool _readPeriodFailedLogged;

	internal static (long[] data, long lifetime, int day, int index) ReadIntCounter(object counter)
	{
		if (counter == null)
		{
			return (data: null, lifetime: 0, day: 0, index: 0);
		}
		try
		{
			int[] counterData = Resolve(typeof(TimeSpanCounter<int>), "_data", ref _intDataField)?.GetValue(counter) as int[];
			long[] widenedData = null;
			if (counterData != null)
			{
				widenedData = new long[counterData.Length];
				for (int i = 0; i < counterData.Length; i++)
				{
					widenedData[i] = counterData[i];
				}
			}
			long lifetimeValue = 0;
			var lifetimeProp = ResolveProp(typeof(TimeSpanCounter<int>), "Lifetime", ref _intLifetimeProp);
			if (lifetimeProp != null)
			{
				lifetimeValue = (int)lifetimeProp.GetValue(counter);
			}
			int currentDay = ReadIntFieldOnBase(typeof(TimeSpanCounter<int>), "_currentDay", ref _currentDayFieldInt, counter);
			int currentIndex = ReadIntFieldOnBase(typeof(TimeSpanCounter<int>), "_currentIndex", ref _currentIndexFieldInt, counter);
			return (data: widenedData, lifetime: lifetimeValue, day: currentDay, index: currentIndex);
		}
		catch (Exception ex)
		{
			LogReadFailureOnce(ref _readIntFailedLogged, "ReadIntCounter", ex);
			return (data: null, lifetime: 0, day: 0, index: 0);
		}
	}

	internal static (double[] data, double lifetime, int day, int index) ReadDoubleCounter(object counter)
	{
		if (counter == null)
		{
			return (data: null, lifetime: 0.0, day: 0, index: 0);
		}
		try
		{
			double[] clonedData =
				(Resolve(typeof(TimeSpanCounter<double>), "_data", ref _doubleDataField)?.GetValue(counter) is double[] counterData)
				? ((double[])counterData.Clone())
				: null;
			double lifetimeValue = 0.0;
			var lifetimeProp = ResolveProp(typeof(TimeSpanCounter<double>), "Lifetime", ref _doubleLifetimeProp);
			if (lifetimeProp != null)
			{
				lifetimeValue = (double)lifetimeProp.GetValue(counter);
			}
			int currentDay = ReadIntFieldOnBase(typeof(TimeSpanCounter<double>), "_currentDay", ref _currentDayFieldDouble, counter);
			int currentIndex = ReadIntFieldOnBase(typeof(TimeSpanCounter<double>), "_currentIndex", ref _currentIndexFieldDouble, counter);
			return (data: clonedData, lifetime: lifetimeValue, day: currentDay, index: currentIndex);
		}
		catch (Exception ex)
		{
			LogReadFailureOnce(ref _readDoubleFailedLogged, "ReadDoubleCounter", ex);
			return (data: null, lifetime: 0.0, day: 0, index: 0);
		}
	}

	internal static (double[] data, double lifetime, int day, int index) ReadFloatCounter(object counter)
	{
		if (counter == null)
		{
			return (data: null, lifetime: 0.0, day: 0, index: 0);
		}
		try
		{
			float[] counterData = Resolve(typeof(TimeSpanCounter<float>), "_data", ref _floatDataField)?.GetValue(counter) as float[];
			double[] widenedData = null;
			if (counterData != null)
			{
				widenedData = new double[counterData.Length];
				for (int i = 0; i < counterData.Length; i++)
				{
					widenedData[i] = counterData[i];
				}
			}
			double lifetimeValue = 0.0;
			var lifetimeProp = ResolveProp(typeof(TimeSpanCounter<float>), "Lifetime", ref _floatLifetimeProp);
			if (lifetimeProp != null)
			{
				lifetimeValue = (float)lifetimeProp.GetValue(counter);
			}
			int currentDay = ReadIntFieldOnBase(typeof(TimeSpanCounter<float>), "_currentDay", ref _currentDayFieldFloat, counter);
			int currentIndex = ReadIntFieldOnBase(typeof(TimeSpanCounter<float>), "_currentIndex", ref _currentIndexFieldFloat, counter);
			return (data: widenedData, lifetime: lifetimeValue, day: currentDay, index: currentIndex);
		}
		catch (Exception ex)
		{
			LogReadFailureOnce(ref _readFloatFailedLogged, "ReadFloatCounter", ex);
			return (data: null, lifetime: 0.0, day: 0, index: 0);
		}
	}

	internal static bool WriteFloatCounter(object counter, double[] data, double lifetime, int day, int index)
	{
		if (counter == null || data == null)
		{
			return false;
		}
		try
		{
			var dataField = Resolve(typeof(TimeSpanCounter<float>), "_data", ref _floatDataField);
			if (dataField == null)
			{
				return false;
			}
			if (dataField.GetValue(counter) is not float[] counterData)
			{
				MpLog.Error("CS: _data null float");
				return false;
			}
			if (data.Length != counterData.Length)
			{
				// Разные длины окна (разные версии игры): поэлементная копия ломает семантику
				// кольца (GetIndex считает смещения по длине массива) — счётчик не трогаем.
				MpLog.Dbg($"CS: counter data length mismatch {data.Length} != {counterData.Length} — skipped");
				return false;
			}
			for (int i = 0; i < data.Length; i++)
			{
				counterData[i] = (float)data[i];
			}
			bool fieldsSet = SetIntFieldOnBase(typeof(TimeSpanCounter<float>), "_currentDay", ref _currentDayFieldFloat, counter, day);
			fieldsSet &= SetIntFieldOnBase(typeof(TimeSpanCounter<float>), "_currentIndex", ref _currentIndexFieldFloat, counter, index);
			var lifetimeProp = ResolveProp(typeof(TimeSpanCounter<float>), "Lifetime", ref _floatLifetimeProp);
			if (lifetimeProp != null && lifetimeProp.CanWrite)
			{
				lifetimeProp.SetValue(counter, (float)lifetime, null);
			}
			return fieldsSet;
		}
		catch (Exception ex)
		{
			MpLog.Error($"WriteFloatCounter: {ex.Message}");
			return false;
		}
	}

	internal static bool WriteIntCounter(object counter, long[] data, long lifetime, int day, int index)
	{
		if (counter == null || data == null)
		{
			return false;
		}
		try
		{
			var dataField = Resolve(typeof(TimeSpanCounter<int>), "_data", ref _intDataField);
			if (dataField == null)
			{
				return false;
			}
			if (dataField.GetValue(counter) is not int[] counterData)
			{
				MpLog.Error("CS: _data null int");
				return false;
			}
			if (data.Length != counterData.Length)
			{
				// Разные длины окна (разные версии игры): поэлементная копия ломает семантику
				// кольца (GetIndex считает смещения по длине массива) — счётчик не трогаем.
				MpLog.Dbg($"CS: counter data length mismatch {data.Length} != {counterData.Length} — skipped");
				return false;
			}
			for (int i = 0; i < data.Length; i++)
			{
				counterData[i] = (int)data[i];
			}
			bool fieldsSet = SetIntFieldOnBase(typeof(TimeSpanCounter<int>), "_currentDay", ref _currentDayFieldInt, counter, day);
			fieldsSet &= SetIntFieldOnBase(typeof(TimeSpanCounter<int>), "_currentIndex", ref _currentIndexFieldInt, counter, index);
			var lifetimeProp = ResolveProp(typeof(TimeSpanCounter<int>), "Lifetime", ref _intLifetimeProp);
			if (lifetimeProp != null && lifetimeProp.CanWrite)
			{
				lifetimeProp.SetValue(counter, (int)lifetime, null);
			}
			return fieldsSet;
		}
		catch (Exception ex)
		{
			MpLog.Error($"WriteIntCounter: {ex.Message}");
			return false;
		}
	}

	internal static bool WriteDoubleCounter(object counter, double[] data, double lifetime, int day, int index)
	{
		if (counter == null || data == null)
		{
			return false;
		}
		try
		{
			var dataField = Resolve(typeof(TimeSpanCounter<double>), "_data", ref _doubleDataField);
			if (dataField == null)
			{
				return false;
			}
			if (dataField.GetValue(counter) is not double[] counterData)
			{
				MpLog.Error("CS: _data null double");
				return false;
			}
			if (data.Length != counterData.Length)
			{
				// Разные длины окна (разные версии игры): поэлементная копия ломает семантику
				// кольца (GetIndex считает смещения по длине массива) — счётчик не трогаем.
				MpLog.Dbg($"CS: counter data length mismatch {data.Length} != {counterData.Length} — skipped");
				return false;
			}
			for (int i = 0; i < data.Length; i++)
			{
				counterData[i] = data[i];
			}
			bool fieldsSet = SetIntFieldOnBase(typeof(TimeSpanCounter<double>), "_currentDay", ref _currentDayFieldDouble, counter, day);
			fieldsSet &= SetIntFieldOnBase(typeof(TimeSpanCounter<double>), "_currentIndex", ref _currentIndexFieldDouble, counter, index);
			var lifetimeProp = ResolveProp(typeof(TimeSpanCounter<double>), "Lifetime", ref _doubleLifetimeProp);
			if (lifetimeProp != null && lifetimeProp.CanWrite)
			{
				lifetimeProp.SetValue(counter, lifetime, null);
			}
			return fieldsSet;
		}
		catch (Exception ex)
		{
			MpLog.Error($"WriteDoubleCounter: {ex.Message}");
			return false;
		}
	}

	internal static (int current, int previous, int periodIndex, int lifetime) ReadIntPeriodCounter(object counter)
	{
		if (counter == null)
		{
			return (current: 0, previous: 0, periodIndex: 0, lifetime: 0);
		}
		try
		{
			int currentValue = ReadIntFieldOnBase(typeof(PeriodCounter<int>), "_currentValue", ref _periodCurrentField, counter);
			int previousValue = ReadIntFieldOnBase(typeof(PeriodCounter<int>), "_previousValue", ref _periodPreviousField, counter);
			int periodIndexValue = ReadIntFieldOnBase(typeof(PeriodCounter<int>), "_periodIndex", ref _periodIndexField, counter);
			int lifetimeValue = 0;
			var lifetimeProp = ResolveProp(typeof(PeriodCounter<int>), "LifetimeValue", ref _periodLifetimeProp);
			if (lifetimeProp != null)
			{
				lifetimeValue = (int)lifetimeProp.GetValue(counter);
			}
			return (current: currentValue, previous: previousValue, periodIndex: periodIndexValue, lifetime: lifetimeValue);
		}
		catch (Exception ex)
		{
			LogReadFailureOnce(ref _readPeriodFailedLogged, "ReadIntPeriodCounter", ex);
			return (current: 0, previous: 0, periodIndex: 0, lifetime: 0);
		}
	}

	internal static bool WriteIntPeriodCounter(object counter, int current, int previous, int periodIndex, int lifetime)
	{
		if (counter == null)
		{
			return false;
		}
		try
		{
			bool fieldsSet = SetIntFieldOnBase(typeof(PeriodCounter<int>), "_currentValue", ref _periodCurrentField, counter, current);
			fieldsSet &= SetIntFieldOnBase(typeof(PeriodCounter<int>), "_previousValue", ref _periodPreviousField, counter, previous);
			fieldsSet &= SetIntFieldOnBase(typeof(PeriodCounter<int>), "_periodIndex", ref _periodIndexField, counter, periodIndex);
			var lifetimeProp = ResolveProp(typeof(PeriodCounter<int>), "LifetimeValue", ref _periodLifetimeProp);
			if (lifetimeProp != null && lifetimeProp.CanWrite)
			{
				lifetimeProp.SetValue(counter, lifetime, null);
			}
			else
			{
				fieldsSet = false;
			}
			return fieldsSet;
		}
		catch (Exception ex)
		{
			MpLog.Error($"WriteIntPeriodCounter: {ex.Message}");
			return false;
		}
	}

	private static FieldInfo Resolve(Type baseType, string name, ref FieldInfo cached)
	{
		if (cached != null)
		{
			return cached;
		}
		cached = baseType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
		if (cached == null)
		{
			LogMissingOnce(baseType, name);
		}
		return cached;
	}

	private static PropertyInfo ResolveProp(Type baseType, string name, ref PropertyInfo cached)
	{
		if (cached != null)
		{
			return cached;
		}
		cached = baseType.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		if (cached == null)
		{
			LogMissingOnce(baseType, name);
		}
		return cached;
	}

	private static int ReadIntFieldOnBase(Type baseType, string name, ref FieldInfo cached, object obj)
	{
		try
		{
			var field = Resolve(baseType, name, ref cached);
			if (field != null && field.GetValue(obj) is int number)
			{
				return number;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"CS: read '{name}': {ex.Message}");
		}
		return 0;
	}

	private static bool SetIntFieldOnBase(Type baseType, string name, ref FieldInfo cached, object obj, int value)
	{
		try
		{
			var field = Resolve(baseType, name, ref cached);
			if (field == null)
			{
				return false;
			}
			field.SetValue(obj, value);
			return true;
		}
		catch (Exception ex)
		{
			MpLog.Error($"CS: set '{name}': {ex.Message}");
			return false;
		}
	}

	private static void LogMissingOnce(Type baseType, string name)
	{
		bool added;
		lock (_missingLogged)
		{
			added = _missingLogged.Add($"{baseType.Name}.{name}");
		}
		if (added)
		{
			MpLog.Error(
				$"CounterSyncHelper: цель не найдена {baseType.Name}.{name} — обновление игры? Синхронизация счётчиков деградировала.");
		}
	}

	private static void LogReadFailureOnce(ref bool logged, string method, Exception ex)
	{
		if (!logged)
		{
			logged = true;
			MpLog.Error($"CounterSyncHelper.{method} failed (дальше тихо): {ex.Message}");
		}
	}
}
