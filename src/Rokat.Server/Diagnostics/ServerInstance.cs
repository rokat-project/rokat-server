using Serilog.Core;
using Serilog.Events;

namespace Rokat.Server.Diagnostics;

/// <summary>Holds the generated identity of the running server for structured log enrichment.</summary>
public sealed class ServerInstance : ILogEventEnricher
{
    public Guid? Id { get; private set; }

    public void Initialize(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("The server instance id cannot be empty.", nameof(id));
        if (Id is { } current && current != id)
            throw new InvalidOperationException("The server instance id has already been initialized.");
        Id = id;
    }

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("InstanceId", Id));
    }
}
