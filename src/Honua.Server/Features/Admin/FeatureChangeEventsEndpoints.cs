// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Streaming;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static class FeatureChangeEventsEndpoints
{
    private const string NoReadableLayerMessage =
        "Replaying feature changes requires full administrator access, or read access to at least one layer whose read rules can be applied to recorded changes.";

    public static void MapFeatureChangeEventsEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v{version:apiVersion}/admin/feature-events")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Feature Events")
            .WithDescription("Feature change event replay endpoints")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        _ = group.Map("/replay", HandleReplay)
            .WithName("ReplayFeatureEvents")
            .WithSummary("Replay feature-change events")
            .WithDescription("Replays feature-change events by cursor and/or time window for downstream recovery. A full administrator receives every change; any other key receives the changes its read grants cover")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]));
    }

    private static async Task<IResult> HandleReplay(
        HttpContext context,
        [FromServices] IFeatureChangeEventStore store,
        long? cursor = null,
        DateTimeOffset? from = null,
        DateTimeOffset? to = null,
        int limit = 200)
    {
        if (DescribeInvalidWindow(limit, from, to) is { } invalid)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                invalid);
        }

        var query = new FeatureChangeEventQuery(cursor, from, to, limit + 1);
        if (!AdminDataReadAuthority.CoversEveryLayer(context))
        {
            return await ReplayReadableLayersAsync(context, store, query).ConfigureAwait(false);
        }

        var recorded = await store.QueryAsync(query, context.RequestAborted).ConfigureAwait(false);
        return Page([.. recorded.Take(limit)], recorded, query);
    }

    private static async Task<IResult> ReplayReadableLayersAsync(
        HttpContext context, IFeatureChangeEventStore store, FeatureChangeEventQuery query)
    {
        var access = await FeatureChangeReadAccess.ResolveAsync(context, context.RequestAborted).ConfigureAwait(false);
        IReadOnlyList<FeatureChangeEvent> recorded = access.LayerIds.Count == 0
            ? []
            : await store.QueryAsync(query with { LayerIds = access.LayerIds }, context.RequestAborted).ConfigureAwait(false);
        var readable = await access.ProjectAsync([.. recorded.Take(query.Limit - 1)], context.RequestAborted).ConfigureAwait(false);
        return readable.Length > 0 || await access.HasLayerWithApplicableRulesAsync(context.RequestAborted).ConfigureAwait(false)
            ? Page(readable, recorded, query)
            : ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status403Forbidden, NoReadableLayerMessage);
    }

    // The query reads one change past the page. The cursor follows the changes read for the page, so a page can
    // carry fewer changes than the limit and still have more.
    private static IResult Page(
        FeatureChangeEvent[] changes, IReadOnlyList<FeatureChangeEvent> recorded, FeatureChangeEventQuery query)
    {
        var limit = query.Limit - 1;
        return Results.Json(
            new FeatureEventReplayResponse
            {
                Events = changes,
                NextCursor = recorded.Count > 0 ? recorded[Math.Min(limit, recorded.Count) - 1].Cursor : query.Cursor,
                HasMore = recorded.Count > limit,
            },
            FeatureEventReplayJsonContext.Default.FeatureEventReplayResponse);
    }

    private static string? DescribeInvalidWindow(int limit, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (limit is <= 0 or > 1_000)
        {
            return "Query parameter 'limit' must be between 1 and 1000.";
        }

        return from > to ? "Query parameter 'from' must be earlier than or equal to 'to'." : null;
    }
}

internal sealed record FeatureEventReplayResponse
{
    public required FeatureChangeEvent[] Events { get; init; }
    public long? NextCursor { get; init; }
    public required bool HasMore { get; init; }
}

[System.Text.Json.Serialization.JsonSourceGenerationOptions(System.Text.Json.JsonSerializerDefaults.General)]
[System.Text.Json.Serialization.JsonSerializable(typeof(FeatureEventReplayResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(FeatureChangeEvent))]
[System.Text.Json.Serialization.JsonSerializable(typeof(FeatureChangeEvent[]))]
// Changed attributes read from the PostgreSQL change log are JSON values.
[System.Text.Json.Serialization.JsonSerializable(typeof(System.Text.Json.JsonElement))]
internal sealed partial class FeatureEventReplayJsonContext : System.Text.Json.Serialization.JsonSerializerContext
{
}
