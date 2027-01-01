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

	// что было до и после постановки этого кадра
	private readonly struct RenderStep
	{
		public readonly Vector3? Before, After;

		public readonly TrackPosition FrontBefore, RearBefore;

		public readonly bool Flipped;

		public RenderStep(Vector3? before, Vector3? after, TrackPosition frontBefore, TrackPosition rearBefore, bool flipped)
		{
			Before = before;
			After = after;
			FrontBefore = frontBefore;
			RearBefore = rearBefore;
			Flipped = flipped;
		}
	}

	private void ProbeRender(Vehicle vehicle, ClientSample a, ClientSample b, in RenderStep render)
	{
		ProbeHead(vehicle, a);
		ProbeJump(a, b, render);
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
	private void ProbeJump(ClientSample a, ClientSample b, in RenderStep render)
	{
		if (!render.Before.HasValue || !render.After.HasValue)
		{
			return;
		}
		float step = (render.After.Value - render.Before.Value).magnitude;
		if (step <= 2f || render.Flipped)
		{
			return;
		}
		float speed = (b?.Velocity ?? a.Velocity) * Math.Max(0, (int)a.GameSpeed);
		if (step <= AllowedRenderStep(speed) || ReversedBetween(a, b) || TeleportedBetween(a, b)
			|| SwapExcused(step, speed, render.FrontBefore, render.RearBefore, a))
		{
			return;
		}
		ProbeJumps++;
		_probeJumpMax = Math.Max(_probeJumpMax, step);
	}
}
