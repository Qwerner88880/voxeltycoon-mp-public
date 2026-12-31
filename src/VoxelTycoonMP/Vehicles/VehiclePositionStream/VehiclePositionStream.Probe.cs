using System;
using UnityEngine;
using VoxelTycoon.Tracks;

namespace VoxelTycoonMP;

// Замер для показателей: работает и вне живого прогона, только считает (без лога и поправок).
public partial class VehiclePositionStream
{
	// расхождение головы берётся с каждой восьмой постановки: этого хватает для среднего,
	// а сотни машин не добавляют кадру заметной работы
	private const int HeadProbeEvery = 8;

	private int _probeSkip;

	internal long ProbeHeadCount { get; private set; }

	internal double ProbeHeadSum { get; private set; }

	internal long ProbeJumps { get; private set; }

	private float _probeHeadMax;

	private float _probeJumpMax;

	/// <summary>Наибольшие расхождение и скачок с прошлого вызова.</summary>
	internal void TakeProbePeaks(out float headMax, out float jumpMax)
	{
		headMax = _probeHeadMax;
		jumpMax = _probeJumpMax;
		_probeHeadMax = _probeJumpMax = 0f;
	}

	private void ProbeHead(Vehicle vehicle, ClientSample sample)
	{
		if (++_probeSkip < HeadProbeEvery)
		{
			return;
		}
		_probeSkip = 0;
		var hostFront = ResolveCached(sample);
		if (hostFront == null || vehicle.FrontBound.Connection == null)
		{
			return;
		}
		float error = (vehicle.FrontBound.Connection.Evaluate(Mathf.Clamp01(vehicle.FrontBound.Position))
			- hostFront.Evaluate(Mathf.Clamp01(sample.FrontPos))).magnitude;
		ProbeHeadCount++;
		ProbeHeadSum += error;
		_probeHeadMax = Math.Max(_probeHeadMax, error);
	}

	// то же правило скачка, что в MeasureRenderStep; дорогие оправдания проверяются только при большом шаге
	private void ProbeJump(float step, ClientSample a, ClientSample b, bool flipChanged, TrackPosition frontBefore, TrackPosition rearBefore)
	{
		if (step <= 2f || flipChanged)
		{
			return;
		}
		float speed = (b?.Velocity ?? a.Velocity) * Math.Max(0, (int)a.GameSpeed);
		if (step <= AllowedRenderStep(speed) || ReversedBetween(a, b) || TeleportedBetween(a, b)
			|| SwapExcused(step, speed, frontBefore, rearBefore, a))
		{
			return;
		}
		ProbeJumps++;
		_probeJumpMax = Math.Max(_probeJumpMax, step);
	}
}
