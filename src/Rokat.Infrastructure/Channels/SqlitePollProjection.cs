using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Projects poll answers, the current ballot and visible aggregate results in batches.</summary>
internal sealed class SqlitePollProjection(RokatDbContext database, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<Dictionary<Guid, PollDto>> ProjectAsync(Guid[] ids, Guid userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Plain-text projections have no polls; avoid a serialized provider round trip for WHERE FALSE.
        if (ids.Length == 0) return [];
        var polls = await database.MessagePolls.AsNoTracking().Where(x => Enumerable.Contains(ids, x.MessageId))
            .ToArrayAsync(cancellationToken);
        if (polls.Length == 0) return [];
        var options = await database.PollOptions.AsNoTracking().Where(x => Enumerable.Contains(ids, x.MessageId))
            .OrderBy(x => x.Position).ToArrayAsync(cancellationToken);
        var ballots = await database.PollBallots.AsNoTracking()
            .Where(x => Enumerable.Contains(ids, x.MessageId) && x.UserId == userId)
            .ToDictionaryAsync(x => x.MessageId, cancellationToken);
        var mine = await database.PollSelections.AsNoTracking()
            .Where(x => Enumerable.Contains(ids, x.MessageId) && x.UserId == userId).ToArrayAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        var visibleIds = polls
            .Where(x => x.CanViewResults(ballots.GetValueOrDefault(x.MessageId)?.HasVote == true, now))
            .Select(x => x.MessageId).ToArray();
        var totals = visibleIds.Length == 0
            ? []
            : await database.PollBallots.AsNoTracking()
                .Where(x => Enumerable.Contains(visibleIds, x.MessageId) && x.HasVote)
                .GroupBy(x => x.MessageId).Select(x => new { Id = x.Key, Count = x.Count() })
                .ToArrayAsync(cancellationToken);
        var counts = visibleIds.Length == 0
            ? []
            : await database.PollSelections.AsNoTracking().Where(x => Enumerable.Contains(visibleIds, x.MessageId))
                .GroupBy(x => x.OptionId).Select(x => new { Id = x.Key, Count = x.Count() })
                .ToArrayAsync(cancellationToken);
        var visible = visibleIds.ToHashSet();
        var totalsByMessage = totals.ToDictionary(x => x.Id, x => x.Count);
        var countsByOption = counts.ToDictionary(x => x.Id, x => x.Count);
        var optionsByMessage = options.ToLookup(x => x.MessageId);
        var selectionsByMessage = mine.ToLookup(x => x.MessageId, x => x.OptionId);
        return polls.ToDictionary(poll => poll.MessageId, poll =>
        {
            var canViewResults = visible.Contains(poll.MessageId);
            var total = totalsByMessage.GetValueOrDefault(poll.MessageId);
            var closed = poll.ClosedAt ?? (poll.ClosesAt <= now ? poll.ClosesAt : null);
            var answers = optionsByMessage[poll.MessageId].Select(x =>
            {
                var count = countsByOption.GetValueOrDefault(x.Id);
                return new PollOptionDto(x.Id, x.Text, x.Position, canViewResults ? count : null,
                    canViewResults ? total == 0 ? 0 : Math.Round(count * 100d / total, 1) : null);
            }).ToArray();
            return new PollDto(poll.MessageId, poll.Question, answers, poll.AllowsMultipleAnswers, poll.IsAnonymous,
                poll.AllowsVoteChange, poll.AllowsVoteWithdrawal, (PollResultsVisibility)poll.ResultsVisibility,
                poll.ClosesAt,
                closed,
                poll.CloseReason.HasValue ? (PollCloseReason)poll.CloseReason.Value :
                closed.HasValue ? PollCloseReason.Deadline : null,
                poll.ClosedByUserId, poll.Version, ballots.GetValueOrDefault(poll.MessageId)?.Version ?? 0,
                (Guid[])[.. selectionsByMessage[poll.MessageId]], canViewResults,
                canViewResults ? total : null, now);
        });
    }
}
