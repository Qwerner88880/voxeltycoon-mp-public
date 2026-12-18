using System;

namespace VoxelTycoonMP.Net;

// Срок действия релизной копии (шаг 5 docs/RELEASE_PROTECTION_PLAN.md): после даты, вписанной
// tools/release/stamp_expiry.ps1 в уже обфусцированную DLL, мультиплеер (и хост, и клиент) отказывается
// стартовать — тем самым выданная копия не работает бессрочно, даже если её кто-то скопирует.
// В рабочей сборке слот пуст — ограничения нет; в релизной сборке (символ VTMP_RELEASE,
// ставит tools/release/release.ps1) пустой слот — вырезанный стемп, копия считается просроченной:
// обнуление 4 байт за магией снимало срок действия целиком
internal static class ReleaseExpiry
{
	// 8 байт магии "VTMPEXP1" + int32 big-endian дата как yyyyMMdd (0 = без срока) + 4 байта резерва.
	// Не строка — HideStrings и переименование её не трогают; это блок данных в метаданных модуля (RVA),
	// как и ReleaseWatermark._blob. Не менять размер/магию без правки stamp_expiry.ps1/read_expiry.ps1.
	private static readonly byte[] _blob = new byte[16]
	{
		0x56, 0x54, 0x4D, 0x50, 0x45, 0x58, 0x50, 0x31, // "VTMPEXP1"
		0, 0, 0, 0,
		0, 0, 0, 0
	};

	private const int MagicLength = 8;

	// >0 — стемп распакован в дату; 0 — слот пуст (рабочая сборка, без срока);
	// <0 — ненулевой стемп, не являющийся датой (мусор в DLL/слое стемпинга)
	private static int UnpackStamp(out DateTime expiresUtc)
	{
		expiresUtc = default;
		int packed = (_blob[MagicLength] << 24) | (_blob[MagicLength + 1] << 16)
			| (_blob[MagicLength + 2] << 8) | _blob[MagicLength + 3];
		if (packed == 0)
		{
			return 0;
		}
		try
		{
			expiresUtc = new DateTime(packed / 10000, packed / 100 % 100, packed % 100, 0, 0, 0, DateTimeKind.Utc);
			return 1;
		}
		catch (ArgumentOutOfRangeException ex)
		{
			// несуществующие год/месяц/день (мусор в слоте, включая отрицательный packed — у него
			// год <= 0): след остаётся в логе, а исход решает IsExpired — возвращать здесь
			// «без срока» опаснее мусора (тихо отключённая защита копии)
			MpLog.Swallowed("ReleaseExpiry.UnpackStamp", ex);
			return -1;
		}
	}

	// null = без срока действия (рабочая сборка)
	public static DateTime? ExpiresOnUtc
	{
		get
		{
			return UnpackStamp(out DateTime expiresUtc) > 0 ? expiresUtc : (DateTime?)null;
		}
	}

	// true строго ПОСЛЕ последнего разрешённого дня (включительно разрешён сам день ExpiresOnUtc).
	// Повреждённый (ненулевой, но не дата) стемп = true: кривая дата обязана останавливать
	// копию (fail-closed), а не превращаться в вечную «без срока»
	public static bool IsExpired
	{
		get
		{
			int stamp = UnpackStamp(out DateTime expiresUtc);
			if (stamp == 0)
			{
				return VoxelTycoonMP.AntiTamper.ReleaseBuild;
			}
			return stamp < 0 || DateTime.UtcNow.Date > expiresUtc.Date;
		}
	}
}
