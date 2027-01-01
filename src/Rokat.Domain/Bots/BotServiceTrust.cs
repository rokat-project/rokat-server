namespace Rokat.Domain.Bots;

/// <summary>A durable Noise service binding established by administrator consent, independent of pending intents.</summary>
public sealed record BotServiceTrust(string Origin, Guid ApplicationId, string PublicKey);
