// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Serialization;
using Honua.Core.Features.Raster.Admission;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Rendering;

internal static class RasterAdmissionHttpResults
{
    internal const string ProblemMediaType = "application/problem+json";
    private const string BudgetExceededProblemType = "https://honua.io/problems/raster-budget-exceeded";
    private const string ConcurrencyExceededProblemType = "https://honua.io/problems/raster-concurrency-exceeded";

    internal static (RasterAdmissionDecision? Lease, IResult? Error) TryAdmit(
        HttpContext context,
        RasterWorkEstimate estimate)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(estimate);

        var policy = context.RequestServices.GetService<IRasterAdmissionPolicy>();
        if (policy is null)
        {
            return (null, null);
        }

        var enriched = EnrichFromHttpContext(context, estimate);
        var decision = policy.Admit(enriched);
        if (decision.IsAdmitted)
        {
            return (decision, null);
        }

        return (null, ToHttpResult(context, decision));
    }

    internal static IResult ToHttpResult(HttpContext context, RasterAdmissionDecision decision)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(decision);

        if (decision.RetryAfterSeconds is { } retryAfter)
        {
            context.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
        }

        if (decision.Surface == RasterSurface.ImageServer)
        {
            return ToGeoServicesResult(context, decision);
        }

        return ToProblemDetailsResult(context, decision);
    }

    internal static RasterWorkEstimate EnrichFromHttpContext(HttpContext context, RasterWorkEstimate estimate)
    {
        var tenantId = estimate.TenantId ?? TenantScopeHelpers.ResolveRequestTenantId(context);
        var asyncRequested = estimate.AsyncRequested || IsAsyncOptIn(context);
        if (tenantId == estimate.TenantId && asyncRequested == estimate.AsyncRequested)
        {
            return estimate;
        }

        return estimate with
        {
            TenantId = tenantId,
            AsyncRequested = asyncRequested
        };
    }

    private static bool IsAsyncOptIn(HttpContext context)
        => context.Request.Query.TryGetValue("async", out var raw)
            && string.Equals(raw.ToString(), "true", StringComparison.OrdinalIgnoreCase);

    private static IResult ToGeoServicesResult(HttpContext context, RasterAdmissionDecision decision)
    {
        var details = BuildActionableDetails(decision);
        if (decision.Outcome == RasterAdmissionOutcome.ConcurrencyLimited)
        {
            return StandardErrorHelpers.CreateTooManyRequests(
                context,
                decision.Reason ?? "Raster concurrency limit reached.",
                decision.RetryAfterSeconds,
                details);
        }

        return StandardErrorHelpers.CreatePayloadTooLarge(
            context,
            decision.Reason ?? "Raster request exceeded synchronous budget.",
            details);
    }

    private static IResult ToProblemDetailsResult(HttpContext context, RasterAdmissionDecision decision)
    {
        var isConcurrency = decision.Outcome == RasterAdmissionOutcome.ConcurrencyLimited;
        var payload = new RasterAdmissionProblemResponse
        {
            Type = isConcurrency ? ConcurrencyExceededProblemType : BudgetExceededProblemType,
            Title = isConcurrency ? "Too Many Requests" : "Payload Too Large",
            Status = decision.StatusCode,
            Detail = decision.Reason ?? "Raster request exceeded synchronous budget.",
            Instance = context.Request.Path.Value,
            Code = isConcurrency ? "RASTER_CONCURRENCY_EXCEEDED" : "RASTER_BUDGET_EXCEEDED",
            Surface = FormatSurface(decision.Surface),
            Operation = decision.Operation,
            Dimension = decision.Breach?.Dimension,
            Requested = decision.Breach?.Requested,
            Limit = decision.Breach?.Limit,
            Retryable = isConcurrency,
            RetryAfterSeconds = decision.RetryAfterSeconds,
            Promotion = decision.Promotion is { } promotion
                ? new RasterPromotionPayload
                {
                    ProcessId = promotion.ProcessId,
                    SubmitUrl = promotion.SubmitUrl,
                    Guidance = promotion.Guidance
                }
                : null
        };

        return Results.Json(
            payload,
            RasterAdmissionJsonContext.Default.RasterAdmissionProblemResponse,
            contentType: ProblemMediaType,
            statusCode: decision.StatusCode);
    }

    private static List<string> BuildActionableDetails(RasterAdmissionDecision decision)
    {
        var details = new List<string>(3);
        if (decision.Breach is { } breach)
        {
            details.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"dimension={breach.Dimension}; requested={breach.Requested}; limit={breach.Limit}"));
        }

        if (decision.Promotion is { } promotion)
        {
            details.Add($"promotion={promotion.SubmitUrl}");
            details.Add(promotion.Guidance);
        }

        return details;
    }

    private static string FormatSurface(RasterSurface surface) => surface switch
    {
        RasterSurface.ImageServer => "imageserver",
        RasterSurface.Wms => "wms",
        RasterSurface.OgcCoverages => "ogc-coverages",
        RasterSurface.Wcs => "wcs",
        RasterSurface.Cog => "cog",
        RasterSurface.Zarr => "zarr",
        RasterSurface.Elevation => "elevation",
        _ => "raster"
    };
}

internal sealed class RasterAdmissionProblemResponse
{
    public required string Type { get; init; }

    public required string Title { get; init; }

    public required int Status { get; init; }

    public required string Detail { get; init; }

    public string? Instance { get; init; }

    public required string Code { get; init; }

    public required string Surface { get; init; }

    public required string Operation { get; init; }

    public string? Dimension { get; init; }

    public long? Requested { get; init; }

    public long? Limit { get; init; }

    public required bool Retryable { get; init; }

    public int? RetryAfterSeconds { get; init; }

    public RasterPromotionPayload? Promotion { get; init; }
}

internal sealed class RasterPromotionPayload
{
    public required string ProcessId { get; init; }

    public required string SubmitUrl { get; init; }

    public required string Guidance { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RasterAdmissionProblemResponse))]
[JsonSerializable(typeof(RasterPromotionPayload))]
internal sealed partial class RasterAdmissionJsonContext : JsonSerializerContext
{
}
