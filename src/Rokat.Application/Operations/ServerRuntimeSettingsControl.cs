namespace Rokat.Application.Operations;

/// <summary>Publishes the durable server policy to long-lived request and media admission services.</summary>
public sealed class ServerRuntimeSettingsControl(ServerRuntimeSettingsDefaults bounds)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, AdmissionReservation> _reservations = [];
    private RuntimePolicy _current = new(1, bounds.VoiceRoomCapacity, bounds.VoiceRoomCapacity,
        bounds.MaximumVoiceRooms, bounds.MaximumVoicePeers, bounds.MaximumActiveForumTopics,
        bounds.DefaultBotTimeZone);

    public SemaphoreSlim AdmissionGate { get; } = new(1, 1);

    public RuntimePolicy Current
    {
        get { lock (_gate) return _current; }
    }

    public void Apply(long version, int maximumVoiceParticipantsPerRoom, int maximumActiveVoiceRooms,
        int maximumActiveVoicePeers, int maximumActiveForumTopics, string defaultBotTimeZone)
    {
        if (maximumVoiceParticipantsPerRoom is < 2 || maximumVoiceParticipantsPerRoom > bounds.VoiceRoomCapacity ||
            maximumActiveVoiceRooms is < 1 || maximumActiveVoiceRooms > bounds.MaximumVoiceRooms ||
            maximumActiveVoicePeers is < 1 || maximumActiveVoicePeers > bounds.MaximumVoicePeers ||
            maximumActiveForumTopics is < 1 || maximumActiveForumTopics > 100_000)
            throw new ArgumentOutOfRangeException(nameof(maximumVoiceParticipantsPerRoom));
        _ = TimeZoneInfo.FindSystemTimeZoneById(defaultBotTimeZone);
        lock (_gate)
            _current = new RuntimePolicy(version, maximumVoiceParticipantsPerRoom, bounds.VoiceRoomCapacity,
                maximumActiveVoiceRooms, maximumActiveVoicePeers, maximumActiveForumTopics, defaultBotTimeZone);
    }

    /// <summary>Reserves a global peer and room slot while the caller performs irreversible SFU work.</summary>
    public bool TryReserveAdmission(IReadOnlyCollection<string> activeRooms, IReadOnlyCollection<Guid> activeAdmissionIds,
        string targetRoomId, string? releasedRoomId, Guid? releasedAdmissionId,
        out Guid reservationId, out string? failureCode)
    {
        lock (_gate)
        {
            var pendingReleasedAdmissionIds = _reservations.Values
                .Where(reservation => reservation.ReleasedAdmissionId.HasValue)
                .Select(reservation => reservation.ReleasedAdmissionId!.Value).ToHashSet();
            var effectivePeers = activeAdmissionIds.Count(id => !pendingReleasedAdmissionIds.Contains(id)) +
                                 _reservations.Count + 1;
            if (releasedAdmissionId is null && effectivePeers > _current.MaximumActiveVoicePeers)
            {
                reservationId = Guid.Empty;
                failureCode = "VoicePeerLimitReached";
                return false;
            }

            var rooms = activeRooms.ToHashSet(StringComparer.Ordinal);
            var targetAlreadyActive = rooms.Contains(targetRoomId) ||
                                      _reservations.Values.Any(reservation => reservation.TargetRoomId == targetRoomId);
            foreach (var pending in _reservations.Values)
            {
                if (pending.ReleasedRoomId is { } released) rooms.Remove(released);
                rooms.Add(pending.TargetRoomId);
            }
            if (releasedRoomId is { } source) rooms.Remove(source);
            rooms.Add(targetRoomId);
            if (!targetAlreadyActive && rooms.Count > _current.MaximumActiveVoiceRooms && releasedRoomId is null)
            {
                reservationId = Guid.Empty;
                failureCode = "VoiceRoomLimitReached";
                return false;
            }

            reservationId = Guid.NewGuid();
            _reservations.Add(reservationId, new AdmissionReservation(targetRoomId, releasedRoomId,
                releasedAdmissionId));
            failureCode = null;
            return true;
        }
    }

    /// <summary>Removes a completed or abandoned in-flight admission reservation.</summary>
    public void ReleaseReservation(Guid reservationId)
    {
        lock (_gate) _reservations.Remove(reservationId);
    }

    private sealed record AdmissionReservation(string TargetRoomId, string? ReleasedRoomId,
        Guid? ReleasedAdmissionId);

    /// <summary>Immutable policy snapshot, including the allocated startup room capacity.</summary>
    public sealed record RuntimePolicy(long Version, int MaximumVoiceParticipantsPerRoom, int VoiceRoomCapacity,
        int MaximumActiveVoiceRooms, int MaximumActiveVoicePeers, int MaximumActiveForumTopics,
        string DefaultBotTimeZone);
}
