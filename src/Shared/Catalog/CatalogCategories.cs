namespace Rokat.Catalog.Catalog;

/// <summary>Defines the categories accepted by the catalog and offered to publishers.</summary>
internal static class CatalogCategories
{
    internal const string DefaultServer = "gaming";

    internal static IReadOnlyList<string> Servers { get; } =
        Array.AsReadOnly([DefaultServer, "team-finder", "clans", "esports", "roleplay", "game-servers",
            "social", "memes", "anime", "fandoms", "creators", "music", "creative", "technology", "other"]);
    internal static IReadOnlyList<string> Bots { get; } =
        Array.AsReadOnly(["moderation", "administration", "game-integrations", "matchmaking", "events",
            "statistics", "audio", "entertainment", "economy", "notifications", "ai", "utilities"]);
}
