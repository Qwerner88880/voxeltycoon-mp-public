using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Buildings;
using VoxelTycoon.Game.UI;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

/// <summary>Значок контракта над складом Заказчика в мире: «Контракт: Поставщик · 73% · 41 дн.».
/// Показывается над складами компании-Заказчика, в которых лежит именно контрактный ресурс —
/// без значков на каждое здание компании.</summary>
public sealed class ContractIndicator : LabelIndicator
{
	private Building _building;

	// Запись контракта с последнего Tick: реестр не удаляет записи (закрытые помечаются
	// Active=false), поэтому ссылка жива до перепривязки — InvalidateContent перерисовывает
	// проценты/дни без поиска по копии реестра (Snapshot) на каждый dirty-флаг.
	private ContractRecord _contract;

	private Text _text;

	private Text _icon;

	private Vector3 _lastWorldPosition;

	public override bool IsVisible => _building != null && _building.IsBuilt && ContractRegistry.Active;

	internal static ContractIndicator For(Building building, ContractRecord contract)
	{
		var indicator = LabelIndicator.Create<ContractIndicator>();
		indicator.Initialize(building, contract);
		return indicator;
	}

	internal void Rebind(ContractRecord contract)
	{
		_contract = contract;
		MarkContentDirty();
	}

	private void Initialize(Building building, ContractRecord contract)
	{
		_building = building;
		_contract = contract;
		var elements = BadgeLabelComponent.AddBadge(I.Cargo, "");
		_icon = elements.Icon;
		_text = elements.Text;
		// своих rich-text-тегов значок не строит (шаблон mp_ct_world — плоский текст), а в текст
		// попадает имя поставщика из сети (строится из ника игрока) — богатый текст выключаем,
		// чтобы <color>/<size> в чужом нике не перекрашивал/не раздувал мировой значок
		_text.supportRichText = false;
		BadgeLabelComponent.BackgroundColor = new Color(0.16f, 0.36f, 0.62f, 1f);
	}

	protected override Vector3 GetWorldPosition()
	{
		// Снесённое здание (Unity fake-null) не разыменовываем: WorldIndicator.OnLateUpdate зовёт
		// GetWorldPosition и при живом _isActive (анимация скрытия), пока ближайший 2-секундный Tick
		// не снимет значок. Возвращаем последнюю известную точку — значок гаснет на месте,
		// а не телепортируется к началу координат на время fade-out.
		if (_building != null)
		{
			_lastWorldPosition = _building.HintPosition + new Vector3(0f, 3f, 0f);
		}

		return _lastWorldPosition;
	}

	protected override void InvalidateContent()
	{
		try
		{
			ContractRecord contract = _contract;
			if (contract == null || !contract.Active)
			{
				_text.text = "";
				return;
			}
			double daysLeft = Math.Max(0.0, contract.ExpiresAt - ContractRegistry.NowDays());
			// автопрефикс «Company {ник}» у безымянных компаний режем — как в OwnerBadge;
			// ник — сетевой ввод неограниченной длины (SetPlayerName только тримит),
			// режем многоточием, как все прочие показы сетевых ников (rich text выключен в Initialize)
			string supplier = MpUi.Ellipsis(BadgeCommon.TrimAutoPrefix(CompanyRegistry.ByGuid(contract.SupplierGuid)?.Name ?? "?"), 24);
			_text.text = MpStrings.Get("mp_ct_world", supplier, ((int)contract.Satisfaction).ToString(),
				((int)Math.Ceiling(daysLeft)).ToString());
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ContractIndicator.InvalidateContent", swallowed);
		}
	}
}

/// <summary>Ведёт набор значков контрактов: раз в 2 секунды сверяет «склады Заказчика с
/// контрактным ресурсом» с уже существующими значками (создаёт недостающие, снимает лишние).</summary>
public static class ContractBadges
{
	private static readonly Dictionary<int, ContractIndicator> _byBuilding = new();

	// Буферы тика используются повторно: Clear() сохраняет ёмкость, поэтому в установившемся
	// режиме сверка раз в 2 секунды не аллоцирует (прежняя версия на каждый тик собирала
	// словарь, список устаревших и копию реестра контрактов). Заполняются только в Tick
	// на главном потоке; исключение в середине тика самоисцеляется Clear() на следующем.
	private static readonly Dictionary<int, (Building Building, ContractRecord Contract)> _wanted = new();

	private static readonly List<int> _stale = new();

	private static float _nextTickAt;

	public static void Tick()
	{
		if (Time.unscaledTime < _nextTickAt)
		{
			return;
		}
		_nextTickAt = Time.unscaledTime + 2f;
		try
		{
			_wanted.Clear();
			if (ContractRegistry.Active)
			{
				var buildings = LazyManager<BuildingManager>.Current.GetAll();
				for (int i = 0; i < buildings.Count; i++)
				{
					var warehouse = buildings[i] as Warehouse;
					if (warehouse == null || !warehouse.IsBuilt || warehouse.Company == null || warehouse.Storage?.Item == null)
					{
						continue;
					}
					string guid = DepositRules.GuidOf(warehouse.Company);
					// ActiveFor — тот же «первый активный контракт Заказчика на этот ресурс», что и
					// прежний обход снапшота с FindAll, но без копии реестра на каждый тик
					var contract = ContractRegistry.ActiveFor(guid, warehouse.Storage.Item.AssetId);
					if (contract != null)
					{
						_wanted[warehouse.Id] = (warehouse, contract);
					}
				}
			}
			_stale.Clear();
			foreach (var pair in _byBuilding)
			{
				if (!_wanted.ContainsKey(pair.Key) || pair.Value == null)
				{
					_stale.Add(pair.Key);
				}
			}
			foreach (int key in _stale)
			{
				try
				{
					_byBuilding[key]?.Remove();
				}
				catch (Exception swallowed)
				{
					MpLog.Swallowed("ContractBadges.Remove", swallowed);
				}
				_byBuilding.Remove(key);
			}
			foreach (var pair in _wanted)
			{
				if (_byBuilding.TryGetValue(pair.Key, out var existing))
				{
					existing.Rebind(pair.Value.Contract);
				}
				else
				{
					_byBuilding[pair.Key] = ContractIndicator.For(pair.Value.Building, pair.Value.Contract);
				}
			}
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("ContractBadges.Tick", swallowed);
		}
	}

	public static void Clear()
	{
		foreach (var indicator in _byBuilding.Values)
		{
			try
			{
				indicator?.Remove();
			}
			catch (Exception swallowed)
			{
				MpLog.Swallowed("ContractBadges.Clear", swallowed);
			}
		}
		_byBuilding.Clear();
		// чтобы между сессиями не держать ссылки на здания и записи контрактов прошлого мира
		_wanted.Clear();
		_stale.Clear();
	}
}
