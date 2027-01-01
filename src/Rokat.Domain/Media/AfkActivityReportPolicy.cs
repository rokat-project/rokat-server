namespace Rokat.Domain.Media;

/// <summary>Accepts an idle decision only for the current settings and the reporting owner's exact live admission.</summary>
public static class AfkActivityReportPolicy
{
    public static bool ShouldClearPlacement(Guid? reportedAdmissionId, long settingsVersion, long reportedVersion,
        Guid placementAuthSessionId, Guid authSessionId)
    {
        return reportedAdmissionId is null && settingsVersion == reportedVersion &&
               placementAuthSessionId == authSessionId;
    }

    public static bool ShouldMove(bool active, Guid? afkChannelId, long settingsVersion, long reportedVersion,
        Guid? reportedAdmissionId, MediaAdmission? admission, Guid userId, Guid authSessionId)
    {
        return !active && afkChannelId.HasValue && settingsVersion == reportedVersion && admission is not null &&
               admission.Id == reportedAdmissionId && admission.UserId == userId &&
               admission.AuthSessionId == authSessionId &&
               admission.RevokedAt is null;
    }
}
