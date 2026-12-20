using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using VoxelTycoon;
using VoxelTycoon.Cities;
using VoxelTycoon.Game.UI;
using VoxelTycoon.UI;
using VoxelTycoon.UI.Windows;
using VoxelTycoonMP.Ui.ContractsView;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP.Ui;

public partial class PlayersWindow
{
	private ContractsWindow _contractsView;

	private GameObject _contractsViewCanvas;

	private ContractsModel _contractsViewModel;

	private string _contractsViewSignature;

	private readonly List<GameObject> _contractsHiddenDim = new();

	private void ShowContractsView()
	{
		if (_contractsView != null || !CompanyRegistry.IsSeparate || SelectedTab != 4)
		{
			return;
		}
		var model = BuildContractsViewModel(null);
		var canvasGo = new GameObject("VTMPContractsViewCanvas");
		var canvas = canvasGo.AddComponent<Canvas>();
		canvas.renderMode = RenderMode.ScreenSpaceOverlay;
		canvas.sortingOrder = 32767;
		var scaler = canvasGo.AddComponent<CanvasScaler>();
		scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
		scaler.scaleFactor = 1f;
		scaler.referencePixelsPerUnit = 100f;
		canvasGo.AddComponent<GraphicRaycaster>();
		_contractsViewCanvas = canvasGo;
		ContractsWindow view;
		try
		{
			view = ContractsWindow.Create(canvasGo.transform, model);
		}
		catch (Exception ex)
		{
			MpLog.Error($"ContractsView create failed: {ex}");
			Destroy(canvasGo);
			_contractsViewCanvas = null;
			return;
		}
		_contractsView = view;
		_contractsViewModel = model;
		_contractsViewSignature = ContractsViewSignature(model);
		WireContractsView(view, model);
		HideContractsViewDim();
		gameObject.SetActive(false);
	}

	private void WireContractsView(ContractsWindow view, ContractsModel model)
	{
		view.GoToCity += city =>
		{
			var gameCity = FindContractsViewCity(city.Id);
			if (gameCity != null)
			{
				MoveContractsViewCamera(gameCity);
			}
		};
		view.OpenCity += city =>
		{
			var gameCity = FindContractsViewCity(city.Id);
			if (gameCity != null)
			{
				CityWindow.ShowUnique(gameCity);
			}
		};
		view.Renew += contract =>
		{
			if (contract.CanRenew)
			{
				ContractSync.Request(ContractSync.ActionRenew, contract.ContractId, 0, null);
			}
		};
		view.TabSelected += index =>
		{
			if (index == 4)
			{
				return;
			}
			CloseContractsView();
			gameObject.SetActive(true);
			SelectedTab = index;
		};
		view.Closed += () =>
		{
			CloseContractsView();
			gameObject.SetActive(true);
			Close();
		};
		var host = view.gameObject.AddComponent<ContractsViewHost>();
		host.Owner = this;
		host.Window = view;
		host.Model = model;
		host.Signature = _contractsViewSignature;
		host.HiddenDim = _contractsHiddenDim;
	}

	// Called from OnUpdate before the native Contracts content is rebuilt.
	// Returns true while the standalone UGUI window is covering the native tab.
	private bool UpdateContractsView()
	{
		bool canShow = CompanyRegistry.IsSeparate && SelectedTab == 4 && CompanyRegistry.IsSeparate == _tabsForSeparate;
		if (_contractsView != null)
		{
			if (!canShow)
			{
				CloseContractsView();
			}
			return canShow;
		}
		if (!canShow)
		{
			return false;
		}
		ShowContractsView();
		return _contractsView != null;
	}

	private void CloseContractsView()
	{
		RestoreContractsViewDim();
		if (_contractsViewCanvas != null)
		{
			Destroy(_contractsViewCanvas);
		}
		_contractsViewCanvas = null;
		_contractsView = null;
		_contractsViewModel = null;
		_contractsViewSignature = null;
	}

	private void HideContractsViewDim()
	{
		_contractsHiddenDim.Clear();
		if (UIManager.Current == null)
		{
			return;
		}
		var overlays = UIManager.Current.Root.GetComponentsInChildren<Overlay>(true);
		for (int i = 0; i < overlays.Length; i++)
		{
			if (overlays[i].gameObject.activeInHierarchy)
			{
				_contractsHiddenDim.Add(overlays[i].gameObject);
				overlays[i].gameObject.SetActive(false);
			}
		}
		var indicators = UIManager.Current.Root.Find("Indicators");
		if (indicators != null && indicators.gameObject.activeSelf)
		{
			_contractsHiddenDim.Add(indicators.gameObject);
			indicators.gameObject.SetActive(false);
		}
	}

	private void RestoreContractsViewDim()
	{
		for (int i = 0; i < _contractsHiddenDim.Count; i++)
		{
			if (_contractsHiddenDim[i] != null)
			{
				_contractsHiddenDim[i].SetActive(true);
			}
		}
		_contractsHiddenDim.Clear();
	}

	private VoxelTycoon.Cities.City FindContractsViewCity(string id)
	{
		var manager = Manager<CityManager>.Current;
		if (manager == null)
		{
			return null;
		}
		var cities = manager.Cities;
		for (int i = 0; i < cities.Count; i++)
		{
			var city = cities[i];
			if (city != null && city.Id.ToString() == id)
			{
				return city;
			}
		}
		return null;
	}

	private void MoveContractsViewCamera(VoxelTycoon.Cities.City city)
	{
		try
		{
			if (city.CityHall != null)
			{
				GameCameraViewHelper.TryGoTo(city.CityHall);
			}
			else
			{
				GameCameraViewHelper.TryGoTo(city.GetSurfacePosition());
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"PlayersWindow.MoveContractsViewCamera failed: {ex.Message}");
		}
	}

	internal ContractsModel BuildContractsViewModel(ContractsModel previous)
	{
		var model = new ContractsModel();
		string myGuid = CurrentCompanyGuid();
		var myCompany = CompanyRegistry.ByGuid(myGuid);
		model.Me = myCompany == null ? "" : myCompany.Name;
		var companies = CompanyRegistry.Companies;
		for (int i = 0; i < companies.Count; i++)
		{
			var company = companies[i];
			if (company == null)
			{
				continue;
			}
			model.PlayerColors[company.Name] = MpUi.ColorOf(company.ColorHex, company.Name);
		}

		CountContractCityTotals(out _, out int worldCities, out _);
		model.TotalCities = worldCities;
		var previousCities = new Dictionary<string, bool>();
		if (previous != null)
		{
			for (int i = 0; i < previous.Cities.Count; i++)
			{
				previousCities[previous.Cities[i].Id] = previous.Cities[i].Expanded;
			}
		}
		var groups = BuildContractsCityGroups("");
		for (int c = 0; c < groups.Count; c++)
		{
			var group = groups[c];
			string id = group.City.Id.ToString();
			bool expanded = previousCities.TryGetValue(id, out bool wasExpanded)
				? wasExpanded
				: c == 0;
			var city = new VoxelTycoonMP.Ui.ContractsView.City
			{
				Id = id,
				Name = group.City.Name ?? "?",
				Expanded = expanded
			};
			for (int d = 0; d < group.Demands.Count; d++)
			{
				var demand = group.Demands[d];
				if (demand == null || demand.Store == null || demand.Item == null)
				{
					continue;
				}
				string claim = ClaimFor(demand);
				string owner = null;
				if (!string.IsNullOrEmpty(claim))
				{
					owner = CompanyRegistry.ByGuid(claim)?.Name ?? "?";
				}
				else if (IsTaken(demand))
				{
					owner = "?";
				}
				city.Enterprises.Add(new Enterprise
				{
					Name = demand.Store.DisplayName.ToString(),
					Resource = demand.Item.DisplayName.ToString(),
					Demand = demand.Demand,
					Price = Mathf.RoundToInt((float)demand.Price),
					Satisfaction = Mathf.RoundToInt(Mathf.Clamp01(demand.Satisfaction) * 100f),
					Owner = owner
				});
			}
			model.Cities.Add(city);
		}

		AddPlayerContractsToViewModel(model, myGuid);
		return model;
	}

	private void AddPlayerContractsToViewModel(ContractsModel model, string myGuid)
	{
		var contracts = ContractRegistry.Snapshot();
		double now = ContractRegistry.NowDays();
		for (int i = 0; i < contracts.Count; i++)
		{
			var contract = contracts[i];
			if (!contract.Active || (contract.SupplierGuid != myGuid && contract.CustomerGuid != myGuid))
			{
				continue;
			}
			model.PlayerContracts.Add(new PlayerContract
			{
				ContractId = contract.Id,
				From = CompanyNameOf(contract.SupplierGuid),
				To = CompanyNameOf(contract.CustomerGuid),
				Resource = ItemNameOf(contract.ItemId),
				DaysLeft = (int)Math.Ceiling(Math.Max(0.0, contract.ExpiresAt - now)),
				Satisfaction = Mathf.RoundToInt(Mathf.Clamp(contract.Satisfaction, 0f, 100f)),
				CanRenew = contract.SupplierGuid == myGuid
			});
		}
	}

	internal string ContractsViewSignature(ContractsModel model)
	{
		var text = new StringBuilder();
		text.Append(model.Me).Append('|').Append(model.TotalCities).Append('|');
		foreach (var pair in model.PlayerColors)
		{
			text.Append(pair.Key).Append(':').Append(ColorUtility.ToHtmlStringRGBA(pair.Value)).Append('|');
		}
		for (int c = 0; c < model.Cities.Count; c++)
		{
			var city = model.Cities[c];
			text.Append(city.Id).Append(':').Append(city.Name).Append(':').Append(city.Expanded ? 1 : 0).Append('|');
			for (int e = 0; e < city.Enterprises.Count; e++)
			{
				var enterprise = city.Enterprises[e];
				text.Append(enterprise.Name).Append(':').Append(enterprise.Resource).Append(':')
					.Append(enterprise.Demand).Append(':').Append(enterprise.Price).Append(':')
					.Append(enterprise.Satisfaction).Append(':').Append(enterprise.Owner ?? "").Append('|');
			}
		}
		for (int i = 0; i < model.PlayerContracts.Count; i++)
		{
			var contract = model.PlayerContracts[i];
			text.Append(contract.ContractId).Append(':').Append(contract.From).Append(':')
				.Append(contract.To).Append(':').Append(contract.Resource).Append(':')
				.Append(contract.DaysLeft).Append(':').Append(contract.Satisfaction).Append(':')
				.Append(contract.CanRenew ? 1 : 0).Append('|');
		}
		return text.ToString();
	}
}

internal sealed class ContractsViewHost : MonoBehaviour
{
	internal PlayersWindow Owner;
	internal ContractsWindow Window;
	internal ContractsModel Model;
	internal string Signature;
	internal List<GameObject> HiddenDim;

	private float _nextRefresh;

	private void Update()
	{
		if (Owner == null || Window == null)
		{
			Destroy(gameObject);
			return;
		}
		if (Time.unscaledTime < _nextRefresh)
		{
			return;
		}
		_nextRefresh = Time.unscaledTime + 0.75f;
		var next = Owner.BuildContractsViewModel(Model);
		string signature = Owner.ContractsViewSignature(next);
		if (signature == Signature)
		{
			return;
		}
		Model = next;
		Signature = signature;
		Window.SetModel(next);
	}

	private void OnDestroy()
	{
		if (HiddenDim == null)
		{
			return;
		}
		for (int i = 0; i < HiddenDim.Count; i++)
		{
			if (HiddenDim[i] != null)
			{
				HiddenDim[i].SetActive(true);
			}
		}
		HiddenDim.Clear();
	}
}
