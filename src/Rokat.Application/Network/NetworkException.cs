namespace Rokat.Application.Network;

/// <summary>Represents a stable Rokat Network application error code.</summary>
public sealed class NetworkException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
