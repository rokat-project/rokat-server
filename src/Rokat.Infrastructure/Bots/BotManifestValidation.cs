using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Bots;

/// <summary>Validates a small V1 manifest before retaining the administrator's exact consent.</summary>
internal static partial class BotManifestValidation
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 16 };

    internal static string Hash(string value)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    internal static BotManifestDto Read(string json, string applicationOrigin)
    {
        BotManifestDto manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BotManifestDto>(json, Json) ?? throw Invalid();
        }
        catch (JsonException e)
        {
            throw Invalid(e.Path);
        }

        if (manifest.SchemaVersion != 1 || !BotApiVersions.IsValid(manifest.SupportedApiVersions) ||
            manifest.ApplicationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(manifest.Name) || manifest.Name.Length > 128 ||
            manifest.Description is null or { Length: > 2000 } || manifest.Developer is null or { Length: > 128 } ||
            string.IsNullOrEmpty(manifest.Version) || !SemVer().IsMatch(manifest.Version) ||
            manifest.Commands is null || manifest.Commands.Count > 50 || manifest.Commands.Any(x => x is null) ||
            manifest.Commands.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != manifest.Commands.Count)
            throw Invalid();
        var endpoint =
            BotRemoteHttp.RequireUrl(manifest.InstallationEndpoint);
        if (!string.Equals(Rokat.Contracts.Transport.RokatTransport.Origin(endpoint).GetLeftPart(UriPartial.Authority), applicationOrigin,
                StringComparison.OrdinalIgnoreCase)) throw Invalid();
        BotGrantPolicy.RequireDeclaration(manifest.RequiredPermissions, manifest.OptionalPermissions);
        foreach (var command in manifest.Commands)
        {
            if (!Key().IsMatch(command.Key ?? "") || command.Description is null or { Length: > 300 } ||
                command.Usage?.Length > 300) throw Invalid();
            try
            {
                BotNativeInputValidation.ValidateCommand(command);
            }
            catch (BotRuleException)
            {
                throw Invalid();
            }
        }

        return manifest;
    }

    private static BotRuleException Invalid(string? fieldPath = null)
    {
        return new BotRuleException("BotConfigurationInvalid", "The V1 bot configuration is invalid or unsupported.",
            fieldPath);
    }

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex Key();

    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex SemVer();
}
