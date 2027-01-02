using System.Collections.Generic;
using VoxelTycoon.Tracks;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Поток позиций транспорта от хоста к клиентам: общие типы и счётчики для диагностики.
public partial class VehiclePositionStream
{
	private sealed class HostSentState
	{
		public string ConnKey;

		public float Pos;

		public float Vel;

		public bool Flipped;

		public float LastIncludedAt = -999f;
	}

	public sealed class ClientSample
	{
		public float CaptureTime;

		public float ReceiveTime;

		public TrackRefDto Front;

		public TrackConnection FrontConn;

		public float FrontPos;

		// хвост по данным хоста (его Front — положение хвоста, Chain — путь «голова → хвост»);
		// null — не прислан
		public ClientSample Tail;

		public float Velocity;

		public byte GameSpeed;

		public bool Flipped;

		public bool Stopped;

		// кэш пути до следующего снимка (строится один раз на пару, а не каждый кадр)
		public ClientSample ChainTo;

		public List<ChainHop> Chain;

		public float ChainTotal;

		// раскладка этой цепочки в плоские массивы для WalkChainPure — заполняется
		// один раз вместе с Chain (см. PackChain), а не в WalkChain каждый кадр
		public float[] ChainEntries;

		public float[] ChainExits;

		public float[] ChainLengths;
	}

	// узел поиска пути: рельс/полоса, сторона входа, пройденные метры, откуда пришли
	private struct ChainNode
	{
		public TrackConnection Conn;

		public float EntryPos;

		public float Dist;

		public int Parent;

		public float ParentExit;

		public bool IsGoal;
	}

	public sealed class ChainHop
	{
		public TrackConnection Conn;

		public float EntryPos;

		public float ExitPos;
	}

	private const float FullRefreshSeconds = 5f;

	private const float StoppedRepeatSeconds = 2f;

	private const float InterpolationDelaySeconds = 0.2f;

	// доля, на которую задержка отрисовки за один пакет подтягивается к целевой (сглаживание)
	private const float RenderDelaySmoothing = 0.2f;

	// на столько часы показа готовы постоять, чтобы не идти назад
	private const float MaxClockHoldSeconds = 1f;

	public const float ExtrapolationCapSeconds = 0.25f;

	private const float ChangePosEpsilon = 0.02f;

	private const float ChangeVelocityEpsilon = 0.3f;

	// скачок машины дальше этого при поправке позиции — «жёсткая» поправка (счётчик ClientHardCorrections)
	private const float HardSnapMeters = 3f;

	// запас (м) под разгон и неточность снимков: шаг между снимками до него — ещё движение
	private const float TeleportSlackMeters = 3f;

	// запас (м) к длине машины при поиске пути «перед → зад» для таблицы предшественников
	private const float SeedSlackMeters = 30f;

	// записей о предшественниках на одну машину: после потолка таблица начинается заново
	// (далеко позади машины связей, на которых она ещё стоит, не остаётся)
	private const int MaxKnownPredecessors = 512;

	// во сколько раз запись может перерасти MaxKnownPredecessors до аварийной очистки
	private const int PredecessorHardCapFactor = 4;

	private const float MaxChainMeters = 60f;

	// потолок поиска пути между снимками (x8, быстрый поезд, редкие пакеты) и число узлов поиска — защита кадра
	private const float MaxChainSearchMeters = 1500f;

	private const int MaxChainNodes = 1500;

	// продвижение вперёд по пути без развилок (экстраполяция): шагов не больше
	private const int MaxAdvanceHops = 64;

	public long HostBytesQueued;

	private const float ZoneRadiusUnits = 450f;

	private const float ZoneGraceSeconds = 3f;

	private float _clockOffset = float.MaxValue;

	// время хоста, на которое машины поставлены в прошлый раз: назад оно не идёт
	private float _shownHostNow = float.MinValue;


	private float _renderDelay = InterpolationDelaySeconds;

	public float ClientRenderDelayMs => _renderDelay * 1000f;

	public float ClientClockOffsetMs
	{
		get
		{
			if (_clockOffset != float.MaxValue)
			{
				return _clockOffset * 1000f;
			}
			return 0f;
		}
	}
}
