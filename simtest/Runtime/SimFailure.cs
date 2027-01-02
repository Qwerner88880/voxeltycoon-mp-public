using System;

namespace SimTest;

/// <summary>Провал проверки. Код и ключ объекта не меняются от запуска к запуску: по ним сокращается запись.</summary>
internal sealed class SimFailure(string code, string key, string details) : Exception($"{code} {key}: {details}")
{
    public string Code => code;

    public string Key => key;
}
