using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Stores only approved public channel fields in the event's optional related data.</summary>
internal static class ChannelAuditChanges
{
    public const string Action = "User.ChannelUpdated";

    public static async Task<string?> CaptureAsync(RokatDbContext database, Channel channel,
        UpdateChannelCommand command, Channel? parent, CancellationToken ct)
    {
        var changes = new List<AdministrationAuditChange>(4);
        if (channel.ParentId != parent?.Id)
        {
            var previous = channel.ParentId is { } id
                ? await database.Channels.AsNoTracking().Where(item => item.Id == id)
                    .Select(item => item.Name).SingleOrDefaultAsync(ct)
                : null;
            changes.Add(new("category", previous, parent?.Name, channel.ParentId, parent?.Id));
        }
        if (channel.Name != command.Name)
            changes.Add(new("name", channel.Name, command.Name));
        if (channel.Position != command.Position)
            changes.Add(new("position", channel.Position.ToString(CultureInfo.InvariantCulture),
                command.Position.ToString(CultureInfo.InvariantCulture)));
        if (command.IconSpecified && channel.IconKey != command.IconKey)
            changes.Add(new("icon", channel.IconKey, command.IconKey));
        return changes.Count == 0 ? null : JsonSerializer.Serialize(changes);
    }

    public static IReadOnlyList<AdministrationAuditChange>? Read(AuditEntry entry)
    {
        // RelatedName contains a role name on assignment events. Channel updates had no related value.
        if (entry.Action != Action || entry.RelatedName is null) return null;
        try
        {
            return JsonSerializer.Deserialize<AdministrationAuditChange[]>(entry.RelatedName)?
                .Where(change => change?.Field is "name" or "category" or "position" or "icon").ToArray();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
