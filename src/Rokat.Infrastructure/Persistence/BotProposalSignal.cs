namespace Rokat.Infrastructure.Persistence;

/// <summary>Coalesces committed changes to pending bot consent requests.</summary>
public sealed class BotProposalSignal
{
    private readonly Rokat.Application.Bots.BotUpdateSignal _signal = new();
    public long Revision => _signal.Revision;
    public void Notify() => _signal.Notify();
    public Task WaitAsync(long revision, CancellationToken ct) => _signal.WaitAsync(revision, ct);
}
