namespace Rokat.Infrastructure.Bots;

/// <summary>Retains the single runtime worker's sweep position across its short-lived database scopes.</summary>
public sealed class BotMaintenanceSchedule
{
    internal Guid? After { get; set; }
    internal DateTimeOffset NextAccessCheck { get; set; }
    internal DateTimeOffset NextCleanup { get; set; }
}
