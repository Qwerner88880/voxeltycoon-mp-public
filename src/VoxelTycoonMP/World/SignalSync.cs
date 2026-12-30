using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using VoxelTycoon;
using VoxelTycoon.Tracks;
using VoxelTycoon.Tracks.Rails;
using VoxelTycoonMP.Net;
using VoxelTycoonMP.Patches;
using VoxelTycoonMP.Ui;

namespace VoxelTycoonMP;

// Железнодорожные сигналы: постройка и снос через хост, рассылка состояний светофоров.
public static class SignalSync
{
	// забывается вместе с сетевой игрой: поле в State отдельно сбрасывать не нужно
	private sealed class State
	{
		// diff-кэш последнего отправленного состояния по сигналу — рассылаем только
		// изменения, полный снимок раз в 30с (раньше ВСЕ состояния сериализовались каждую секунду)
		internal readonly Dictionary<string, byte> LastSentState = new();

		// порядок вставки для точечной эвикции старейших состояний (зеркало
		// _signalKeyCacheOrder ниже): без эвикции ключи снесённых сигналов жили бы
		// до конца сессии — очистка была только в Reset, и при активном
		// строить/сносить diff-кэш рос без предела
		internal readonly Queue<string> LastSentStateOrder = new();

		// instanceID сигнала -> его строковый ключ (координаты сигнала неизменны; ключ
		// строится один раз вместо конкатенации на каждый сигнал каждый тик)
		internal readonly Dictionary<int, string> SignalKeyCache = new();

		// порядок вставки для точечной эвикции старейших ключей
		internal readonly Queue<int> SignalKeyCacheOrder = new();

		internal float LastFullSend;

		// Клиент: SignalSyncMsg, чей путь ещё не приехал в мир получателя (deferred
		// TrackBuildConfirmed, resync). Существование сигналов не входит ни в одну сверку —
		// без повтора нерезолв терял сигнал у клиента до реконнекта. TTL — общий с
		// deferred-очередью подтверждений (ждём ровно столько же, сколько сама стройка),
		// cap — как DeferredCap у неё же
		internal readonly List<(NetMessage Msg, float EnqueuedAt)> PendingClientSignals = new();
	}

	private static readonly SessionData<State> Session = new();

	// как MaxTrackedTrackOps в TrackSync: ограниченная память кэша ключей
	private const int MaxCachedSignalKeys = 16384;

	// как MaxCachedSignalKeys выше: ограниченная память diff-кэша состояний
	private const int MaxTrackedSignalStates = 16384;

	private const int PendingClientSignalsCap = 64;

	/// <summary>Новый пир ещё не видел НИ одного diff'а — форсируем полный снимок
	/// на следующем тике (иначе новичок ждал бы до 30с устаревшие визуалы сигналов).</summary>
	public static void NotePeerJoined()
	{
		// -inf, а не 0: при аптайме сессии < 30с «Time.unscaledTime - 0 < 30» не
		// считалась просрочкой — новичок до t≥30с получал только диффы
		Session.Current.LastFullSend = float.NegativeInfinity;
	}
	private static bool Applying;

	private static FieldInfo _signalStateField;

	private static FieldInfo _signalMeshFilterField;

	private static FieldInfo _signalMeshColliderField;

	private static FieldInfo _signalDirectionRendererField;

	// открытые instance-делегаты вместо MethodInfo.Invoke: типизированный вызов без
	// аллокации object[]{ state } на каждое применение состояния
	private static Func<RailSignal, RailSignalState, Mesh> _signalGetMesh;

	private static Func<RailSignal, RailSignalState, Material> _signalGetDirectionMaterial;

	/// <summary>Рассылка состояний сигналов: дифф между 30-секундными полными снимками.
	/// Каденс задаёт вызывающий — хостовое сердцебиение раз в 3с (TickHostHeartbeat);
	/// внутреннего троттла нет: секундный при внешнем каденсе 3с никогда не срабатывал.</summary>
	public static void TickStateSync(NetSession net)
	{
		try
		{
			if (net == null || !net.IsActive || !net.IsHost || !net.HasAudience())
			{
				return;
			}
			bool fullSnapshot = Time.unscaledTime - Session.Current.LastFullSend >= 30f || Session.Current.LastSentState.Count == 0;
			List<TrackRefDto> signalRefs = null;
			List<byte> stateValues = null;
			var rails = BuildingRegistry.Rails;
			for (int i = 0; i < rails.Count; i++)
			{
				var rail = rails[i];
				if (rail == null || !rail.IsBuilt)
				{
					continue;
				}
				for (int j = 0; j < rail.ConnectionCount; j++)
				{
					var connection = rail.GetConnection(j);
					var signal = connection?.Signal;
					if (signal != null && signal.IsBuilt)
					{
						byte signalState = (byte)signal.GetState();
						// ключ кешируется по instanceID (координаты сигнала неизменны):
						// конкатенация строки на каждый сигнал каждую секунду была
						// основным аллокатором тика. RefOf (два DTO на вызов) — та же
						// серия: зовём лениво, только при промахе кэша ключа и при
						// реальной отправке — тик без изменений не аллоцирует ничего
						int instanceId = signal.GetInstanceID();
						TrackRefDto signalRef = null;
						if (!Session.Current.SignalKeyCache.TryGetValue(instanceId, out var stateKey))
						{
							signalRef = RefOf(signal);
							if (signalRef == null)
							{
								continue;
							}
							stateKey =
								$"{signalRef.AssetId}:{signalRef.X},{signalRef.Y},{signalRef.Z},{signalRef.Rotation},"
									+ $"{signalRef.ConnectionIndex}";
							Session.Current.SignalKeyCache[instanceId] = stateKey;
							Session.Current.SignalKeyCacheOrder.Enqueue(instanceId);
							// ТОЧНАЯ ЭВИКЦИЯ вместо Clear() (эталон — RegisterTrackOp
							// в TrackSync): полный сброс на 16385-й записи заставлял следующий
							// тик заново строить ВСЕ ключи разом, а записи снесённых сигналов
							// копились в кэше до этого сброса
							while (Session.Current.SignalKeyCache.Count > MaxCachedSignalKeys && Session.Current.SignalKeyCacheOrder.Count > 0)
							{
								Session.Current.SignalKeyCache.Remove(Session.Current.SignalKeyCacheOrder.Dequeue());
							}
						}
						bool knownState = Session.Current.LastSentState.TryGetValue(stateKey, out var lastState);
						Session.Current.LastSentState[stateKey] = signalState;
						if (!knownState)
						{
							// ТОЧНАЯ ЭВИКЦИЯ старейших (эталон — RegisterTrackOp в TrackSync
							// и _signalKeyCache выше): ключ enqueue'ится только при вставке —
							// обновление состояния живого сигнала очередь не растит
							Session.Current.LastSentStateOrder.Enqueue(stateKey);
							while (Session.Current.LastSentState.Count > MaxTrackedSignalStates && Session.Current.LastSentStateOrder.Count > 0)
							{
								Session.Current.LastSentState.Remove(Session.Current.LastSentStateOrder.Dequeue());
							}
						}
						if (!fullSnapshot && lastState == signalState)
						{
							continue;
						}
						// DTO обязателен только элементу, уходящему в сообщение;
						// сигнал из промаха кэша уже держит его с построения ключа
						signalRef ??= RefOf(signal);
						if (signalRef != null)
						{
							signalRefs ??= new List<TrackRefDto>();
							stateValues ??= new List<byte>();
							signalRefs.Add(signalRef);
							stateValues.Add(signalState);
						}
					}
				}
			}
			if (fullSnapshot)
			{
				Session.Current.LastFullSend = Time.unscaledTime;
			}
			if (signalRefs != null)
			{
				net.BroadcastLow(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.SignalStatesSync,
					SignalStateRefs = signalRefs.ToArray(),
					SignalStates = stateValues.ToArray()
				}));
				MpLog.Dbg($"SignalStates: sent {signalRefs.Count} state(s){(fullSnapshot ? " (full)" : " (diff)")}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SignalSync.TickStateSync failed: {ex.Message}");
		}
	}

	public static void ApplyStates(NetMessage msg)
	{
		try
		{
			// такт хоста по сигналам (3с дифф / 30с полный снимок) — единственный
			// периодический клиентский вход сюда: заодно повторяем отложенные SignalSyncMsg
			ApplyPendingClientSignals();
			if (msg.SignalStateRefs == null || msg.SignalStates == null)
			{
				return;
			}
			int appliedCount = 0;
			for (int i = 0; i < msg.SignalStateRefs.Length && i < msg.SignalStates.Length; i++)
			{
				var connection = Resolve(msg.SignalStateRefs[i]);
				var signal = connection?.Signal;
				if (signal != null)
				{
					ForceVisualState(signal, (RailSignalState)msg.SignalStates[i]);
					appliedCount++;
				}
			}
			if (appliedCount > 0)
			{
				MpLog.Dbg($"SignalStates: applied {appliedCount}/{msg.SignalStateRefs.Length}");
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SignalSync.ApplyStates failed: {ex.Message}");
		}
	}

	private static void ForceVisualState(RailSignal signal, RailSignalState state)
	{
		try
		{
			var bindingAttr = BindingFlags.Instance | BindingFlags.NonPublic;
			_signalStateField ??= typeof(RailSignal).GetField("_state", bindingAttr);
			_signalMeshFilterField ??= typeof(RailSignal).GetField("MeshFilter", bindingAttr);
			_signalMeshColliderField ??= typeof(RailSignal).GetField("MeshCollider", bindingAttr);
			_signalDirectionRendererField ??= typeof(RailSignal).GetField("_directionMeshRenderer", bindingAttr);
			// GetMesh/GetDirectionMaterial — abstract-методы: делегат из объявления базового
			// типа виртуально диспетчеризует в override конкретного сигнала. Универсального
			// CreateDelegate<T>() в референс-ассембли net48 нет (CS0308) — CreateDelegate(Type)
			_signalGetMesh ??= typeof(RailSignal).GetMethod("GetMesh", bindingAttr)
				?.CreateDelegate(typeof(Func<RailSignal, RailSignalState, Mesh>)) as Func<RailSignal, RailSignalState, Mesh>;
			_signalGetDirectionMaterial ??= typeof(RailSignal).GetMethod("GetDirectionMaterial", bindingAttr)
				?.CreateDelegate(typeof(Func<RailSignal, RailSignalState, Material>)) as Func<RailSignal, RailSignalState, Material>;
			_signalStateField?.SetValue(signal, state);
			var mesh = _signalGetMesh?.Invoke(signal, state);
			var material = _signalGetDirectionMaterial?.Invoke(signal, state);
			if (mesh != null)
			{
				object filterObject = _signalMeshFilterField?.GetValue(signal);
				var meshFilter = filterObject as MeshFilter;
				if (meshFilter != null)
				{
					meshFilter.sharedMesh = mesh;
				}
				object colliderObject = _signalMeshColliderField?.GetValue(signal);
				var meshCollider = colliderObject as MeshCollider;
				if (meshCollider != null)
				{
					meshCollider.sharedMesh = mesh;
				}
			}
			object rendererObject = _signalDirectionRendererField?.GetValue(signal);
			var meshRenderer = rendererObject as MeshRenderer;
			if (meshRenderer != null && material != null)
			{
				meshRenderer.sharedMaterial = material;
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"Signal ForceVisualState: {ex.Message}");
		}
	}

	public static bool BuildPrefix(RailSignal signal, ref bool send)
	{
		send = false;
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || Applying)
		{
			return true;
		}
		try
		{
			var signalRef = RefOf(signal);
			if (signalRef == null)
			{
				// не можем адресовать сигнал: клиент не строил локально, а хост строил
				// «в никуда» — send=false, BuildPostfix не зовётся, броадкаста нет,
				// сигнал существовал только у хоста. Fail-closed на обеих сторонах
				return BlockClientSignal(signal, "no ref");
			}
			if (net.IsHost)
			{
				send = true;
				return true;
			}
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return BlockClientSignal(signal, "commands blocked");
			}
			bool allowed = Permissions.Check(Permissions.Tracks, "mp_act_place_signals");
			if (!allowed)
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_action_no_rights"));
			}
			if (allowed)
			{
				net.SendToHost(MpJson.Serialize(new NetMessage
				{
					Type = MsgType.SignalSyncMsg,
					SignalConnection = signalRef,
					SignalAssetId = signal.SharedData.AssetId
				}));
			}
			try
			{
				UnityEngine.Object.Destroy(signal.gameObject);
			}
			catch (Exception ex)
			{
				// локальный объект уже заменён интентом хосту: подтверждение хоста перестроит его состояние
				MpLog.Swallowed("SignalSync.BuildPrefix: destroy local object", ex);
			}
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"SignalSync.BuildPrefix failed: {ex.Message}");
			// на хосте return true строил сигнал без броадкаста (send=false) —
			// расхождение с клиентами; снимаем заготовку, как на клиенте
			return BlockClientSignal(signal, "exception");
		}
	}

	/// <summary>Постановка сигнала отменена (нет адреса или сбой) — убрать заготовку, вернуть false.</summary>
	private static bool BlockClientSignal(RailSignal signal, string why)
	{
		MpLog.Info($"SignalSync: signal build blocked ({why})");
		try
		{
			if (signal != null)
			{
				UnityEngine.Object.Destroy(signal.gameObject);
			}
		}
		catch (Exception ex)
		{
			MpLog.Dbg($"SignalSync.BlockClientSignal failed: {ex.Message}");
		}
		return false;
	}

	public static void BuildPostfix(RailSignal signal)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || !net.IsHost || Applying)
		{
			return;
		}
		try
		{
			var signalRef = RefOf(signal);
			if (signalRef != null)
			{
				BroadcastHostSignal(net, new NetMessage
				{
					Type = MsgType.SignalSyncMsg,
					SignalConnection = signalRef,
					SignalAssetId = signal.SharedData.AssetId
				});
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SignalSync.BuildPostfix failed: {ex.Message}");
		}
	}

	/// <summary>Хост: журнал + рассылка собственного (host-local) изменения сигнала.
	/// Собственные сигналы хоста не проходят клиентский op-поток — без записи в
	/// журнал краш-восстановление и реконнект-реплей теряли всё, что хост построил
	/// или снёс сам после сейва (эталон — TrackBuildSync.SubmitTrackBuild).</summary>
	private static void BroadcastHostSignal(NetSession net, NetMessage message)
	{
		OperationStreams.BumpWorldSeq();
		TrackBuildSync.InjectWorldSeq(message, OperationStreams.WorldSeq);
		string json = MpJson.Serialize(message);
		OpJournal.Append(OperationStreams.WorldSeq, json);
		net.Broadcast(json);
	}

	public static bool RemovePrefix(RailSignal signal)
	{
		var net = ModEntry.Net;
		if (net == null || !net.IsActive || Applying)
		{
			return true;
		}
		try
		{
			var signalRef = RefOf(signal);
			if (signalRef == null)
			{
				// клиент: снос без адреса ушёл бы мимо хоста (локальный рассинхрон)
				return net.IsHost;
			}
			if (net.IsHost)
			{
				// сносим сами под Applying — как Apply/RestoreRemovedSignal (голый
				// signal.Remove() зашёл бы в этот же префикс повторно и рассылал снос
				// дважды), а журнал и рассылку (свои сносы иначе терялись краш-реплеем)
				// — строго ПОСЛЕ фактического удаления: раньше запись шла ДО
				// оригинального Remove, и исключение сноса оставляло бы сигнал у
				// хоста, но уже снесённым у клиентов и в реплее — отката записи нет
				Applying = true;
				try
				{
					signal.Remove();
				}
				finally
				{
					Applying = false;
				}
				BroadcastHostSignal(net, new NetMessage
				{
					Type = MsgType.SignalSyncMsg,
					SignalConnection = signalRef,
					SignalRemoved = true
				});
				return false;
			}
			// сначала CanSubmitCommands, затем Permissions — тот же порядок, что в
			// BuildPrefix (и WireSync.ApplyPrefix/RouteEditSync): при обоих отказах
			// игрок видит одну и ту же первую причину у постройки и у сноса
			if (!SessionController.CanSubmitCommands)
			{
				ModEntry.NotifyIntentBlocked();
				return false;
			}
			if (!Permissions.Check(Permissions.Tracks, "mp_act_remove_signals"))
			{
				ModEntry.ShowNotification(MpStrings.Get("mp_action_no_rights"));
				return false;
			}
			net.SendToHost(MpJson.Serialize(new NetMessage
			{
				Type = MsgType.SignalSyncMsg,
				SignalConnection = signalRef,
				SignalRemoved = true
			}));
			return false;
		}
		catch (Exception ex)
		{
			MpLog.Error($"SignalSync.RemovePrefix failed: {ex.Message}");
			return net.IsHost;
		}
	}

	// Поставить или снять сигнал. На хосте — с проверкой владения и денег, списанием/возвратом
	// и рассылкой; на клиенте — просто применить присланное хостом.
	public static void Apply(NetMessage msg)
	{
		try
		{
			// сначала более старые отложенные: они предшествуют входящему сообщению,
			// и remove, применённый раньше своего place, переворачивал бы исход
			ApplyPendingClientSignals();
			// HostApplySide — краш-реплей применяет сигнал по-хозяйски
			bool flagHost = ModEntry.HostApplySide;
			var connection = Resolve(msg.SignalConnection);
			if (connection == null)
			{
				if (flagHost)
				{
					// нерезолв — не «успех»: раньше тихий return резолвился Applied,
					// журналировался и ack-ался, хотя клиент уже уничтожил локальный сигнал
					MpOpContext.RejectApply("signal_connection_unresolved");
					return;
				}
				// клиентский broadcast-путь: BeginApply для SignalSyncMsg не открывается
				// (тип — не world-confirmation), RejectApply некому потребить — флаг
				// повисал бы до следующей операции, а сообщение терялось навсегда.
				// Путь обычно просто ещё отложен у получателя (deferred
				// TrackBuildConfirmed) — повторим, когда доедет
				EnqueuePendingClientSignal(msg);
				return;
			}
			Company company = null;
			if (flagHost && !HostAllowsSignal(msg, connection, out company))
			{
				return;
			}
			// данные для возврата снимаем ДО Remove(): у уничтоженного объекта
			// BuildTime/SharedData больше не читаются
			double numRemovedPrice = 0.0;
			float numRemovedBuildTime = 0f;
			if (msg.SignalRemoved)
			{
				var removedSignal = connection.Signal;
				if (removedSignal != null && removedSignal.SharedData != null)
				{
					numRemovedPrice = removedSignal.SharedData.Price;
					numRemovedBuildTime = removedSignal.BuildTime;
				}
			}
			double? charged = null;
			// VT205-10: снос/установка сигнала не имеет инверсии в журнале (и
			// восстановление снесённого сигнала зависит от живого рельса). До первой
			// мутации помечаем журнал incomplete: любой сбой после неё (деньги,
			// рассылка) → Rollback=false → MpTaint вместо «пустого отката».
			MutationJournal.NoteUncovered("signal place/remove; not invertible");
			Applying = true;
			try
			{
				if (msg.SignalRemoved)
				{
					if (connection.Signal != null)
					{
						connection.Signal.Remove();
						charged = 0.0 - SignalRefund(numRemovedPrice, numRemovedBuildTime);
					}
				}
				else
				{
					// сигнал уже стоит — мутации нет, но выход ДО рассылки, как было бы
					// здесь, прятал его от клиентов без сигнала навсегда: строивший клиент
					// уничтожил свою заготовку в BuildPrefix, сигналы не входят в зонную
					// сверку зданий (RailSignal — не Building) и StateSync меняет только
					// визуал существующих. Симметрично сносу выше («уже снесён» — скип
					// мутации, рассылка идёт): деньги не списываем (сигнал оплачен при
					// исходной постройке), charged остаётся null
					if (connection.Signal == null)
					{
						var newSignal = UnityEngine.Object.Instantiate(Manager<AssetLibrary>.Current.Get<RailSignal>(msg.SignalAssetId));
						newSignal.Build(connection);
						charged = newSignal.SharedData != null ? newSignal.SharedData.Price : 0.0;
					}
				}
			}
			finally
			{
				Applying = false;
			}
			if (flagHost && company != null && charged.HasValue && charged.Value != 0.0)
			{
				ApplySignalMoney(company, charged.Value);
			}
			var net = ModEntry.Net;
			if (net != null && net.IsActive && net.IsHost && net.HasAudience())
			{
				net.Broadcast(MpJson.Serialize(msg));
			}
			// клиент: эхо своей команды закрывает её ожидание. SignalSyncMsg не входит в
			// подтверждения мира (IsWorldConfirmation), и без этого команда ждала таймаута и сводки.
			// VT205-06: номера операций у каждого клиента свои — чужое эхо отсекают nonce и
			// ActorPlayerId (хост штампует его из потока отправителя)
			if (!flagHost && PendingCommands.IsOwnConfirmation(msg, MultiplayerState.ClientJoinNonce, MultiplayerState.MyPlayerId))
			{
				PendingCommands.OnConfirmed(msg.OpSeq, MsgType.SignalSyncMsg);
			}
		}
		catch (Exception ex)
		{
			// как TerrainSync.ApplyIntentOnHost: к моменту исключения мутации могли
			// уже произойти — честное «частично применено», а не тихий успех
			MpOpContext.Fail("apply_error", "SignalSync.Apply", ex);
		}
	}

	/// <summary>Клиент: запомнить broadcast SignalSyncMsg с нерезолвом пути — повторить,
	/// когда путь доедет (deferred TrackBuildConfirmed). Совсем без адреса повторять нечего.</summary>
	private static void EnqueuePendingClientSignal(NetMessage msg)
	{
		if (msg == null || msg.SignalConnection == null)
		{
			MpLog.Dbg("SignalSync: SignalSyncMsg without connection ref — dropped");
			return;
		}
		if (Session.Current.PendingClientSignals.Count >= PendingClientSignalsCap)
		{
			MpLog.Info($"SignalSync: pending signal queue full ({PendingClientSignalsCap}) — dropped");
			return;
		}
		Session.Current.PendingClientSignals.Add((msg, Time.unscaledTime));
		MpLog.Info($"SignalSync: signal {(msg.SignalRemoved ? "REMOVE" : "PLACE")} deferred — rail not arrived yet ({Session.Current.PendingClientSignals.Count} pending)");
	}

	/// <summary>Клиент: повтор отложенных SignalSyncMsg. Вызывается из Apply (пришёл новый
	/// сигнальный трафик) и из ApplyStates (периодический такт хоста 3с дифф / 30с снимок —
	/// другого клиентского тика у сигналов нет). На хосте/реплее очередь не трогается.</summary>
	private static void ApplyPendingClientSignals()
	{
		if (Session.Current.PendingClientSignals.Count == 0 || ModEntry.HostApplySide)
		{
			return;
		}
		// снимок + пересборка: Apply(pending) рекурсивно заходит в этот же дрен,
		// и удаление по живым индексам ломало бы внешний цикл
		var snapshot = Session.Current.PendingClientSignals.ToArray();
		Session.Current.PendingClientSignals.Clear();
		float now = Time.unscaledTime;
		foreach (var pending in snapshot)
		{
			if (now - pending.EnqueuedAt >= ModEntry.DeferredTtlSeconds)
			{
				// путь не приехал за TTL deferred-очереди (стройка клиента сама истекла
				// или путь снесли у хоста) — ждать дальше бессмысленно
				MpLog.Info("SignalSync: pending signal expired — rail never arrived");
				continue;
			}
			if (Resolve(pending.Msg.SignalConnection) != null)
			{
				// резолв уже успешен — повторного захода в очередь не будет
				MpLog.Info($"SignalSync: applying pending signal {(pending.Msg.SignalRemoved ? "REMOVE" : "PLACE")} late");
				Apply(pending.Msg);
			}
			else
			{
				Session.Current.PendingClientSignals.Add(pending);
			}
		}
	}

	/// <summary>Откат MutationJournal: вернуть снесённый вместе с рельсом сигнал на его
	/// соединение. Тихо — без рассылки и OpJournal: клиенты провалившуюся операцию не видели
	/// и сигнал не теряли, а Build под флагом Applying не уходит в BuildPrefix/BuildPostfix.
	/// Исключение = сигнал не восстановлен (журнал пометит откат неполным).</summary>
	internal static void RestoreRemovedSignal(TrackRefDto signalRef, int signalAssetId)
	{
		var connection = Resolve(signalRef);
		if (connection == null)
		{
			throw new Exception($"connection not resolved @ {signalRef.X},{signalRef.Z}#{signalRef.ConnectionIndex}");
		}
		if (connection.Signal != null)
		{
			// рельс уцелел или сигнал уже восстановлен — мутации нет, это успех
			return;
		}
		var signalAsset = Manager<AssetLibrary>.Current.Get<RailSignal>(signalAssetId);
		if (signalAsset == null)
		{
			throw new Exception($"signal asset {signalAssetId} not found");
		}
		Applying = true;
		try
		{
			UnityEngine.Object.Instantiate(signalAsset).Build(connection);
		}
		finally
		{
			Applying = false;
		}
		if (connection.Signal == null)
		{
			throw new Exception($"signal NOT restored @ {signalRef.X},{signalRef.Z}#{signalRef.ConnectionIndex}");
		}
	}

	// Хост: вправе ли актор менять сигнал на этом пути, можно ли его здесь поставить и хватит ли
	// денег. company — чья касса платит. false = операция отклонена.
	private static bool HostAllowsSignal(NetMessage msg, RailConnection railConnection, out Company company)
	{
		company = null;
		// fail-closed: сбой проверки владения = ОТКАЗ, а не провал в мутацию
		// (раньше catch проглатывал исключение и сигнал применялся без проверки)
		try
		{
			var actor = MpOpContext.ActorCompany();
			if (!OwnershipPolicy.EnsureCanModifyBuilding(actor, railConnection.Track, "signal"))
			{
				// первичный (и самый частый) отказ: без квитанции клик молча «съедался»
				MpOpContext.Reject(OwnershipPolicy.DenyReason(actor, railConnection.Track));
				return false;
			}
			company = CompanyResolver.Resolve(actor?.CompanyId ?? 0);
			if (company == null && ModEntry.ReplayingJournal)
			{
				// Реплей: касса — только компания доверенного актора из заголовка
				// журнала; Company.Current/владелец пути не фолбэк.
				MpOpContext.Reject("no_company_assignment");
				return false;
			}
		}
		catch (Exception ex)
		{
			MpLog.Error($"SignalSync ownership check failed — DENY: {ex.Message}");
			MpOpContext.Reject("signal_ownership_check_failed");
			return false;
		}
		// живой хост, компания актора не резолвится (запись в реестре есть — игровой
		// компании ещё нет): раньше проверки денег ниже молча пропускались, а
		// ApplySignalMoney(null) — no-op, и сигнал строился бесплатно. Эталон — гейт
		// no_company_assignment из HandleCase_TrackBuildConfirmed: separate — отказ,
		// coop — кассой становится общая компания (как CompanyOfActorOrFallback)
		if (company == null && !ModEntry.ReplayingJournal)
		{
			if (CompanyRegistry.IsSeparate)
			{
				MpLog.Info($"SIGNAL-DENIED: actor without company assignment (seq={msg.OpSeq})");
				MpOpContext.Reject("no_company_assignment");
				return false;
			}
			company = Company.Current;
		}
		// в синглплеере цену списывает RailSignalBuilderTool; клиентские
		// сигналы приходили сюда мимо тула и строились/сносились бесплатно
		if (!msg.SignalRemoved)
		{
			if (!railConnection.CanSetSignal())
			{
				MpOpContext.Reject("signal_not_allowed_here");
				return false;
			}
			var signalAsset = Manager<AssetLibrary>.Current.Get<RailSignal>(msg.SignalAssetId);
			if (signalAsset == null || signalAsset.SharedData == null)
			{
				MpOpContext.Reject("signal_not_allowed_here");
				return false;
			}
			if (company != null && ModEntry.BalanceChecked && !company.HasEnoughMoney(signalAsset.SharedData.Price))
			{
				// SignalSyncMsg — командный тип: причину несёт штатный ack конвейера.
				// DenyNonCommand слал бы поверх ack ещё и ActionDenied — двойной отказ
				MpOpContext.Reject("not_enough_money");
				return false;
			}
		}
		return true;
	}

	/// <summary>Возврат за снос по формуле RemoveHelper.GetRemovePrice без сравнения
	/// с Company.Current: на хосте MP Current — компания хоста, и для чужого владельца
	/// формула игры меняет знак. Актёр уже проверен владением как хозяин пути.</summary>
	private static double SignalRefund(double price, float buildTime)
	{
		if (LazyManager<TimeManager>.Current.WorldTime > buildTime)
		{
			return price * 0.3 * (double)WorldSettings.Current.RemovePriceMultiplier;
		}
		return price;
	}

	/// <summary>net &gt; 0 — списание цены постройки, net &lt; 0 — возврат за снос.
	/// Списание привязано к фактической мутации (сигнал реально построен/снесён),
	/// поэтому повторная доставка сообщения не списывает дважды.</summary>
	private static void ApplySignalMoney(Company company, double net)
	{
		try
		{
			if (company == null || double.IsNaN(net) || double.IsInfinity(net))
			{
				return;
			}
			long eventId = EconomyRouter.AllocateEventId();
			string companyGuid = CompanyRegistry.ByGameId(company.Id)?.Guid;
			EconomyRouter.Post(eventId, companyGuid, EconomyRouter.Category.Build, 0.0 - net, "signal");
			// MutationJournal здесь НЕ открыт (журнал ведётся только для командных типов) —
			// ранее стоял мёртвый вызов NoteMoney, создававший иллюзию покрытия откатом
			company.AddMoney(0.0 - net, BudgetItem.Buildings, false);
		}
		catch (Exception ex)
		{
			MpLog.Error($"SignalSync money failed: {ex.Message}");
			// VT205-10: сигнал уже снесён/поставлен (NoteUncovered выше) — сбой
			// списания/возврата обязан увести операцию в Failed → taint, а не
			// молча оставить мир с несогласованными деньгами при ack Ok.
			MpOpContext.NotePartialApply("apply_error: signal money failed");
		}
	}

	private static TrackRefDto RefOf(RailSignal signal)
	{
		try
		{
			var connection = signal.Connection;
			if ((connection?.Track) == null)
			{
				return null;
			}
			var trackRef = BuildCapture.RefOf(connection.Track);
			return new TrackRefDto
			{
				AssetId = trackRef.AssetId,
				X = trackRef.X,
				Y = trackRef.Y,
				Z = trackRef.Z,
				Rotation = trackRef.Rotation,
				Shape = trackRef.Shape,
				ConnectionIndex = connection.Index
			};
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SignalSync.RefOf", swallowed);
			return null;
		}
	}

	private static RailConnection Resolve(TrackRefDto connectionRef)
	{
		if (connectionRef == null)
		{
			return null;
		}
		var building = BuildCapture.FindByRef(new BuildingRefDto
		{
			AssetId = connectionRef.AssetId,
			X = connectionRef.X,
			Y = connectionRef.Y,
			Z = connectionRef.Z,
			Rotation = connectionRef.Rotation,
			Shape = connectionRef.Shape
		});
		var track = building as Track;
		if (track == null)
		{
			return null;
		}
		try
		{
			var connection = track.GetConnection(connectionRef.ConnectionIndex);
			return connection as RailConnection;
		}
		catch (Exception swallowed)
		{
			MpLog.Swallowed("SignalSync.Resolve", swallowed);
			return null;
		}
	}
}
