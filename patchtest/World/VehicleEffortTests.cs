using System;
using VoxelTycoon.Tracks;
using VoxelTycoonMP;

namespace PatchTest;

// Мощность машин у гостя: хост едет по формулам игры, гость видит только округлённую скорость
// десять раз в секунду и должен получить близкую мощность.
internal static class VehicleEffortTests
{
	private static int _failed;

	private static void Check(string name, bool ok, string detail)
	{
		Console.WriteLine((ok ? "PASS " : "FAIL ") + name + " :: " + detail);
		if (!ok) _failed++;
	}

	// Поезд с силами Vehicle.CalcAcceleration; Slope > 0 — уклон тянет назад
	private sealed class Train
	{
		private const float Weight = 200000f;

		private const float FullPower = 2000000f;

		public float Slope;

		public float Power;

		public float Brake;

		public float Forces(Vehicle vehicle, float velocity, float target, float distance, bool useMaxWeight, bool ignoreSlopes)
		{
			float wanted = Weight * (target - velocity);
			float resistance = velocity > 0.1f ? -0.002f * Weight * 9.8f - 8f * velocity * velocity : 0f;
			float force = resistance;
			float needed = wanted - resistance;
			Power = 0f;
			Brake = 0f;
			if (needed > 0f)
			{
				float slope = -Slope * Weight * 9.8f;
				needed -= slope;
				float full = FullPower / Math.Max(velocity, 5f);
				float traction = Math.Min(needed, Math.Min(full, 0.3f * 80000f * 9.8f));
				Power = traction / full;
				force += slope + traction;
			}
			else
			{
				float limit = -0.05f * Weight * 9.8f;
				float braking = Math.Max(needed, limit);
				Brake = braking / limit;
				force += braking;
			}
			return force / Weight * 7f;
		}
	}

	private static (float power, float brake, float guestPower, float guestBrake) Ride(float start, float target,
		float slope, float seconds)
	{
		const float step = 1f / 60f;
		var host = new Train { Slope = slope };
		var guest = new Train { Slope = slope };
		var pace = new VehicleEffort.Pace();
		float velocity = start;
		float seen = start;
		double power = 0, brake = 0, guestPower = 0, guestBrake = 0;
		int counted = 0;
		for (int i = 0; i * step < seconds; i++)
		{
			velocity = Math.Max(0f, velocity + host.Forces(null, velocity, target, 0f, false, false) * step);
			if (i % 6 == 0)
			{
				seen = (float)Math.Round(velocity / 5f * 16f) / 16f * 5f;
			}
			VehicleEffort.Estimate(guest.Forces, null, seen, pace.Next(seen, step));
			// первые секунды гость ещё не видит ускорения
			if (i * step < 2f)
			{
				continue;
			}
			power += host.Power;
			brake += host.Brake;
			guestPower += guest.Power;
			guestBrake += guest.Brake;
			counted++;
		}
		return ((float)(power / counted), (float)(brake / counted), (float)(guestPower / counted), (float)(guestBrake / counted));
	}

	private static void Compare(string name, float start, float target, float slope, float seconds, float tolerance)
	{
		var (power, brake, guestPower, guestBrake) = Ride(start, target, slope, seconds);
		Check(name, Math.Abs(power - guestPower) <= tolerance && Math.Abs(brake - guestBrake) <= tolerance,
			FormattableString.Invariant($"мощность {power:0.00}/{guestPower:0.00}, тормоз {brake:0.00}/{guestBrake:0.00}"));
	}

	public static int Run()
	{
		_failed = 0;
		Console.WriteLine("== VEHICLE EFFORT ==");
		Check("расчёт сил игры найден", VehicleEffort.Bound, "Vehicle.CalcAcceleration");
		Compare("стоит", 0f, 0f, 0f, 5f, 0.001f);
		Compare("разгон", 5f, 60f, 0f, 8f, 0.15f);
		Compare("ровный ход", 20.1f, 20.1f, 0f, 10f, 0.1f);
		Compare("ровный ход на подъёме", 15f, 15f, 0.01f, 10f, 0.1f);
		Compare("теряет ход на подъёме: полная тяга, не тормоз", 40f, 60f, 0.05f, 6f, 0.15f);
		Compare("торможение", 50f, 0f, 0f, 8f, 0.15f);
		Console.WriteLine(_failed == 0 ? "VEHICLE EFFORT: ALL OK" : $"VEHICLE EFFORT: {_failed} FAILED");
		return _failed == 0 ? 0 : 1;
	}
}
