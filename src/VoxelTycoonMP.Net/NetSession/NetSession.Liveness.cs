using System;
using System.Collections.Generic;

namespace VoxelTycoonMP.Net;

// Живость: RTT/простой пиров, счётчики трафика, детект потери хоста (link-lost).
public partial class NetSession
{
	// Часы живости: Stopwatch вместо UnityEngine.Time — ECall Unity падает в
	// консольных хостах (SecurityException, поймано protocoltest). Монотонно, секунды.
	// Учёт трафика по типам кадров (байты; вид 30с в HEALTH): 0=prio-json, 1=json,
	// 2=stream, 3=save, 4=pos-json, 5=pos-bin, 6=cargo-bin, 7=прочее
	private const int TxKindSlots = 8;

	// Слот AppDomain, а не per-copy static: счётчики пишут разные копии сборки
	// (меню-копия во время join шлёт свои кадры, мир-копия — позиции/курсоры),
	// а читает их копия мира (DescribeTraffic/TotalsSummary) — per-copy массив
	// терял трафик чужой копии. long[] — BCL-тип, в слотах допустимы только они
	// (см. SharedState); Interlocked по элементам одного массива виден всем копиям.
	private static long[] TxBytes => GetShared("VTMP.Net.TxBytes", () => new long[TxKindSlots]);

	// накопительно за сессию: отчёт здоровья читает его, не сбрасывая счётчики лога
	private static long[] TxBytesTotal => GetShared("VTMP.Net.TxBytesTotal", () => new long[TxKindSlots]);

	private static void NoteTxBytes(byte kind, int length)
	{
		try
		{
			int bucket = (kind is >= 1 and <= 6) ? kind : 7;
			System.Threading.Interlocked.Add(ref TxBytes[bucket], length);
			System.Threading.Interlocked.Add(ref TxBytesTotal[bucket], length);
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.NoteTxBytes", swallowed);
		}
	}

	/// <summary>Сколько байт поставлено в отправку за всё время.</summary>
	public static long TotalSentBytes
	{
		get
		{
			long total = 0;
			for (int i = 1; i <= 7; i++)
			{
				total += System.Threading.Interlocked.Read(ref TxBytesTotal[i]);
			}
			return total;
		}
	}

	/// <summary>Отправлено за всё время: общий объём и по видам кадров.</summary>
	public static string TotalsSummary()
	{
		long total = TotalSentBytes;
		long Kb(int index) => System.Threading.Interlocked.Read(ref TxBytesTotal[index]) / 1024;
		return $"{total / 1024} КБ (JSON {Kb(1)}, позиции {Kb(5)}, груз {Kb(6)}, прочее/курсоры {Kb(7)})";
	}

	/// <summary>Сводка трафика с последнего вызова (байты по типам кадров за окно).</summary>
	public static string DescribeTraffic()
	{
		try
		{
			string[] perKind = new string[TxKindSlots];
			long total = 0;
			for (int i = 1; i <= 7; i++)
			{
				long bytes = System.Threading.Interlocked.Exchange(ref TxBytes[i], 0);
				total += bytes;
				perKind[i] = bytes.ToString();
			}
			return $"{total}B [json={perKind[1]} stream={perKind[2]} save={perKind[3]} posJ={perKind[4]} posB={perKind[5]} "
				+ $"cargoB={perKind[6]} other={perKind[7]}] {FrameCompression.TakeSummary()}";
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("NetSession.DescribeTraffic", swallowed);
			return "?";
		}
	}

	private static float LivenessNow()
	{
		return (float)(System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency);
	}

	/// <summary>Транспортный RTT пира (Steam); false — транспорт без RTT или пир не найден.</summary>
	public static bool TryGetPeerRttMs(int peerKey, out int rttMs)
	{
		rttMs = 0;
		try
		{
			if (PeerObjects.TryGetValue(peerKey, out object peerObject))
			{
				if (peerObject is SteamPeerConnection connection)
				{
					return connection.TryGetRttMs(out rttMs);
				}
				// Соединение мог зарегистрировать другая копия сборки (клиентский вход
				// из меню): тогда «is SteamPeerConnection» ложно, и транспортный RTT Steam
				// был бы недостижим весь сеанс — PingSync всегда мерил бы очереди ping-pong'ом.
				// Зовём TryGetRttMs по имени типа: сигнатура из BCL-типов (bool, out int),
				// вызов между копиями безопасен — тот же приём, что HandleOf в SteamSnsTransport.
				if (peerObject != null && peerObject.GetType().Name == nameof(SteamPeerConnection))
				{
					var method = peerObject.GetType().GetMethod(nameof(SteamPeerConnection.TryGetRttMs),
						System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
						| System.Reflection.BindingFlags.NonPublic);
					object[] args = { 0 };
					if (method != null && method.Invoke(peerObject, args) is true)
					{
						rttMs = (int)args[0];
						return true;
					}
				}
			}
		}
		catch (Exception exNet)
		{
			MpLog.Dbg($"NetSession.TryGetPeerRttMs failed: {exNet.Message}");
		}
		return false;
	}

	/// <summary>Пиры без прикладных кадров дольше таймаута (тихая смерть транспорта).</summary>
	public static List<int> DeadPeersNow()
	{
		return Liveness.DeadPeers(LivenessNow()) ?? new List<int>();
	}

	public static float PeerIdleSeconds(int peerKey)
	{
		return Liveness.IdleSeconds(peerKey, LivenessNow());
	}

	/// <summary>Гость догрузил мир: хост всё это время молчал законно (мир передан, ждёт ClientReady),
	/// поэтому тишину хоста считаем с этого момента.</summary>
	public static void RestartHostSilence()
	{
		Liveness.RestartSilence(0, LivenessNow());
	}

	private static void RaiseLinkLost(int generation)
	{
		lock (SharedState.Gate("VTMP.LinkLostGen.Gate"))
		{
			SharedState.Set(KeyLinkLostGen, generation);
		}
	}

	private static void ClearLinkLostAtMost(int generation)
	{
		lock (SharedState.Gate("VTMP.LinkLostGen.Gate"))
		{
			if (SharedState.Raw(KeyLinkLostGen) is int lostGeneration && lostGeneration <= generation)
			{
				SharedState.Set(KeyLinkLostGen, null);
			}
		}
	}

	public void FlagHostDisconnected()
	{
		RaiseLinkLost(SessionGeneration);
	}

	public bool ConsumeHostDisconnected()
	{
		lock (SharedState.Gate("VTMP.LinkLostGen.Gate"))
		{
			if (SharedState.Raw(KeyLinkLostGen) is int lostGeneration)
			{
				if (lostGeneration == SessionGeneration)
				{
					SharedState.Set(KeyLinkLostGen, null);
					return true;
				}
				MpLog.Dbg($"LinkLost stale generation {lostGeneration} != {SessionGeneration} — ignored");
				SharedState.Set(KeyLinkLostGen, null);
			}
		}
		return false;
	}
}
