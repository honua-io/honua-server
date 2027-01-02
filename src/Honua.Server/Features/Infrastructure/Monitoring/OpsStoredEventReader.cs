// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Geoprocessing;

namespace Honua.Infrastructure.Monitoring;

internal sealed record OpsStoredEventFilter
{
    internal const int DefaultPageSize = 50;
    internal const int MaxPageSize = 200;

    public DateTimeOffset? From { get; init; }

    public DateTimeOffset? To { get; init; }

    public string? Kind { get; init; }

    public string? Cursor { get; init; }

    public int? PageSize { get; init; }
}

internal sealed class OpsStoredEventListResponse
{
    public required IReadOnlyList<OpsStoredEventResponse> Items { get; init; }

    public required bool HasMore { get; init; }

    public string? NextCursor { get; init; }

    public required int RetentionDays { get; init; }

    public required DateTimeOffset KeptSince { get; init; }

    // False when this server has no operations event queue, so an empty list does not mean that nothing happened.
    public required bool Collecting { get; init; }
}

internal sealed class OpsStoredEventResponse
{
    public required string Id { get; init; }

    public required string Kind { get; init; }

    public required string Source { get; init; }

    public required DateTimeOffset OccurredAt { get; init; }

    public required DateTimeOffset ReceivedAt { get; init; }

    public string? Alarm { get; init; }

    public string? Deployment { get; init; }

    public string? Resource { get; init; }

    public string? FindingId { get; init; }

    public string? FindingTitle { get; init; }
}

internal sealed class OpsStoredEventReader(IServiceProvider services, TimeProvider clock)
{
    public async Task<OpsStoredEventListResponse> ListAsync(OpsStoredEventFilter filter, CancellationToken cancellationToken)
    {
        var query = ToQuery(filter);
        var store = services.GetService<IOpsExternalEventStore>()
            ?? throw new GeoprocessingPreconditionFailedException(
                "Stored operations events need the PostgreSQL system database, which this server is not using.");
        var page = await store.ListStoredAsync(query, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var shown = page.Events.Count == 0 ? OpsShownFindings.None
            : await OpsShownFindings.ReadAsync(store, now, cancellationToken).ConfigureAwait(false);
        return new OpsStoredEventListResponse
        {
            Items = [.. page.Events.Select(stored => OpsStoredEventMapper.Map(stored, shown))],
            HasMore = page.Next is not null,
            NextCursor = page.Next?.Encode(),
            RetentionDays = OpsStoredEvent.RetentionDays,
            KeptSince = now.AddDays(-OpsStoredEvent.RetentionDays),
            Collecting = services.GetService<IOpsEventQueueClient>() is not null,
        };
    }

    private static OpsStoredEventQuery ToQuery(OpsStoredEventFilter filter)
    {
        if (filter.From > filter.To)
        {
            throw new GeoprocessingValidationException("from must not be later than to.");
        }

        if (filter.PageSize is < 1 or > OpsStoredEventFilter.MaxPageSize)
        {
            throw new GeoprocessingValidationException($"pageSize must be between 1 and {OpsStoredEventFilter.MaxPageSize}.");
        }

        return new OpsStoredEventQuery
        {
            From = filter.From,
            To = filter.To,
            Kind = string.IsNullOrWhiteSpace(filter.Kind) ? null : filter.Kind.Trim(),
            After = string.IsNullOrWhiteSpace(filter.Cursor) ? null : TimeOrderedCursor.Decode(filter.Cursor.Trim())
                ?? throw new GeoprocessingValidationException("cursor is not valid. Use nextCursor from an earlier answer."),
            PageSize = filter.PageSize ?? OpsStoredEventFilter.DefaultPageSize,
        };
    }
}

// Copies the listed fields only. The stored body can hold account numbers and other detail that no caller needs.
internal static partial class OpsStoredEventMapper
{
    private const int ArnPartsBeforeResource = 5;

    internal static OpsStoredEventResponse Map(OpsStoredEvent stored, OpsShownFindings shown)
    {
        using var document = JsonDocument.Parse(stored.Event.Body);
        var root = document.RootElement;
        var detail = root.GetProperty("detail");
        var source = OpsExternalEventMapper.Text(root, "source");
        var reported = OpsExternalEventMapper.Map(stored.Event.Body);
        var shownFinding = shown.For(stored.Event, reported);
        var title = (shownFinding ?? reported)?.Title;
        var resource = OpsExternalEventMapper.Resource(root, detail);
        return new OpsStoredEventResponse
        {
            Id = stored.Event.Id,
            Kind = OpsExternalEventMapper.Text(root, "detail-type"),
            Source = source,
            OccurredAt = stored.Event.OccurredAt,
            ReceivedAt = stored.ReceivedAt,
            Alarm = Name(OpsExternalEventMapper.Text(detail, "alarmName")),
            Deployment = Name(OpsExternalEventMapper.Text(detail, "deploymentId")),
            Resource = resource == source ? null : Name(resource),
            FindingId = shownFinding?.Id,
            FindingTitle = title is null ? null : Name(title),
        };
    }

    // The part of an AWS resource name after its account number, without any other account number in it.
    private static string? Name(string value)
    {
        if (value.Length == 0)
        {
            return null;
        }

        var parts = value.StartsWith("arn:", StringComparison.Ordinal) ? value.Split(':', ArnPartsBeforeResource + 1) : [value];
        return AccountNumber().Replace(parts[^1], "[account]");
    }

    [GeneratedRegex(@"(?<!\d)\d{12}(?!\d)")]
    private static partial Regex AccountNumber();
}
