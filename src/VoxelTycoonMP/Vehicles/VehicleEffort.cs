using System;
using System.Reflection;
using UnityEngine;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP;

/// <summary>Мощность и торможение машин у клиента. Игра получает их из расчёта движения, а он идёт
/// только на хосте: у гостя двигатель стоял на нуле (дым, звук, мощность в окне машины). Хост их не
/// присылает, поэтому клиент отдаёт расчёту сил самой игры скорость и ускорение из потока позиций —
/// масса, уклон, сопротивление и предел тяги учитываются как у хоста. Саму машину расчёт не двигает.</summary>
public static class VehicleEffort
{
	/// <summary>Vehicle.CalcAcceleration: скорость, целевая скорость, доступный путь, максимальная масса, без уклонов.
	/// Последний вызов оставляет в машине её мощность и торможение.</summary>
	public delegate float ForceModel(Vehicle vehicle, float velocity, float targetVelocity, float distance,
		bool useMaxWeight, bool ignoreSlopes);

	/// <summary>Сглаженная скорость одной машины. Скорость в пакете округлена до 1/16, и разница соседних
	/// снимков плавно разгоняющегося поезда — это ноль либо рывок; ускорение видно только на отрезке.</summary>
	public sealed class Pace
	{
		private const float SmoothingSeconds = 1.5f;

		// шаг округления в скорости игры (1/16 * 5): отличие в его пределах — ровный ход
		private const float RoundingStep = 0.313f;

		private float? _smoothed;

		/// <summary>Ускорение за секунду игрового времени.</summary>
		public float Next(float velocity, float gameSeconds)
		{
			float lag = velocity - (_smoothed ?? velocity);
			_smoothed = velocity - lag * Math.Max(0f, 1f - gameSeconds / SmoothingSeconds);
			return Math.Abs(lag) > RoundingStep ? lag / SmoothingSeconds : 0f;
		}
	}

	// Vehicle.ScaleAcceleration: игровое ускорение в 7 раз больше того, что даёт сила
	private const float AccelerationScale = 7f;

	// путь до цели нужен игре только для остановки в точке; клиенту — заведомо большой
	private const float FarAway = 1000000f;

	private static readonly ForceModel GameForces = BindForces("CalcAcceleration");

	public static bool Bound => GameForces != null;

	private static ForceModel BindForces(string name)
	{
		var method = typeof(Vehicle).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
		return method?.CreateDelegate(typeof(ForceModel)) as ForceModel;
	}

	internal static void Update(Vehicle vehicle, Pace pace)
	{
		if (GameForces != null)
		{
			Estimate(GameForces, vehicle, vehicle.Velocity, pace.Next(vehicle.Velocity, Time.deltaTime));
		}
	}

	public static void Estimate(ForceModel forces, Vehicle vehicle, float velocity, float acceleration)
	{
		if (acceleration < 0f && forces(vehicle, velocity, velocity, FarAway, false, false) < -0.001f)
		{
			// удержать скорость не хватает и полной тяги: машина теряет ход на подъёме, а не тормозит
			return;
		}
		forces(vehicle, velocity, Math.Max(0f, velocity + acceleration / AccelerationScale), FarAway, false, false);
	}
}
