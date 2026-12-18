using System;
using VoxelTycoon;
using VoxelTycoonMP.Net;

namespace VoxelTycoonMP;

// Временно делает другую компанию «текущей» для игры на время операции хоста (using).
public static class ScopedCompany
{
	private sealed class ScopeToken : IDisposable
	{
		private readonly Company _previous;
		private readonly int _depthAtPush;

		public ScopeToken(Company previous, int depthAtPush)
		{
			_previous = previous;
			_depthAtPush = depthAtPush;
		}

		public void Dispose()
		{
			// восстанавливает состояние на момент Push: dispose вложенного scope
			// (в т.ч. другой компании) не должен убивать внешний scope
			_active = _previous;
			_depth = _depthAtPush;
		}
	}

	[ThreadStatic]
	private static Company _active;

	[ThreadStatic]
	private static int _depth;

	public static Company ActiveOverride => _active;

	public static IDisposable Push(Company owner)
	{
		if (owner == null || !CompanyRegistry.IsSeparate)
		{
			return null;
		}
		if (_depth > 0 && _active != owner)
		{
			// Вложенный push другой компании разрешён: вызыватели результат Push не
			// проверяют, а возврат null (отказ) молча исполнял бы операцию под ВНЕШНЕЙ
			// компанией — деньги/наука уходили не тому владельцу в separate-режиме.
			// Снимок в ScopeToken восстанавливает внешний scope после Dispose внутреннего
			// id компаний — как в логах реестра (CompanyRegistry): имена в separate-режиме
			// генерятся из displayName игроков и могут дублироваться, без id «кто кого
			// перебил» по логу не восстановить
			MpLog.Info($"SCOPED-COMPANY nested push (depth {_depth}): id={_active?.Id} '{_active?.Name}' -> id={owner.Id} '{owner.Name}'");
		}
		var token = new ScopeToken(_active, _depth);
		_active = owner;
		_depth++;
		return token;
	}
}
