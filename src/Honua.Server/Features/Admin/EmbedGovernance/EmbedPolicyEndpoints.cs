// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.EmbedGovernance;
using Honua.Core.Features.EmbedGovernance.Abstractions;
using Honua.Core.Features.EmbedGovernance.Domain;
using Honua.Server.Features.Admin.EmbedGovernance.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin.EmbedGovernance;

// Embed policy and analytics authenticate with the embed key, and this server is the authority for origin, scope, and rate limit.
internal static partial class EmbedPolicyEndpoints
{
    internal sealed class EmbedPolicyEndpointsLog;

    private const string EmbedKeyHeader = "X-Honua-Embed-Key";

    // One analytics POST must not be able to flush the shared buffer.
    private const int MaxAnalyticsEventsPerRequest = 100;

    private static readonly TimeSpan AnalyticsClockSkew = TimeSpan.FromMinutes(5);

    public static void MapEmbedPolicyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/embed")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Embed Governance")
            .AllowAnonymous()
            // Embed widgets load on arbitrary ISV origins, so the browser CORS preflight
            // must be permitted from any origin; the per-embed-key origin allow-list is the
            // authoritative gate enforced inside the handlers. Without this dedicated policy
            // the global ProductionCors rejects the preflight before the handler runs.
            .RequireCors(CorsConfiguration.EmbedPolicy)
            // NoCache is required: the policy response is a function of the
            // embed key in X-Honua-Embed-Key (or ?key=) and of the request Origin, not
            // of the request URL, and every request must re-run the origin check, the
            // rate accounting and the key revocation check inside the handler. The
            // shared output cache keys on URL + tenant + license only, so the response
            // must not be stored.
            .CacheOutput(static policy => policy.NoCache());

        group.MapGet("/policy", HandlePolicy)
            .WithDisplayName("Fetch Embed Policy")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        group.MapPost("/analytics", HandleAnalytics)
            .WithDisplayName("Ingest Embed Analytics")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }));
    }

    private static async Task<Results<Ok<EmbedPolicyResponse>, UnauthorizedHttpResult, JsonHttpResult<ApiResponse<object>>>>
        HandlePolicy(
            [FromServices] IEmbedKeyStore store,
            [FromServices] IEmbedAnalyticsStore analytics,
            [FromServices] IAuditLog auditLog,
            [FromServices] ILogger<EmbedPolicyEndpointsLog> logger,
            [FromQuery] string? serviceId,
            [FromQuery] string? contentId,
            [FromQuery] string? tenantId,
            HttpContext context)
    {
        var validation = await ResolveKeyAsync(store, context);
        if (validation is null)
        {
            return TypedResults.Unauthorized();
        }

        var key = validation.Record;
        var origin = context.Request.Headers.Origin.ToString();
        var now = DateTimeOffset.UtcNow;
        var accessRequest = new EmbedPolicyRequest
        {
            Origin = origin,
            ServiceId = serviceId,
            ContentId = contentId,
            TenantId = tenantId,
        };
        var preDecision = EmbedPolicyEvaluator.EvaluateKeyAndOrigin(key, accessRequest, now);
        if (!preDecision.Allowed)
        {
            return RejectBeforeQuota(logger, key.Id, preDecision);
        }

        var consumed = await store.RecordRequestAsync(key.Id, key.Scope.RateLimitWindow, context.RequestAborted);
        var request = accessRequest with { RequestsConsumedInWindow = consumed };

        var decision = EmbedPolicyEvaluator.Evaluate(key, request, now);
        if (!decision.Allowed)
        {
            LogPolicyDenied(logger, key.Id, decision.Reason);
            await IngestDenialAsync(analytics, key, request, decision, context.RequestAborted);
            await EmitDenialAuditAsync(auditLog, context, key.Id, decision);

            var failure = ApiResponse<object>.Failure($"embed policy denied: {decision.Reason}");
            return TypedResults.Json(
                failure,
                EmbedGovernanceJsonContext.Default.ApiResponseObject,
                statusCode: StatusCodes.Status403Forbidden);
        }

        // Authoritative server-side CORS echo for the approved origin.
        if (!string.IsNullOrWhiteSpace(origin))
        {
            context.Response.Headers["Access-Control-Allow-Origin"] = origin;
            context.Response.Headers.Append("Vary", "Origin");
        }

        var policy = EmbedPolicyEvaluator.BuildPolicy(key);
        return TypedResults.Ok(ToResponse(policy));
    }

    private static async Task<Results<Ok<ApiResponse<EmbedAnalyticsIngestResponse>>, UnauthorizedHttpResult, BadRequest<ApiResponse<object>>, JsonHttpResult<ApiResponse<object>>>>
        HandleAnalytics(
            IngestEmbedAnalyticsRequest request,
            [FromServices] IEmbedKeyStore store,
            [FromServices] IEmbedAnalyticsStore analytics,
            [FromServices] IAuditLog auditLog,
            [FromServices] ILogger<EmbedPolicyEndpointsLog> logger,
            HttpContext context)
    {
        var validation = await ResolveKeyAsync(store, context);
        if (validation is null)
        {
            return TypedResults.Unauthorized();
        }

        var key = validation.Record;
        var origin = context.Request.Headers.Origin.ToString();
        var now = DateTimeOffset.UtcNow;
        var analyticsContext = new AnalyticsRequestContext
        {
            Analytics = analytics,
            AuditLog = auditLog,
            Logger = logger,
            HttpContext = context,
            Key = key,
            Origin = origin,
            Now = now,
        };
        var preDecision = EmbedPolicyEvaluator.EvaluateKeyAndOrigin(
            key,
            new EmbedPolicyRequest { Origin = origin },
            now);
        if (!preDecision.Allowed)
        {
            return RejectBeforeQuota(logger, key.Id, preDecision);
        }

        var consumed = await store.RecordRequestAsync(key.Id, key.Scope.RateLimitWindow, context.RequestAborted);
        var accessRequest = new EmbedPolicyRequest { Origin = origin, RequestsConsumedInWindow = consumed };
        var decision = EmbedPolicyEvaluator.EvaluateRequestAccess(key, accessRequest, now);
        if (!decision.Allowed)
        {
            return await DenyPolicyAsync(analyticsContext, new EmbedPolicyRequest { Origin = origin }, decision);
        }

        if (request?.Events is null || request.Events.Count == 0)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("at least one analytics event is required"));
        }

        if (request.Events.Count > MaxAnalyticsEventsPerRequest)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(
                $"analytics batch exceeds the maximum of {MaxAnalyticsEventsPerRequest} events"));
        }

        var (mapped, batchError) = await ValidateAnalyticsBatchAsync(request.Events, analyticsContext);
        if (batchError is not null)
        {
            return batchError;
        }

        await analytics.IngestBatchAsync(mapped!, context.RequestAborted);

        var response = new EmbedAnalyticsIngestResponse { Accepted = mapped!.Count };
        return TypedResults.Ok(ApiResponse<EmbedAnalyticsIngestResponse>.CreateSuccess(response));
    }

    private sealed class AnalyticsRequestContext
    {
        public required IEmbedAnalyticsStore Analytics { get; init; }
        public required IAuditLog AuditLog { get; init; }
        public required ILogger<EmbedPolicyEndpointsLog> Logger { get; init; }
        public required HttpContext HttpContext { get; init; }
        public required EmbedKeyRecord Key { get; init; }
        public required string Origin { get; init; }
        public required DateTimeOffset Now { get; init; }
    }

    private static async Task<(List<EmbedAnalyticsEvent>? Events, Results<Ok<ApiResponse<EmbedAnalyticsIngestResponse>>, UnauthorizedHttpResult, BadRequest<ApiResponse<object>>, JsonHttpResult<ApiResponse<object>>>? Error)>
        ValidateAnalyticsBatchAsync(
            IReadOnlyList<EmbedAnalyticsEventDto> events,
            AnalyticsRequestContext ctx)
    {
        // Validate the ENTIRE batch before persisting anything. Persisting per-event while
        // a later event can still reject with 400/403 double-counts the earlier events when the
        // client retries the whole batch; the ingest must be all-or-nothing.
        var mapped = new List<EmbedAnalyticsEvent>(events.Count);
        foreach (var dto in events)
        {
            var (analyticsEvent, error) = await ValidateAnalyticsEventAsync(dto, ctx);
            if (error is not null)
            {
                return (null, error);
            }

            mapped.Add(analyticsEvent!);
        }

        return (mapped, null);
    }

    private static async Task<(EmbedAnalyticsEvent? Event, Results<Ok<ApiResponse<EmbedAnalyticsIngestResponse>>, UnauthorizedHttpResult, BadRequest<ApiResponse<object>>, JsonHttpResult<ApiResponse<object>>>? Error)>
        ValidateAnalyticsEventAsync(EmbedAnalyticsEventDto dto, AnalyticsRequestContext ctx)
    {
        if (!TryMapEvent(dto, ctx.Key, ctx.Origin, ctx.Now, out var analyticsEvent, out var mapError))
        {
            return (null, TypedResults.BadRequest(ApiResponse<object>.Failure(mapError)));
        }

        var result = EmbedAnalyticsValidator.Validate(analyticsEvent);
        if (!result.IsValid)
        {
            return (null, TypedResults.BadRequest(ApiResponse<object>.Failure(result.Error ?? "invalid analytics event")));
        }

        var scopeRequest = new EmbedPolicyRequest
        {
            Origin = ctx.Origin,
            ServiceId = analyticsEvent.ServiceId,
            ContentId = analyticsEvent.LayerId,
            TenantId = dto.TenantId,
        };
        var scopeDecision = EmbedPolicyEvaluator.EvaluateEventScope(ctx.Key, scopeRequest);
        if (!scopeDecision.Allowed)
        {
            return (null, await DenyPolicyAsync(ctx, scopeRequest, scopeDecision));
        }

        return (analyticsEvent, null);
    }

    private static JsonHttpResult<ApiResponse<object>> RejectBeforeQuota(
        ILogger logger,
        Guid keyId,
        EmbedPolicyDecision decision)
    {
        LogPolicyDenied(logger, keyId, decision.Reason);
        var failure = ApiResponse<object>.Failure($"embed policy denied: {decision.Reason}");
        return TypedResults.Json(
            failure,
            EmbedGovernanceJsonContext.Default.ApiResponseObject,
            statusCode: StatusCodes.Status403Forbidden);
    }

    private static async Task<JsonHttpResult<ApiResponse<object>>> DenyPolicyAsync(
        AnalyticsRequestContext ctx,
        EmbedPolicyRequest request,
        EmbedPolicyDecision decision)
    {
        LogPolicyDenied(ctx.Logger, ctx.Key.Id, decision.Reason);
        await IngestDenialAsync(ctx.Analytics, ctx.Key, request, decision, ctx.HttpContext.RequestAborted);
        await EmitDenialAuditAsync(ctx.AuditLog, ctx.HttpContext, ctx.Key.Id, decision);

        var failure = ApiResponse<object>.Failure($"embed policy denied: {decision.Reason}");
        return TypedResults.Json(
            failure,
            EmbedGovernanceJsonContext.Default.ApiResponseObject,
            statusCode: StatusCodes.Status403Forbidden);
    }

    private static async Task<EmbedKeyValidationResult?> ResolveKeyAsync(IEmbedKeyStore store, HttpContext context)
    {
        var keyMaterial = ExtractKeyMaterial(context);
        if (string.IsNullOrWhiteSpace(keyMaterial))
        {
            return null;
        }

        return await store.ValidateAsync(keyMaterial, context.RequestAborted);
    }

    private static string? ExtractKeyMaterial(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue(EmbedKeyHeader, out var header))
        {
            var value = header.ToString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        var query = context.Request.Query["key"].ToString();
        return string.IsNullOrWhiteSpace(query) ? null : query.Trim();
    }

    private static bool TryMapEvent(
        EmbedAnalyticsEventDto dto,
        EmbedKeyRecord key,
        string? requestOrigin,
        DateTimeOffset now,
        out EmbedAnalyticsEvent analyticsEvent,
        out string error)
    {
        analyticsEvent = null!;
        error = string.Empty;

        if (dto is null)
        {
            error = "analytics event is required";
            return false;
        }

        // Check the original fields before trusted scope replaces client identity hints
        // or enum parsing can echo an invalid value in a validation response.
        if (EmbedKeyMaterial.LooksLikeRawKey(dto.EventType)
            || EmbedKeyMaterial.LooksLikeRawKey(dto.IntegrationId)
            || EmbedKeyMaterial.LooksLikeRawKey(dto.TenantId)
            || EmbedKeyMaterial.LooksLikeRawKey(dto.Origin)
            || EmbedKeyMaterial.LooksLikeRawKey(dto.ServiceId)
            || EmbedKeyMaterial.LooksLikeRawKey(dto.LayerId)
            || EmbedKeyMaterial.LooksLikeRawKey(dto.DenyReason))
        {
            error = "analytics event contains raw embed key material; analytics events must be redacted";
            return false;
        }

        if (!Enum.TryParse<EmbedAnalyticsEventType>(dto.EventType, ignoreCase: true, out var eventType)
            || !Enum.IsDefined(eventType))
        {
            error = $"unknown eventType '{dto.EventType}'";
            return false;
        }

        EmbedPolicyDenyReason? denyReason = null;
        if (!string.IsNullOrWhiteSpace(dto.DenyReason))
        {
            if (!Enum.TryParse<EmbedPolicyDenyReason>(dto.DenyReason, ignoreCase: true, out var parsedReason)
                || !Enum.IsDefined(parsedReason))
            {
                error = $"unknown denyReason '{dto.DenyReason}'";
                return false;
            }

            denyReason = parsedReason;
        }

        analyticsEvent = new EmbedAnalyticsEvent
        {
            EventType = eventType,
            KeyId = key.Id,
            // The body cannot choose another integration or tenant, or backdate the event.
            IntegrationId = key.Scope.IntegrationId,
            TenantId = key.Scope.TenantId,
            Origin = EmbedPolicyEvaluator.NormalizeOrigin(requestOrigin),
            ServiceId = string.IsNullOrWhiteSpace(dto.ServiceId) ? null : dto.ServiceId.Trim(),
            LayerId = string.IsNullOrWhiteSpace(dto.LayerId) ? null : dto.LayerId.Trim(),
            DenyReason = denyReason,
            OccurredAt = ClampOccurredAt(dto.OccurredAt, now),
        };

        return true;
    }

    private static DateTimeOffset ClampOccurredAt(DateTimeOffset? occurredAt, DateTimeOffset now)
    {
        var value = occurredAt ?? now;
        var earliest = now - AnalyticsClockSkew;
        var latest = now + AnalyticsClockSkew;
        if (value < earliest)
        {
            return earliest;
        }

        if (value > latest)
        {
            return latest;
        }

        return value;
    }

    private static Task IngestDenialAsync(
        IEmbedAnalyticsStore analytics,
        EmbedKeyRecord key,
        EmbedPolicyRequest request,
        EmbedPolicyDecision decision,
        CancellationToken cancellationToken)
    {
        var analyticsEvent = new EmbedAnalyticsEvent
        {
            EventType = EmbedAnalyticsEventType.PolicyDenial,
            KeyId = key.Id,
            IntegrationId = key.Scope.IntegrationId,
            TenantId = key.Scope.TenantId,
            Origin = EmbedPolicyEvaluator.NormalizeOrigin(request.Origin),
            ServiceId = string.IsNullOrWhiteSpace(request.ServiceId) ? null : request.ServiceId.Trim(),
            LayerId = string.IsNullOrWhiteSpace(request.ContentId) ? null : request.ContentId.Trim(),
            DenyReason = decision.Reason,
            OccurredAt = DateTimeOffset.UtcNow,
        };

        return analytics.IngestAsync(analyticsEvent, cancellationToken);
    }

    private static Task<string?> EmitDenialAuditAsync(
        IAuditLog auditLog,
        HttpContext context,
        Guid keyId,
        EmbedPolicyDecision decision)
    {
        var auditEvent = new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.Authorization,
            Actor = $"embed-key:{keyId}",
            ActorType = AuditActorType.ApiKey,
            ResourceType = "embed_policy",
            ResourceId = keyId.ToString(),
            Action = "embed_policy.deny",
            Outcome = AuditOutcome.Denied,
            CorrelationId = context.TraceIdentifier,
            Details = decision.Reason.ToString(),
        };

        return auditLog.RecordAsync(auditEvent, CancellationToken.None);
    }

    private static EmbedPolicyResponse ToResponse(EmbedPolicy policy) => new()
    {
        IntegrationId = policy.IntegrationId,
        TenantId = policy.TenantId,
        Edition = policy.Edition,
        AllowedOrigins = policy.AllowedOrigins,
        AllowedServices = policy.AllowedServices,
        AllowedContentIds = policy.AllowedContentIds,
        Capabilities = policy.Capabilities,
        RateLimit = new EmbedRateLimitResponse
        {
            RequestsPerWindow = policy.RateLimit.RequestsPerWindow,
            WindowSeconds = policy.RateLimit.WindowSeconds,
        },
    };

    [LoggerMessage(EventId = 4610, Level = LogLevel.Information,
        Message = "Denied embed policy for key {EmbedKeyId}: {Reason}")]
    private static partial void LogPolicyDenied(ILogger logger, Guid embedKeyId, EmbedPolicyDenyReason reason);
}
