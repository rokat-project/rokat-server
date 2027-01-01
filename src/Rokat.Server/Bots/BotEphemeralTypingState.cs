namespace Rokat.Server.Bots;

/// <summary>Keeps a finite expiring typing snapshot for bot event subscribers without journaling human keystrokes.</summary>
public sealed class BotEphemeralTypingState(TimeProvider clock, Rokat.Application.Bots.BotUpdateSignal? updates = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid Channel, Guid User), TypingEvent> _values = [];

    public void Observe(TypingEvent value)
    {
        lock (_gate)
        {
            Prune();
            if (!value.IsTyping)
            {
                if (_values.Remove((value.ScopeId, value.UserId))) updates?.Notify();
                return;
            }

            if (_values.Count >= 4096 && !_values.ContainsKey((value.ScopeId, value.UserId))) return;
            _values[(value.ScopeId, value.UserId)] = value;
            updates?.Notify();
        }
    }

    public IReadOnlyList<TypingEvent> Read(Guid channelId)
    {
        lock (_gate)
        {
            Prune();
            return (TypingEvent[])[.. _values.Values.Where(x => x.ScopeId == channelId).OrderBy(x => x.UserId).Take(100)];
        }
    }

    public void Prune()
    {
        lock (_gate)
        {
            var previousCount = _values.Count;
            foreach (var entry in _values.Where(entry => entry.Value.ExpiresAt <= clock.GetUtcNow()))
                _values.Remove(entry.Key);
            if (_values.Count != previousCount) updates?.Notify();
        }
    }
}
