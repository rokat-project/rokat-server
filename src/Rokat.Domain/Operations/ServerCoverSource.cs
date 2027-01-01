namespace Rokat.Domain.Operations;

public sealed record ServerCoverSource(byte[] Content, string ContentType, double X, double Y, double Scale);
