using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Detaches tracked channel rows after bulk deletes that bypass EF change tracking.</summary>
internal static class ChannelEventTracking
{
    extension(RokatDbContext database)
    {
        internal void DetachRemovedEvents(HashSet<Guid> eventIds)
        {
            foreach (var entry in database.ChangeTracker.Entries<EventLog>()
                         .Where(x => eventIds.Contains(x.Entity.EventId)).ToArray())
                entry.State = EntityState.Detached;
            database.DetachRemovedOutboxEntries(eventIds);
        }

        internal void DetachRemovedOutboxEntries(HashSet<Guid> eventIds)
        {
            foreach (var entry in database.ChangeTracker.Entries<OutboxEntry>()
                         .Where(x => eventIds.Contains(x.Entity.EventId)).ToArray())
                entry.State = EntityState.Detached;
        }
    }
}
