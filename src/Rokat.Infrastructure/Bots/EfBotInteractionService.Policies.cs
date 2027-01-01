using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Bots;

namespace Rokat.Infrastructure.Bots;

/// <summary>Applies stable command-key policies uniformly to every human interaction entry point.</summary>
public sealed partial class EfBotInteractionService
{
    private async Task<T?> ReadReceiptAsync<T>(Guid actorId, Guid requestId, string operation, string hash,
        CancellationToken ct,
        bool privateMutationHeld = false) where T : class
    {
        var receipt =
            await database.BotCommandReceipts.SingleOrDefaultAsync(
                x => x.ActorId == actorId && x.RequestId == requestId, ct);
        if (receipt is null) return null;
        if (receipt.Operation != operation || receipt.PayloadHash != hash)
            throw Error("Conflict", "RequestId was used for another operation or payload.");
        if (receipt.ExpiresAt <= clock.GetUtcNow())
            throw Error("BotReceiptExpired", "The receipt expired; read current state before retrying.");
        var response = JsonSerializer.Deserialize<T>(receipt.ResponseJson, Json);
        if (response is not BotMessageDto { Visibility: "Private" }) return response;

        if (!privateMutationHeld) await _privateMessages.Mutation.WaitAsync(ct);
        try
        {
            var retained = _privateMessages.Receipt(actorId, requestId, clock.GetUtcNow())
                           ?? throw Error("BotReceiptExpired", "The temporary result is no longer available.");
            return (T)(object)retained;
        }
        finally
        {
            if (!privateMutationHeld) _privateMessages.Mutation.Release();
        }
    }

    private void AddReceipt<T>(Guid actorId, Guid requestId, string operation, string hash, T response)
    {
        database.BotCommandReceipts.Add(new BotCommandReceipt(actorId, requestId, operation, hash,
            JsonSerializer.Serialize(response, Json), clock.GetUtcNow()));
    }
}
