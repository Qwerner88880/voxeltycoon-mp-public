using System;
using VoxelTycoon.UI;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Права гостей в текущей сессии (стройка, пути, снос, транспорт…): значение, рассылка, проверка.
public static class Permissions
{
	public static bool Buildings = true;

	public static bool Tracks = true;

	public static bool Demolish = true;

	public static bool Vehicles = true;

	// раньше терраформинг и провода/электрификация проверялись через Buildings/Tracks —
	// теперь отдельные переключатели (миграция старых сейвов — MpMeta.LoadOrCreate, Schema<2)
	public static bool Terrain = true;

	public static bool Electrification = true;

	// наука и лицензии регионов — отдельные права (были пристёгнуты к
	// Vehicles/Buildings: отзыв машин запрещал исследования)
	public static bool Research = true;

	public static bool RegionLicense = true;

	// займы, финансирование городов, апгрейд штаба — раньше без прав вообще: гость
	// со всеми выключенными правами тратил общие деньги кооп-компании
	public static bool Finance = true;

	// эпоха набора прав: инкремент на каждое изменение прав хостом, рассылка в PermissionSync.
	// Ревалидация отложенных команд сделана отдельно и без счётчика:
	// ModEntry.RevalidateDeferredAgainstPermissions зовётся из обеих точек изменения прав
	// сразу после broadcast и отвергает pending по ТЕКУЩИМ флагам (fail-closed: отзыв
	// права бьёт и по ожидающим), а не по правилам на момент подачи. Значение Revision
	// никто не читает — проволочный маркер эпохи правил (PROTOCOL.md, msg 29);
	// удаление поля = смена протокола, не локальная правка
	public static int Revision;

	// «только своя компания» — CanModify в coop тоже сверяет владельца;
	// «лично мои постройки» — реестр авторства (off по умолчанию)
	public static bool OwnCompanyOnly;

	public static bool PersonalAuthorshipOnly;

	private static bool _denialNotified;

	public static void Apply(NetMessage msg)
	{
		Buildings = msg.PermBuildings;
		Tracks = msg.PermTracks;
		Demolish = msg.PermDemolish;
		Vehicles = msg.PermVehicles;
		Terrain = msg.PermTerrain;
		Electrification = msg.PermElectrification;
		Research = msg.PermResearch;
		RegionLicense = msg.PermRegionLicense;
		Finance = msg.PermFinance;
		Revision = msg.RulesRevision;
		OwnCompanyOnly = msg.PermOwnCompanyOnly;
		PersonalAuthorshipOnly = msg.PermPersonalAuthorship;
		ResetDenialNotice();
		if (Buildings && Tracks && Demolish && Terrain && Electrification)
		{
			return;
		}
		try
		{
			var uiManager = UIManager.Current;
			var tool = uiManager?.Tool;
			if (tool != null)
			{
				string name = tool.GetType().Name;
				// трек-инструменты подчиняются праву Tracks, а не Buildings: их имена
				// тоже содержат «BuilderTool», и отзыв только Buildings сбрасывал их (L-156)
				bool trackTool = name.Contains("RoadBuilderTool")
					|| name.Contains("RailBuilderTool")
					|| name.Contains("ConveyorBuilderTool")
					|| name.Contains("PipeBuilderTool");
				if (!Buildings && name.Contains("BuilderTool") && !trackTool
					|| !Electrification && (name.Contains("WiringTool") || name.Contains("RailElectrificationTool"))
					|| !Terrain && name.Contains("FlattenTool")
					|| !Tracks && trackTool
					|| !Demolish && (name.Contains("TNTTool") || name.Contains("ObjectRemoverTool")))
				{
					UIManager.Current.SetTool(null, false);
					MpLog.Info($"PERM: active tool '{name}' dropped — permission revoked");
				}
			}
		}
		catch (Exception ex)
		{
			// сброс активного инструмента игрока после отзыва права: сами права уже применены
			MpLog.Swallowed("Permissions.Apply: drop revoked tool", ex);
		}
	}

	public static NetMessage ToMessage()
	{
		return new NetMessage
		{
			Type = MsgType.PermissionSync,
			PermBuildings = Buildings,
			PermTracks = Tracks,
			PermDemolish = Demolish,
			PermVehicles = Vehicles,
			PermTerrain = Terrain,
			PermElectrification = Electrification,
			PermResearch = Research,
			PermRegionLicense = RegionLicense,
			PermFinance = Finance,
			PermOwnCompanyOnly = OwnCompanyOnly,
			PermPersonalAuthorship = PersonalAuthorshipOnly,
			RulesRevision = Revision
		};
	}

	public static bool Check(bool allowed, string what)
	{
		var net = ModEntry.Net;
		if (net != null && net.IsActive && !net.IsHost && !allowed)
		{
			MpLog.Info($"PERM-DENIED: {what}");
			if (!_denialNotified)
			{
				_denialNotified = true;
				ModEntry.ShowNotification(MpStrings.Get("mp_perm_denied", MpStrings.Get(what)));
			}
			return false;
		}
		return true;
	}

	public static void ResetDenialNotice()
	{
		_denialNotified = false;
	}

	/// <summary>Сброс к дефолтам нового мира — те же значения, что у инициализаторов
	/// выше и у свежих Rules в MpMeta (все права открыты, ограничения сняты). Зовётся
	/// из ModEntry.OnGameStarted рядом с OwnershipPolicy.ResetAll/ReplacementPolicy.Reset:
	/// раньше статику прав не сбрасывал никто, и права прошлой сессии переживали выход
	/// в меню — Apply гостя оставлял флаги чужого хоста, а LoadPartyRulesOnWorldStart
	/// при пустом каскаде имён (новый мир до первого сейва) их не перезаписывал, и
	/// первый PersistToMeta записывал чужие правила в мету нового мира.</summary>
	public static void Reset()
	{
		Buildings = true;
		Tracks = true;
		Demolish = true;
		Vehicles = true;
		Terrain = true;
		Electrification = true;
		Research = true;
		RegionLicense = true;
		Finance = true;
		Revision = 0;
		OwnCompanyOnly = false;
		PersonalAuthorshipOnly = false;
		ResetDenialNotice();
	}

	/// <summary>Сбросить текущие права в MpMeta и записать в сейв. Единственная точка
	/// персистентности: права меняются из двух мест (окно игроков и диалог прав), и обе
	/// должны писать ВЕСЬ набор. Раньше окно игроков писало 8 полей из 11 — Research,
	/// RegionLicense и Finance терялись, и после рестарта хоста отозванное право
	/// возвращалось; диалог прав не писал в MpMeta ничего вовсе, то есть любой отзыв
	/// через него терялся целиком. Пустое имя сейва (новый мир до первого сейва) —
	/// файла меты ещё нет: правки остаются в живом MpMeta.Current и уходят на диск
	/// первым же сейвом мира.</summary>
	public static void PersistToMeta(string saveFilename)
	{
		if (string.IsNullOrEmpty(saveFilename))
		{
			// новый мир до первого сейва: файла меты нет, писать некуда — кладём правки
			// в живой MpMeta.Current, и первый сейв/автосейв мира унесёт их в мету
			// (MarkSaved захватывает Current ДО LoadOrCreate и кладёт в meta.Rules),
			// ровно как тумблеры MpSettingsWindow, мутирующие Current напрямую. Раньше
			// здесь был молчаливый return: отзыв жил только в статике прав, первый
			// автосейв создавал мету с ДЕФОЛТНЫМИ правилами, и после рестарта хоста
			// отозванные до сейва права воскресали
			CopyToCurrentRules();
			return;
		}
		// сначала привязываем кэш MpMeta к целевому файлу: автосейв уводит его в свой слот
		// (MarkSaved), а MetaSaveFilename по-прежнему называет слот мира — тогда лежащий
		// ниже SaveCurrentRules сделал бы LoadOrCreate и ЗАМЕНИЛ Current правилами из
		// файла, и только что записанные поля молча терялись («права потерялись после
		// рестарта»). Плата за выравнивание: Current перечитывается с диска, и НЕСОХРАНЁННЫЕ
		// in-memory мутации Rules отбрасываются (в т.ч. при уже выровненном кэше — это не
		// no-op). Висячих писателей Current.Mode нет: MpSettingsTab.TogglePartyMode персистит
		// сразу (как MpSettingsWindow.SwitchPartyMode → PersistRules и ModeMigration),
		// WorldExtension.Mode затирается LoadOrCreate при старте мира
		MpMeta.LoadOrCreate(saveFilename);
		CopyToCurrentRules();
		if (!MpMeta.SaveCurrentRules(saveFilename))
		{
			// false = мета-файл не записан (контракт SaveCurrentRules): без уведомления
			// отозванное право вернулось бы после перезапуска хоста — UI обязан показать ошибку
			ModEntry.ShowNotification(MpStrings.Get("mp_rules_save_failed"));
		}
	}

	// все 11 полей прав → живой Rules меты: один список полей на оба пути PersistToMeta
	// (файл есть — Current + файл; файла нет — Current до первого сейва мира), чтобы
	// «обе точки пишут ВЕСЬ набор» держался одним местом
	private static void CopyToCurrentRules()
	{
		MpMeta.Current.DefaultBuildings = Buildings;
		MpMeta.Current.DefaultTracks = Tracks;
		MpMeta.Current.DefaultDemolish = Demolish;
		MpMeta.Current.DefaultVehicles = Vehicles;
		MpMeta.Current.DefaultTerrain = Terrain;
		MpMeta.Current.DefaultElectrification = Electrification;
		MpMeta.Current.DefaultResearch = Research;
		MpMeta.Current.DefaultRegionLicense = RegionLicense;
		MpMeta.Current.DefaultFinance = Finance;
		MpMeta.Current.OwnCompanyOnly = OwnCompanyOnly;
		MpMeta.Current.PersonalAuthorshipOnly = PersonalAuthorshipOnly;
	}

	/// <summary>Файл сейва, к которому привязаны правила партии (host).</summary>
	public static string MetaSaveFilename =>
		MpWorldSave.CurrentSlotFilename
			?? MultiplayerState.LastVerifiedSave ?? MultiplayerState.SelectedSaveFilename;
}
