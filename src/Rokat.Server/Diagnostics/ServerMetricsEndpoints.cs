using System.Text.Json;
using Rokat.Application.Diagnostics;
using Rokat.Application.Security;
using Rokat.Server.Security;

namespace Rokat.Server.Diagnostics;

/// <summary>Exposes separately authorized current diagnostics, bounded history and paged JSON downloads.</summary>
public static class ServerMetricsEndpoints
{
    public static void MapServerMetricsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.AdminMetricsCurrentPath, CurrentAsync)
            .WithMetadata(new AdministrationEndpointAccess("diagnostics"));
        endpoints.MapPut(ProtocolConstants.AdminMetricsCollectionPath, UpdateCollectionAsync)
            .WithMetadata(new AdministrationEndpointAccess("diagnostics"));
        endpoints.MapGet(ProtocolConstants.AdminMetricsHistoryPath, HistoryAsync)
            .WithMetadata(new AdministrationEndpointAccess("diagnostics"));
        endpoints.MapGet(ProtocolConstants.AdminMetricsExportPath, ExportAsync)
            .WithMetadata(new AdministrationEndpointAccess("diagnostics"));
    }

    private static async Task<IResult> CurrentAsync(HttpContext context, ServerMetricsService service,
        ServerMetricsOptions options, ServerMetricsCollectionControl collection, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var snapshot = await service.ReadLatestForAdministratorAsync(Token(context), cancellationToken);
        return Results.Ok(new ServerMetricsCurrentResponse(snapshot is null ? null : ToContract(snapshot),
            options.CollectionIntervalSeconds, options.RetentionDays, options.MediaInventoryIntervalSeconds,
            options.MediaInventoryDeadlineSeconds, collection.Enabled));
    }

    private static async Task<IResult> UpdateCollectionAsync(HttpContext context,
        UpdateServerMetricsCollectionRequest request, ServerMetricsCollectionService collectionService,
        ServerMetricsService service, ServerMetricsOptions options, ServerMetricsCollectionControl collection,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        await collectionService.UpdateAsync(Token(context), request, cancellationToken);
        return await CurrentAsync(context, service, options, collection, cancellationToken);
    }

    private static async Task<IResult> HistoryAsync(HttpContext context, ServerMetricsService service,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var page = await ReadPageAsync(context, service, cancellationToken);
        return Results.Ok(ToContract(page));
    }

    private static async Task<IResult> ExportAsync(HttpContext context, ServerMetricsService service,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var page = await ReadPageAsync(context, service, cancellationToken);
        return Results.File(JsonSerializer.SerializeToUtf8Bytes(ToContract(page), JsonSerializerOptions.Web),
            "application/json", "rokat-metrics.json");
    }

    private static Task<ServerMetricsPage> ReadPageAsync(HttpContext context, ServerMetricsService service,
        CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        var after = Parse(query, "after", 0);
        var limit = Parse(query, "limit", 360);
        if (limit is < 1 or > ServerMetricsOptions.MaximumPageSize)
            throw new ArgumentException("The history page size is invalid.");
        var processId = ParseProcessId(query);
        return service.ReadPageForAdministratorAsync(Token(context), after, (int)limit, processId, cancellationToken);
    }

    private static Guid? ParseProcessId(IQueryCollection query)
    {
        if (!query.TryGetValue("processInstanceId", out var value)) return null;
        return value.Count == 1 && Guid.TryParseExact(value[0], "D", out var parsed)
            ? parsed
            : throw new ArgumentException("The process cursor is invalid.");
    }

    private static long Parse(IQueryCollection query, string name, long fallback)
    {
        if (!query.TryGetValue(name, out var value)) return fallback;
        if (value.Count != 1 || !long.TryParse(value[0], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            throw new ArgumentException("The history cursor or page size is invalid.");
        return parsed;
    }

    private static string Token(HttpContext context)
    {
        return AccessCredentials.BearerToken(context.Request)
               ?? throw new ConnectionSecurityException(
                   "Administrator authentication is required.",
                   ApiErrorCodes.Forbidden);
    }

    private static ServerMetricsPageResponse ToContract(ServerMetricsPage page)
    {
        return new ServerMetricsPageResponse((ServerMetricsSnapshotDto[])[.. page.Samples.Select(ToContract)], page.NextSequence, page.HasMore,
            page.ProcessInstanceId,
            page.ResetRequired);
    }

    private static ServerMetricsSnapshotDto ToContract(ServerMetricsSnapshot snapshot)
    {
        return new ServerMetricsSnapshotDto(snapshot.Sequence,
            snapshot.InstanceId, snapshot.ProcessInstanceId, snapshot.CollectedAt, snapshot.WindowSeconds,
            (MetricReadingDto[])[.. snapshot.Metrics.Select(reading => new MetricReadingDto(reading.Name, reading.Source, reading.Unit,
                reading.Value, reading.ObservedAt, reading.Availability switch
                {
                    MetricAvailability.Available => "available",
                    MetricAvailability.NotAvailable => "notAvailable",
                    MetricAvailability.Failed => "failed",
                    MetricAvailability.WarmingUp => "warmingUp",
                    _ => "notAvailable"
                }))]);
    }
}
