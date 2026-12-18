using System;
using System.Text;

namespace VoxelTycoonMP.Net;

// Водяной знак релизной копии (шаг 4 docs/RELEASE_PROTECTION_PLAN.md): в рабочей сборке тут пусто —
// метку получателя вписывает tools/release/stamp_watermark.ps1 ПОСЛЕ обфускации, побайтно, прямо в DLL,
// без пересборки. Хост видит значение во входящем Hello (трейс в логе + в запросе "разрешить вход?"
// для незнакомого Steam-аккаунта). Если кто-то распространит скопированную сборку, значение можно
// прочитать прямо из файла (tools/release/read_watermark.ps1), даже не дожидаясь, пока с неё зайдут.
internal static class ReleaseWatermark
{
	// 8 байт магии "VTMPWM01" + 32 байта под UTF8-метку получателя (остаток — нули). Это НЕ строковый
	// литерал (его прячет HideStrings и байты меняются), а константный байтовый массив — компилятор
	// кладёт его одним куском в данные модуля (RVA), и обфускатор его не трогает. stamp_watermark.ps1 /
	// read_watermark.ps1 ищут этот паттерн побайтно — не менять длину/магию без правки обоих скриптов.
	private static readonly byte[] _blob = new byte[40]
	{
		0x56, 0x54, 0x4D, 0x50, 0x57, 0x4D, 0x30, 0x31, // "VTMPWM01"
		0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
		0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
	};

	private const int MagicLength = 8;

	public static string Value
	{
		get
		{
			try
			{
				int zero = Array.IndexOf(_blob, (byte)0, MagicLength);
				int end = zero < 0 ? _blob.Length : zero;
				int len = end - MagicLength;
				return len <= 0 ? "" : Encoding.UTF8.GetString(_blob, MagicLength, len);
			}
			catch (Exception ex)
			{
				MpLog.Swallowed("ReleaseWatermark.Value", ex);
				return "";
			}
		}
	}
}
