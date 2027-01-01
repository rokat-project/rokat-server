namespace Rokat.Application.Media;

/// <summary>Reports a secret-free media boundary failure.</summary>
public sealed class MediaAccessException(string code, Exception? innerException = null)
    : Exception(code, innerException)
{
    public string Code { get; } = code;
}
