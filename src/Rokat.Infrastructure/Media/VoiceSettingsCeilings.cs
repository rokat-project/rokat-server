using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Media;

/// <summary>Reads both live voice ceilings inside the same transaction as the channel change.</summary>
internal sealed record VoiceSettingsCeilings(int Bitrate, int Participants)
{
    public static async Task<VoiceSettingsCeilings> ReadAsync(RokatDbContext database, CancellationToken ct) =>
        await database.ServerSettings.AsNoTracking().Select(settings => new VoiceSettingsCeilings(
            settings.MaximumMicrophoneBitrateKbps, settings.MaximumVoiceParticipantsPerRoom))
            .SingleOrDefaultAsync(ct) ?? new VoiceSettingsCeilings(256, 16);
}
