using System;
using System.IO;
using VoxelTycoonMP;
using VoxelTycoon.Serialization;
using System.Collections.Generic;
using System.Linq;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using K4os.Compression.LZ4.Streams;
using VoxelTycoonMP.Net;

// Докачка мира: после обрыва гость получает только недостающее, а собранный файл байт в байт
// равен файлу хоста. Раньше любой обрыв начинал скачивание с нуля.
internal static class WorldBlocksTests
{
	private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

	private static int _failed;

	private static void Check(string name, bool ok, string detail = "")
	{
		Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(ok || detail.Length == 0 ? "" : " :: " + detail)}");
		_failed += ok ? 0 : 1;
	}

	public static int Run()
	{
		_failed = 0;
		// библиотеки игры собраны против разных версий xxHash: Unity их не различает, .NET различает
		AppDomain.CurrentDomain.AssemblyResolve += (_, missing) => missing.Name.StartsWith("K4os.Hash.xxHash,", StringComparison.Ordinal)
			? Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "K4os.Hash.xxHash.dll"))
			: null;
		byte[] body = Body(6 * 1024 * 1024, 1);
		CheckFormat(body);
		CheckBadInput(body);
		CheckTransfer(body);
		CheckGuestCopy(body);
		return _failed;
	}

	private static void CheckFormat(byte[] body)
	{
		byte[] file = SaveFile(body, "день 1");
		var world = WorldBlocks.FromFile(file, file.Length, cutShort: false);
		Check("файл мира собирается из кусков байт в байт", Same(world.ToFile(), file));

		// тот же мир минуту спустя: другая дата, вставка в середине, правка в конце
		byte[] later = new byte[body.Length + 100];
		Buffer.BlockCopy(body, 0, later, 0, 2000000);
		Buffer.BlockCopy(body, 2000000, later, 2000100, body.Length - 2000000);
		later[later.Length - 500] ^= 1;
		byte[] laterFile = SaveFile(later, "день 1, минутой позже");
		var laterWorld = WorldBlocks.FromFile(laterFile, laterFile.Length, cutShort: false);
		var guest = WorldBlocks.FromIndex(laterWorld.ToIndex());
		guest.TakeFrom(world);
		Check("после небольших правок узнаётся почти весь мир", guest.HeldPercent >= 90 && !guest.Complete, guest.HeldPercent + "%");
		byte[] missing = laterWorld.MissingFor(guest.HeldMask());
		guest.Accept(missing, missing.Length);
		Check("с присланными кусками выходит новый мир, а не старый", guest.Complete && Same(guest.ToFile(), laterFile));

		var cut = WorldBlocks.FromFile(file, file.Length * 6 / 10, cutShort: true);
		var resumed = WorldBlocks.FromIndex(world.ToIndex());
		resumed.TakeFrom(cut);
		Check("обрыв на 60%: скачанное не пропадает", resumed.HeldPercent is >= 50 and < 100, resumed.HeldPercent + "%");
		missing = world.MissingFor(resumed.HeldMask());
		resumed.Accept(missing, missing.Length / 2);
		int half = resumed.HeldPercent;
		string rest = resumed.HeldMask();
		Check("обрыв докачки: пришедшие целиком куски тоже остаются", half > 60 && !resumed.Complete, half + "%");
		missing = world.MissingFor(rest);
		resumed.Accept(missing, missing.Length);
		Check("после двух обрывов мир собран верно", resumed.Complete && Same(resumed.ToFile(), file));
	}

	private static void CheckBadInput(byte[] body)
	{
		byte[] file = SaveFile(body, "x");
		var world = WorldBlocks.FromFile(file, file.Length, cutShort: false);
		Check("обрыв внутри заголовка — кусков нет, а не сбой",
			WorldBlocks.FromFile(file, 0, true) == null && WorldBlocks.FromFile(file, 5, true) == null && WorldBlocks.FromFile(file, 12, true) == null);
		byte[] index = Convert.FromBase64String(world.ToIndex());
		Check("список, обрезанный посередине куска, отвергнут", WorldBlocks.FromIndex(Convert.ToBase64String(index, 0, index.Length - 3)) == null);
		byte[] huge = (byte[])index.Clone();
		BitConverter.GetBytes(int.MaxValue).CopyTo(huge, 16);
		Check("кусок невозможной длины отвергнут", WorldBlocks.FromIndex(Convert.ToBase64String(huge)) == null);
		BitConverter.GetBytes(-1).CopyTo(huge = (byte[])index.Clone(), 4);
		Check("отрицательная длина мира отвергнута", WorldBlocks.FromIndex(Convert.ToBase64String(huge)) == null);
		Check("отметки другого размера отвергнуты", world.MissingFor(Convert.ToBase64String(new byte[1])) == null);
	}

	// Настоящие методы хоста и гостя: оффер -> обрыв -> новый оффер -> недостающее -> мир на месте
	private static void CheckTransfer(byte[] body)
	{
		string last = Path.Combine(Path.GetTempPath(), "vtmp-last-" + Guid.NewGuid().ToString("N") + ".bin");
		try
		{
			var host = new SaveSync(new NetSession());
			var guest = new SaveSync(new NetSession()) { LastWorldPath = () => last };
			Check("гостю без кусков предложить нечего — мир придёт целиком", !SaveSync.HoldsWorldPieces);

			byte[] file = SaveFile(body, "первый оффер");
			byte[] whole = Gzip(file);
			Interrupt(guest, whole, whole.Length * 6 / 10, missingOnly: false);
			Check("после обрыва гость сообщает, что часть мира у него есть", SaveSync.HoldsWorldPieces);

			// хост сохранил мир заново: файл другой, мир почти тот же
			byte[] changed = (byte[])body.Clone();
			changed[3000000] ^= 1;
			byte[] secondFile = SaveFile(changed, "второй оффер");
			string held = Offer(host, guest, secondFile);
			byte[] missing = Missing(host, held, secondFile);
			Check("после обрыва на 60% хост шлёт меньше половины мира", missing != null && missing.Length < whole.Length / 2,
				$"{missing?.Length} из {whole.Length}");
			Interrupt(guest, missing, missing.Length / 2, missingOnly: true);

			string heldAfter = Offer(host, guest, secondFile);
			byte[] tail = Missing(host, heldAfter, secondFile);
			Check("второй обрыв тоже не начинает докачку сначала", tail != null && tail.Length < missing.Length * 3 / 4,
				$"{tail?.Length} из {missing.Length}");
			byte[] assembled = (byte[])Call(guest, "AssembleWorld", Gunzip(tail));
			Check("гость собрал ровно тот файл, который предложил хост", Same(assembled, secondFile));

			Call(guest, "RememberWorld", assembled);
			for (int i = 0; i < 300 && !File.Exists(last); i++)
			{
				System.Threading.Thread.Sleep(10);
			}
			Check("полученный мир остаётся для следующего входа", File.Exists(last) && Same(File.ReadAllBytes(last), secondFile));
			byte[] thirdFile = SaveFile(changed, "третий оффер");
			byte[] small = Missing(host, Offer(host, guest, thirdFile), thirdFile);
			Check("повторный вход качает только изменившееся", small != null && small.Length < whole.Length / 10, $"{small?.Length}");

			Check("отметки к другому файлу хост не использует — мир уходит целиком",
				Call(host, "PackMissing", heldAfter, "другой хэш", int.MaxValue) == null);
			Check("куски выходят не меньше целого мира — уходит целый мир",
				Call(host, "PackMissing", heldAfter, Hash(thirdFile), 1) == null);
			Call(host, "ForgetHostBlocks");
			Check("хост не держит мир в памяти после передачи", Missing(host, heldAfter, thirdFile) == null);

			Call(guest, "ForgetPieces", true);
			Check("не сошёлся файл — куски выброшены, следующая попытка качает целиком", !SaveSync.HoldsWorldPieces);

			Interrupt(guest, whole, whole.Length / 2, missingOnly: false, export: true);
			Check("недокачанная копия «для себя» за часть мира не считается", !SaveSync.HoldsWorldPieces);
		}
		finally
		{
			File.Delete(last);
		}
	}

	private static string Offer(SaveSync host, SaveSync guest, byte[] file)
	{
		var offer = new NetMessage { WorldIndex = (string)Call(host, "BuildWorldIndex", file, Hash(file)) };
		return (string)Call(guest, "TakeHeldBlocks", offer);
	}

	private static byte[] Missing(SaveSync host, string held, byte[] file)
	{
		return (byte[])Call(host, "PackMissing", held, Hash(file), int.MaxValue);
	}

	// Пришло received байт сжатых данных, и связь оборвалась
	private static void Interrupt(SaveSync guest, byte[] packed, int received, bool missingOnly, bool export = false)
	{
		var incoming = new MemoryStream();
		incoming.Write(packed, 0, received);
		Set(guest, "_incoming", incoming);
		Set(guest, "_incomingCompressed", true);
		Set(guest, "_incomingMissingOnly", missingOnly);
		Set(guest, "_incomingIsExport", export);
		guest.ResetIncomingTransfer();
	}

	// Копия мира для гостя делается из файла хоста: второе сохранение удваивало замирание на входе
	private static void CheckGuestCopy(byte[] body)
	{
		string folder = Path.Combine(Path.GetTempPath(), "vtmp_guestcopy_" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		var companies = new List<CompanyRecord>(CompanyRegistry.Companies);
		var saved = new List<PlayerBinding>(CompanyRegistry.Bindings);
		string mode = CompanyRegistry.Mode;
		string worldId = MultiplayerState.WorldInstanceId;
		Func<string> previousHook = NetCopyMarker.SavesDirectory;
		string slot = Path.Combine(folder, "world.sav");
		string copy = Path.Combine(folder, "copy.sav");
		try
		{
			string alice = Guid.NewGuid().ToString("N");
			string bob = Guid.NewGuid().ToString("N");
			string company = Guid.NewGuid().ToString("N");
			MultiplayerState.WorldInstanceId = Guid.NewGuid().ToString("N");
			var bindings = new List<PlayerBinding>
			{
				new() { PlayerGuid = alice, CompanyGuid = company, LastDisplayName = "Алиса" },
				new() { PlayerGuid = bob, CompanyGuid = company, LastDisplayName = "Боб" },
			};
			CompanyRegistry.LoadFrom(new List<CompanyRecord> { new() { Guid = company, CompanyId = 1, Name = "Alice Co", IsMain = true } },
				bindings, "separate");
			byte[] ours = ModSection();
			byte[] other = System.Text.Encoding.UTF8.GetBytes("данные другого мода");
			string json = MpJson.Serialize(CompanyRegistry.Bindings);
			string[] identities = { alice, bob };
			byte[] file = SaveWithMods(body, Array.Empty<byte>(), ours, other);
			File.WriteAllBytes(slot, file);

			Check("копия для гостя делается из файла хоста", GuestCopy.TryWrite(slot, copy, json, identities));
			byte[] result = File.ReadAllBytes(copy);
			int tail = file.Length - TailLength(Array.Empty<byte>(), ours, other);
			Check("мир в копии тот же байт в байт", Same(result.AsSpan(0, tail).ToArray(), file.AsSpan(0, tail).ToArray()));
			var sections = Sections(result, tail);
			Check("разделы других модов не тронуты", sections.Count == 3 && sections[0].Length == 0 && Same(sections[2], other));
			string text = System.Text.Encoding.UTF8.GetString(sections[1]);
			Check("личностей игроков в копии нет", !text.Contains(alice) && !text.Contains(bob) && !text.Contains("Алиса"));
			using (var reader = new StateBinaryReader(new MemoryStream(sections[1]), false))
			{
				WorldExtension.Read(reader);
			}
			Check("гость читает из копии мир и компании, привязок нет", WorldExtension.Pending.HasData
				&& WorldExtension.Pending.WorldId == MultiplayerState.WorldInstanceId && WorldExtension.Pending.Companies.Count == 1
				&& WorldExtension.Pending.Bindings.Count == 0 && WorldExtension.Pending.Mode == "separate");
			Check("файл хоста не изменился", Same(File.ReadAllBytes(slot), file));

			NetCopyMarker.SavesDirectory = () => folder;
			string made = TransferCopies.Create(new ExtendedSaveMetadata { Filename = "world.sav", Name = "world" });
			Check("вход гостя обходится без второго сохранения мира",
				made != null && Same(File.ReadAllBytes(Path.Combine(folder, made)), result));
			TransferCopies.Release(Path.Combine(folder, made ?? ""));

			// всё непонятное — прежний путь, а не копия с личностями
			Check("привязки не нашлись — отказ", !GuestCopy.TryWrite(slot, copy, "[{\"x\":1}]", identities));
			File.WriteAllBytes(slot, SaveWithMods(body, ours, System.Text.Encoding.UTF8.GetBytes("чужое " + bob)));
			Check("личность осталась в другом разделе — отказ", !GuestCopy.TryWrite(slot, copy, json, identities));
			File.WriteAllBytes(slot, file.AsSpan(0, file.Length - 5).ToArray());
			Check("оборванный файл — отказ", !GuestCopy.TryWrite(slot, copy, json, identities));
			File.WriteAllBytes(slot, body);
			Check("файл другого вида — отказ", !GuestCopy.TryWrite(slot, copy, json, identities));
		}
		finally
		{
			NetCopyMarker.SavesDirectory = previousHook;
			WorldExtension.ResetPending();
			CompanyRegistry.LoadFrom(companies, saved, mode);
			MultiplayerState.WorldInstanceId = worldId;
			Directory.Delete(folder, true);
		}
	}

	private static byte[] ModSection()
	{
		var output = new MemoryStream();
		using (var writer = new StateBinaryWriter(output, true))
		{
			WorldExtension.Write(writer);
		}
		return output.ToArray();
	}

	private static byte[] Lz4(byte[] content)
	{
		var output = new MemoryStream();
		if (content.Length > 0)
		{
			using var lz4 = LZ4Stream.Encode(output, null, leaveOpen: true);
			lz4.Write(content, 0, content.Length);
		}
		return output.ToArray();
	}

	private static int TailLength(params byte[][] mods) => mods.Sum(mod => 8 + Lz4(mod).Length);

	// Хвост как у игры: на каждый мод длина и сжатый раздел; у мода без данных длина 0
	private static byte[] SaveWithMods(byte[] body, params byte[][] mods)
	{
		var output = new MemoryStream();
		output.WriteByte(4);
		output.Write(BitConverter.GetBytes(3L), 0, 8);
		output.Write(new byte[] { 1, 2, 3 }, 0, 3);
		output.Write(Lz4(body));
		foreach (byte[] mod in mods)
		{
			byte[] packed = Lz4(mod);
			output.Write(BitConverter.GetBytes((long)packed.Length), 0, 8);
			output.Write(packed);
		}
		return output.ToArray();
	}

	private static List<byte[]> Sections(byte[] file, int position)
	{
		var sections = new List<byte[]>();
		while (position < file.Length)
		{
			int length = (int)BitConverter.ToInt64(file, position);
			var content = new MemoryStream();
			if (length > 0)
			{
				using var lz4 = LZ4Stream.Decode(new MemoryStream(file, position + 8, length), null, leaveOpen: false);
				lz4.CopyTo(content);
			}
			sections.Add(content.ToArray());
			position += 8 + length;
		}
		return sections;
	}

	private static object Call(object target, string method, params object[] args)
	{
		return target.GetType().GetMethod(method, Any).Invoke(target, args);
	}

	private static void Set(object target, string field, object value)
	{
		target.GetType().GetField(field, Any).SetValue(target, value);
	}

	// Сейв того же устройства, что у игры: версия, длина метаданных, метаданные, тело в LZ4, хвост модов
	private static byte[] SaveFile(byte[] body, string metadata)
	{
		var output = new MemoryStream();
		output.WriteByte(4);
		byte[] meta = System.Text.Encoding.UTF8.GetBytes(metadata);
		output.Write(BitConverter.GetBytes((long)meta.Length), 0, 8);
		output.Write(meta, 0, meta.Length);
		using (var lz4 = LZ4Stream.Encode(output, null, leaveOpen: true))
		{
			lz4.Write(body, 0, body.Length);
		}
		output.Write(meta, 0, meta.Length);
		return output.ToArray();
	}

	// Содержимое, которое сжимается примерно как мир: короткие повторы и случайные места
	private static byte[] Body(int length, int seed)
	{
		var random = new Random(seed);
		byte[] bytes = new byte[length];
		int position = 0;
		while (position < length)
		{
			int run = Math.Min(length - position, random.Next(4, 24));
			if (random.Next(2) == 0)
			{
				byte value = (byte)random.Next(256);
				for (int i = 0; i < run; i++)
				{
					bytes[position + i] = value;
				}
			}
			else
			{
				random.NextBytes(bytes.AsSpan(position, run));
			}
			position += run;
		}
		return bytes;
	}

	private static byte[] Gzip(byte[] bytes)
	{
		var output = new MemoryStream();
		using (var gzip = new GZipStream(output, CompressionLevel.Fastest, true))
		{
			gzip.Write(bytes, 0, bytes.Length);
		}
		return output.ToArray();
	}

	private static byte[] Gunzip(byte[] bytes)
	{
		var output = new MemoryStream();
		using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
		gzip.CopyTo(output);
		return output.ToArray();
	}

	private static string Hash(byte[] bytes) => Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();

	private static bool Same(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);
}
