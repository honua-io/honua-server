// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.EmbedGovernance;
using Honua.Core.Features.EmbedGovernance.Abstractions;
using Honua.Core.Features.EmbedGovernance.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.EmbedGovernance.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using System.Buffers;
using System.ComponentModel.DataAnnotations;
using Honua.Server.Features.Infrastructure.Validation;

namespace Honua.Server.Features.Admin.EmbedGovernance;

internal static partial class EmbedGovernanceEndpoints
{
    private static readonly SearchValues<char> DisallowedOriginChars = SearchValues.Create("*?#@\\");

    internal sealed class EmbedGovernanceEndpointsLog;

    public static void MapEmbedGovernanceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        MapEmbedKeyEndpoints(endpoints);
        MapEmbedUsageEndpoints(endpoints);
    }

    private static void MapEmbedKeyEndpoints(IEndpointRouteBuilder endpoints)
    {
        var keys = endpoints.MapGroup("/api/v{version:apiVersion}/admin/embed/keys")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Embed Governance")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        keys.MapGet("/", HandleListKeys)
            .WithDisplayName("List Embed Keys")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        keys.MapPost("/", HandleCreateKey)
            .WithDisplayName("Create Embed Key")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .RequireCredentialManagementAuthority();

        keys.MapGet("/{id:guid}", HandleGetKey)
            .WithDisplayName("Get Embed Key")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        keys.MapPost("/{id:guid}/rotate", HandleRotateKey)
            .WithDisplayName("Rotate Embed Key")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .AddAgentApprovalFilter(AgentApprovalFilter.AccessGrants)
            .RequireCredentialManagementAuthority();

        keys.MapPost("/{id:guid}/revoke", HandleRevokeKey)
            .WithDisplayName("Revoke Embed Key")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .RequireAdminCredentialManagementAuthorization();
    }

    private static void MapEmbedUsageEndpoints(IEndpointRouteBuilder endpoints)
    {
        var usage = endpoints.MapGroup("/api/v{version:apiVersion}/admin/embed/usage")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Embed Governance")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        usage.MapGet("/", HandleUsage)
            .WithDisplayName("Query Embed Usage")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));
    }

    private static async Task<Ok<ApiResponse<IReadOnlyList<EmbedKeyResponse>>>> HandleListKeys(
        [FromServices] IEmbedKeyStore store,
        HttpContext context)
    {
        var now = DateTimeOffset.UtcNow;
        var records = await store.ListAsync(context.RequestAborted);
        var response = records.Select(record => ToResponse(record, now)).ToList().AsReadOnly();
        return TypedResults.Ok(ApiResponse<IReadOnlyList<EmbedKeyResponse>>.CreateSuccess(response));
    }

    private static async Task<Results<Created<ApiResponse<EmbedKeySecretResponse>>, BadRequest<ApiResponse<object>>>>
        HandleCreateKey(
            CreateEmbedKeyRequest request,
            [FromServices] IEmbedKeyStore store,
            [FromServices] IAuditLog auditLog,
            [FromServices] ILogger<EmbedGovernanceEndpointsLog> logger,
            HttpContext context)
    {
        if (!TryBuildScope(request, out var scope, out var validationMessage))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(validationMessage));
        }

        var creator = ActorResolver.Resolve(context, ActorResolution.ApiKeyOrName);
        var result = await store.CreateAsync(request.Name.Trim(), scope, request.ExpiresAt, creator, context.RequestAborted);

        LogKeyCreated(logger, result.Record.Id, result.Record.Name);
        await EmitAuditAsync(auditLog, context, AuditEventType.AdminAction, "embed_key.create",
            result.Record.Id.ToString(), AuditOutcome.Success, creator);

        var response = new EmbedKeySecretResponse
        {
            EmbedKey = ToResponse(result.Record, DateTimeOffset.UtcNow),
            Key = result.Key,
        };

        return TypedResults.Created(
            $"/api/v1/admin/embed/keys/{result.Record.Id}",
            ApiResponse<EmbedKeySecretResponse>.CreateSuccess(response));
    }

    private static async Task<Results<Ok<ApiResponse<EmbedKeyResponse>>, NotFound<ApiResponse<object>>>> HandleGetKey(
        Guid id,
        [FromServices] IEmbedKeyStore store,
        HttpContext context)
    {
        var record = await store.GetAsync(id, context.RequestAborted);
        if (record is null)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("Embed key not found"));
        }

        return TypedResults.Ok(ApiResponse<EmbedKeyResponse>.CreateSuccess(ToResponse(record, DateTimeOffset.UtcNow)));
    }

    private static async Task<Results<Ok<ApiResponse<EmbedKeySecretResponse>>, NotFound<ApiResponse<object>>>>
        HandleRotateKey(
            Guid id,
            [FromServices] IEmbedKeyStore store,
            [FromServices] IAuditLog auditLog,
            [FromServices] ILogger<EmbedGovernanceEndpointsLog> logger,
            HttpContext context)
    {
        var result = await store.RotateAsync(id, context.RequestAborted);
        if (result is null)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("Embed key not found or revoked"));
        }

        LogKeyRotated(logger, id);
        await EmitAuditAsync(auditLog, context, AuditEventType.AdminAction, "embed_key.rotate",
            id.ToString(), AuditOutcome.Success, ActorResolver.Resolve(context, ActorResolution.ApiKeyOrName));

        var response = new EmbedKeySecretResponse
        {
            EmbedKey = ToResponse(result.Record, DateTimeOffset.UtcNow),
            Key = result.Key,
        };

        return TypedResults.Ok(ApiResponse<EmbedKeySecretResponse>.CreateSuccess(response));
    }

    private static async Task<Results<Ok<ApiResponse<EmbedKeyResponse>>, NotFound<ApiResponse<object>>>> HandleRevokeKey(
        Guid id,
        [FromServices] IEmbedKeyStore store,
        [FromServices] IAuditLog auditLog,
        [FromServices] ILogger<EmbedGovernanceEndpointsLog> logger,
        HttpContext context)
    {
        var record = await store.RevokeAsync(id, context.RequestAborted);
        if (record is null)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("Embed key not found"));
        }

        LogKeyRevoked(logger, id);
        await EmitAuditAsync(auditLog, context, AuditEventType.AdminAction, "embed_key.revoke",
            id.ToString(), AuditOutcome.Success, ActorResolver.Resolve(context, ActorResolution.ApiKeyOrName));

        return TypedResults.Ok(ApiResponse<EmbedKeyResponse>.CreateSuccess(ToResponse(record, DateTimeOffset.UtcNow)));
    }

    private static async Task<Results<Ok<ApiResponse<EmbedUsageResponse>>, BadRequest<ApiResponse<object>>>> HandleUsage(
        [FromServices] IEmbedAnalyticsStore analytics,
        [FromQuery] string? groupBy,
        [FromQuery] string? integrationId,
        [FromQuery] string? tenantId,
        [FromQuery] string? origin,
        [FromQuery] string? serviceId,
        [FromQuery] string? layerId,
        [FromQuery] string? eventType,
        HttpContext context)
    {
        if (!TryParseDimension(groupBy, out var dimension))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure($"Unknown groupBy value '{groupBy}'"));
        }

        EmbedAnalyticsEventType? eventTypeFilter = null;
        if (!string.IsNullOrWhiteSpace(eventType))
        {
            if (!TryParseEventType(eventType, out var parsed))
            {
                return TypedResults.BadRequest(ApiResponse<object>.Failure($"Unknown eventType value '{eventType}'"));
            }

            eventTypeFilter = parsed;
        }

        var query = new EmbedUsageQuery
        {
            GroupBy = dimension,
            IntegrationId = integrationId,
            TenantId = tenantId,
            Origin = origin,
            ServiceId = serviceId,
            LayerId = layerId,
            EventType = eventTypeFilter,
        };

        var report = await analytics.QueryAsync(query, context.RequestAborted);
        var response = new EmbedUsageResponse
        {
            GroupBy = report.GroupBy.ToString(),
            Total = report.Total,
            Aggregates = report.Aggregates
                .Select(a => new EmbedUsageAggregateDto { Key = a.Key, Count = a.Count })
                .ToList()
                .AsReadOnly(),
        };

        return TypedResults.Ok(ApiResponse<EmbedUsageResponse>.CreateSuccess(response));
    }

    private static bool TryBuildScope(CreateEmbedKeyRequest request, out EmbedKeyScope scope, out string validationMessage)
    {
        scope = new EmbedKeyScope();

        var validationResults = new List<ValidationResult>();
        if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
        {
            validationMessage = $"Validation failed: {string.Join(", ", validationResults.Select(r => r.ErrorMessage))}";
            return false;
        }

        if (request.Scope is null)
        {
            validationMessage = "Validation failed: scope is required";
            return false;
        }

        var (origins, originsError) = ValidateAllowedEmbedOrigins(request.Scope.AllowedEmbedOrigins);
        if (origins is null)
        {
            validationMessage = originsError;
            return false;
        }

        if (request.Scope.RateLimitRequestsPerWindow < 0)
        {
            validationMessage = "Validation failed: rateLimitRequestsPerWindow must be zero or greater";
            return false;
        }

        var windowSeconds = request.Scope.RateLimitWindowSeconds <= 0 ? 60 : request.Scope.RateLimitWindowSeconds;

        scope = new EmbedKeyScope
        {
            AllowedEmbedOrigins = origins,
            AllowedServiceOrigins = Sanitize(request.Scope.AllowedServiceOrigins),
            AllowedContentIds = Sanitize(request.Scope.AllowedContentIds),
            TenantId = Trimmed(request.Scope.TenantId),
            IntegrationId = Trimmed(request.Scope.IntegrationId),
            Edition = Trimmed(request.Scope.Edition),
            RateLimitRequestsPerWindow = request.Scope.RateLimitRequestsPerWindow,
            RateLimitWindow = TimeSpan.FromSeconds(windowSeconds),
        };

        validationMessage = string.Empty;
        return true;
    }

    private static EmbedKeyResponse ToResponse(EmbedKeyRecord record, DateTimeOffset now) => new()
    {
        Id = record.Id,
        Name = record.Name,
        KeyPrefix = record.KeyPrefix,
        Status = record.GetStatus(now).ToString().ToLowerInvariant(),
        Scope = new EmbedKeyScopeDto
        {
            AllowedEmbedOrigins = record.Scope.AllowedEmbedOrigins,
            AllowedServiceOrigins = record.Scope.AllowedServiceOrigins,
            AllowedContentIds = record.Scope.AllowedContentIds,
            TenantId = record.Scope.TenantId,
            IntegrationId = record.Scope.IntegrationId,
            Edition = record.Scope.Edition,
            RateLimitRequestsPerWindow = record.Scope.RateLimitRequestsPerWindow,
            RateLimitWindowSeconds = (int)Math.Max(1, record.Scope.RateLimitWindow.TotalSeconds),
        },
        CreatedAt = record.CreatedAt,
        UpdatedAt = record.UpdatedAt,
        ExpiresAt = record.ExpiresAt,
        LastUsedAt = record.LastUsedAt,
        RotatedAt = record.RotatedAt,
        RevokedAt = record.RevokedAt,
        CreatedBy = record.CreatedBy,
    };

    private static (List<string>? Origins, string ValidationMessage) ValidateAllowedEmbedOrigins(
        IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return (null, "Validation failed: at least one allowed embed origin is required");
        }

        var origins = new List<string>(values.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in values)
        {
            var origin = NormalizeValidEmbedOrigin(raw);
            if (origin is null)
            {
                return (
                    null,
                    "Validation failed: allowedEmbedOrigins entries must be valid http or https origins (scheme, host, and optional port only, with no path, query, fragment, wildcards, or control characters)");
            }

            if (seen.Add(origin))
            {
                origins.Add(origin);
            }
        }

        return (origins, string.Empty);
    }

    internal static string? NormalizeValidEmbedOrigin(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Any(char.IsControl))
        {
            return null;
        }

        var candidate = value.Trim();
        if (candidate.Length == 0
            || candidate.Any(char.IsWhiteSpace)
            || candidate.AsSpan().IndexOfAny(DisallowedOriginChars) >= 0)
        {
            return null;
        }

        return IsValidHttpOriginUri(candidate) ? candidate : null;
    }

    private static bool IsValidHttpOriginUri(string candidate)
    {
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var schemePrefix = $"{uri.Scheme}://";
        if (!candidate.StartsWith(schemePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var authority = candidate[schemePrefix.Length..];
        return authority.Length > 0
            && !authority.Contains('/', StringComparison.Ordinal)
            && !authority.EndsWith(':')
            && !string.IsNullOrEmpty(uri.Host)
            && uri.Port > 0
            && uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;
    }

    private static List<string> Sanitize(IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return [];
        }

        return values
            .Where(static v => !string.IsNullOrWhiteSpace(v))
            .Select(static v => v.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseDimension(string? value, out EmbedUsageDimension dimension)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            dimension = EmbedUsageDimension.EventType;
            return true;
        }

        return Enum.TryParse(value, ignoreCase: true, out dimension) && Enum.IsDefined(dimension);
    }

    private static bool TryParseEventType(string value, out EmbedAnalyticsEventType eventType) =>
        Enum.TryParse(value, ignoreCase: true, out eventType) && Enum.IsDefined(eventType);

    private static Task<string?> EmitAuditAsync(
        IAuditLog auditLog,
        HttpContext context,
        AuditEventType eventType,
        string action,
        string resourceId,
        AuditOutcome outcome,
        string actor)
    {
        var auditEvent = new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = eventType,
            Actor = actor,
            ActorType = actor.StartsWith("api-key:", StringComparison.Ordinal)
                ? AuditActorType.ApiKey
                : AuditActorType.UserId,
            ResourceType = "embed_key",
            ResourceId = resourceId,
            Action = action,
            Outcome = outcome,
            CorrelationId = context.TraceIdentifier,
        };

        return auditLog.RecordAsync(auditEvent, context.RequestAborted);
    }

    [LoggerMessage(EventId = 4600, Level = LogLevel.Information,
        Message = "Created embed key {EmbedKeyId} named '{Name}'")]
    private static partial void LogKeyCreated(ILogger logger, Guid embedKeyId, string name);

    [LoggerMessage(EventId = 4601, Level = LogLevel.Information,
        Message = "Rotated embed key {EmbedKeyId}")]
    private static partial void LogKeyRotated(ILogger logger, Guid embedKeyId);

    [LoggerMessage(EventId = 4602, Level = LogLevel.Information,
        Message = "Revoked embed key {EmbedKeyId}")]
    private static partial void LogKeyRevoked(ILogger logger, Guid embedKeyId);
}
