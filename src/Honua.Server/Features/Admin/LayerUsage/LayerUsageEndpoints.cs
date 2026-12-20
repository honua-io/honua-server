// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin.LayerUsage;

internal static class LayerUsageEndpoints
{
    private const string JsonLinesContentType = "application/x-ndjson";

    public static void MapLayerUsageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/usage/layers")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Observability", "Usage")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthorization();

        group.MapGet("", HandleRollup)
            .WithDisplayName("Get Sampled Layer Usage Rollup")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapGet("/export", HandleExport)
            .WithDisplayName("Export Sampled Layer Usage Log")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));
    }

    internal static IResult HandleRollup(
        HttpRequest request,
        [FromServices] ILayerUsageStore store)
    {
        var parsed = ParseSince(request.Query);
        if (!parsed.IsValid)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest, ProblemDetailsHelpers.GetTitle(400), parsed.Error!);
        }

        var rollup = store.GetRollup(parsed.Since);
        return Results.Json(rollup, LayerUsageJsonContext.Default.LayerUsageRollupResponse);
    }

    internal static async Task<IResult> HandleExport(
        HttpContext context,
        [FromServices] ILayerUsageStore store,
        CancellationToken cancellationToken)
    {
        var parsed = ParseSince(context.Request.Query);
        if (!parsed.IsValid)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest, ProblemDetailsHelpers.GetTitle(400), parsed.Error!);
        }

        context.Response.ContentType = JsonLinesContentType;
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";

        await using var writer = new StreamWriter(
            context.Response.Body,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            leaveOpen: true);
        foreach (var record in store.ListSince(parsed.Since))
        {
            var line = JsonSerializer.Serialize(record, LayerUsageJsonContext.Default.LayerUsageRecord);
            await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        return Results.Empty;
    }

    private readonly record struct SinceParseResult(bool IsValid, DateTimeOffset? Since, string? Error);

    private static SinceParseResult ParseSince(IQueryCollection query)
    {
        if (!query.TryGetValue("since", out var values) || string.IsNullOrWhiteSpace(values.ToString()))
        {
            return new SinceParseResult(true, null, null);
        }

        if (!DateTimeOffset.TryParse(
                values.ToString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return new SinceParseResult(false, null, "The 'since' query parameter must be a valid ISO-8601 timestamp.");
        }

        return new SinceParseResult(true, parsed, null);
    }
}
