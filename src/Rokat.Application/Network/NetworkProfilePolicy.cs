namespace Rokat.Application.Network;

/// <summary>Validates the binary framing shared by HTTP and storage before any profile mutation.</summary>
public static class NetworkProfilePolicy
{
    private const int RegistrationBytes = 128;
    private const int EnvelopeBytes = 219;
    private const int MaximumCopyBytes = 32 * 1024 * 1024;

    public static bool IsValid(NetworkWriteProfileRequest? request) =>
        request is { Locator.Length: 32, Proof.Length: 32 } && request.RequestId != Guid.Empty &&
        NetworkGeneration.Epoch(request.Generation) > 0 && request is
        {
            ExpectedRevision: >= 0,
            Payload: not { Length: 0 or > MaximumCopyBytes },
            DevicePublicKey: null or { Length: RegistrationBytes }
        } &&
        (request.Envelopes is not { } envelopes ||
         envelopes.All(entry => entry is { Envelope.Length: EnvelopeBytes } && entry.DeviceId != Guid.Empty) &&
         envelopes.DistinctBy(entry => entry.DeviceId).Count() == envelopes.Count);
}
