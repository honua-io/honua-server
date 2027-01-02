// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Server.Features.Infrastructure.Validation;
using Honua.ControlPlane;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class AdminApiKeyEndpoints
{
    internal sealed class AdminApiKeyEndpointsLog;

    public static void MapAdminApiKeyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/api-keys")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "API Keys")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        var list = AdminHttpOperationRouteBinding.ForAccess("admin.api-key.list", "/api-keys");
        group.MapMethods(list.RoutePattern, list.Methods, HandleListApiKeys)
            .WithAdminOperation(list.Definition).WithDisplayName("List Admin API Keys");

        // Issuing, rotating, revoking or replacing restrictions needs full-admin credential
        // authority; general admin write (admin:write, admin:manage) keeps the read routes only.
        var create = AdminHttpOperationRouteBinding.ForAccess("admin.api-key.create", "/api-keys");
        group.MapMethods(create.RoutePattern, create.Methods, HandleCreateApiKey)
            .WithAdminOperation(create.Definition).WithDisplayName("Create Admin API Key")
            .RequireAdminCredentialManagementAuthorization();

        var rotate = AdminHttpOperationRouteBinding.ForAccess("admin.api-key.rotate", "/api-keys", "/{id:guid}/rotate");
        group.MapMethods(rotate.RoutePattern, rotate.Methods, HandleRotateApiKey)
            .WithAdminOperation(rotate.Definition).WithDisplayName("Rotate Admin API Key")
            .RequireAdminCredentialManagementAuthorization();

        var revoke = AdminHttpOperationRouteBinding.ForAccess("admin.api-key.revoke", "/api-keys", "/{id:guid}/revoke");
        group.MapMethods(revoke.RoutePattern, revoke.Methods, HandleRevokeApiKey)
            .WithAdminOperation(revoke.Definition).WithDisplayName("Revoke Admin API Key")
            .RequireAdminCredentialManagementAuthorization();

        var restrictions = AdminHttpOperationRouteBinding.ForAccess("admin.api-key.update-restrictions", "/api-keys", "/{id:guid}/restrictions");
        group.MapMethods(restrictions.RoutePattern, restrictions.Methods, HandleUpdateApiKeyRestrictions)
            .WithAdminOperation(restrictions.Definition).WithDisplayName("Update Admin API Key Restrictions")
            .RequireAdminCredentialManagementAuthorization();

        var effective = AdminHttpOperationRouteBinding.ForAccess("admin.api-key.effective-permissions", "/api-keys", "/{id:guid}/effective-permissions");
        group.MapMethods(effective.RoutePattern, effective.Methods, HandleGetEffectivePermissions)
            .WithAdminOperation(effective.Definition).WithDisplayName("Get Admin API Key Effective Permissions");
    }

    private static async Task<Ok<ApiResponse<IReadOnlyList<AdminApiKeyResponse>>>> HandleListApiKeys(
        [FromServices] IAdminApiKeyStore store,
        HttpContext context)
    {
        var records = await store.ListAsync(context.RequestAborted);
        var response = records.Where(record => !record.Permissions.Any(AdminApiKeyPermission.IsApprovedOperationGrant))
            .Select(ToResponse).ToList().AsReadOnly();
        return TypedResults.Ok(ApiResponse<IReadOnlyList<AdminApiKeyResponse>>.CreateSuccess(response));
    }

    private static async Task<Results<Created<ApiResponse<AdminApiKeySecretResponse>>, BadRequest<ApiResponse<object>>>>
        HandleCreateApiKey(CreateAdminApiKeyRequest request, [AsParameters] CreateApiKeyScope scope)
    {
        var (store, graphProvider, logger, context) = (scope.Store, scope.GraphProvider, scope.Logger, scope.Context);
        if (!TryValidateCreateRequest(request, out var requested, out var validationMessage) ||
            !TryValidateRestrictionLists(request.AllowedReferrers, request.AllowedIpRanges, out var restrictions, out validationMessage))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(validationMessage));
        }

        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        if (AdminApiKeyGrantVocabulary.Refusal(requested, snapshot) is { } grantRefusal)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(grantRefusal));
        }

        var kind = ResolveKind(request, requested, context);
        if (kind.Refusal is { } refusal)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(refusal));
        }

        var people = await new ApiKeyPeople(store).OfCallerAsync(context).ConfigureAwait(false);
        var result = await store.CreateAsync(
            request.Name.Trim(),
            kind.Permissions,
            request.ExpiresAt,
            new AdminApiKeyIssuer(AdminPrincipalHelpers.ResolveCreator(context), people),
            restrictions,
            context.RequestAborted);

        if (AuditedGrantOf(kind.Permissions) is { } grant)
        {
            var audited = await TryAuditKeyGrantAsync(
                context,
                grant with { Action = grant.Action + ".granted" },
                result.Record).ConfigureAwait(false);
            if (!audited)
            {
                await store.RevokeAsync(result.Record.Id, context.RequestAborted).ConfigureAwait(false);
                throw new InvalidOperationException("API key grant aborted: tamper-evident audit log write failed.");
            }
        }

        LogApiKeyCreated(logger, result.Record.Id, result.Record.Name);
        var response = new AdminApiKeySecretResponse
        {
            ApiKey = ToResponse(result.Record),
            Key = result.Key,
        };

        return TypedResults.Created(
            $"/api/v1/admin/api-keys/{result.Record.Id}",
            ApiResponse<AdminApiKeySecretResponse>.CreateSuccess(response));
    }

    // Rotation returns the new secret to the caller, so an agent caller may rotate only an agent key.
    private static async Task<Results<Ok<ApiResponse<AdminApiKeySecretResponse>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>>> HandleRotateApiKey(
        Guid id,
        [FromServices] IAdminApiKeyStore store,
        [FromServices] ILogger<AdminApiKeyEndpointsLog> logger,
        HttpContext context)
    {
        var caller = AdminApiKeyKind.CallerOf(context);
        if (caller == AdminApiKeyCaller.Agent
            && await store.GetAsync(id, context.RequestAborted) is { } current
            && !AdminApiKeyKind.MayRotate(caller, current.Permissions))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(
                "Validation failed: an agent, or a proposal an agent made, may rotate only agent keys"));
        }

        var rotatedBy = await new ApiKeyPeople(store).OfCallerAsync(context).ConfigureAwait(false);
        var result = await store.RotateAsync(id, rotatedBy, context.RequestAborted);
        if (result is null)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("API key not found, expired, or revoked"));
        }

        if (AuditedGrantOf(result.Record.Permissions) is { } grant
            && !await TryAuditKeyGrantAsync(
                context, grant with { Action = grant.Action + ".rotated" }, result.Record).ConfigureAwait(false))
        {
            await store.RevokeAsync(result.Record.Id, context.RequestAborted).ConfigureAwait(false);
            throw new InvalidOperationException("API key rotation aborted: tamper-evident audit log write failed.");
        }

        LogApiKeyRotated(logger, id);
        var response = new AdminApiKeySecretResponse
        {
            ApiKey = ToResponse(result.Record),
            Key = result.Key,
        };

        return TypedResults.Ok(ApiResponse<AdminApiKeySecretResponse>.CreateSuccess(response));
    }

    private static async Task<Results<Ok<ApiResponse<AdminApiKeyResponse>>, NotFound<ApiResponse<object>>>> HandleRevokeApiKey(
        Guid id,
        [FromServices] IAdminApiKeyStore store,
        [FromServices] ILogger<AdminApiKeyEndpointsLog> logger,
        HttpContext context)
    {
        var record = await store.RevokeAsync(id, context.RequestAborted);
        if (record is null)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("API key not found"));
        }

        if (AuditedGrantOf(record.Permissions) is { } grant)
        {
            var audited = await TryAuditKeyGrantAsync(
                context,
                grant with { Action = grant.Action + ".revoked" },
                record).ConfigureAwait(false);
            if (!audited)
            {
                throw new InvalidOperationException("API key revocation audit failed: tamper-evident audit log write failed.");
            }
        }

        LogApiKeyRevoked(logger, id);
        return TypedResults.Ok(ApiResponse<AdminApiKeyResponse>.CreateSuccess(ToResponse(record)));
    }

    private static async Task<Results<Ok<ApiResponse<AdminApiKeyResponse>>, NotFound<ApiResponse<object>>, BadRequest<ApiResponse<object>>>>
        HandleUpdateApiKeyRestrictions(
            Guid id,
            UpdateAdminApiKeyRestrictionsRequest? request,
            [FromServices] IAdminApiKeyStore store,
            [FromServices] ILogger<AdminApiKeyEndpointsLog> logger,
            HttpContext context)
    {
        if (request is null)
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure("Validation failed: restrictions body is required"));
        }

        if (!TryValidateRestrictionLists(
                request.AllowedReferrers,
                request.AllowedIpRanges,
                out var restrictions,
                out var validationMessage))
        {
            return TypedResults.BadRequest(ApiResponse<object>.Failure(validationMessage));
        }

        var nextRestrictions = restrictions ?? new AdminApiKeyRestrictions(null, null);
        var record = await ApplyRestrictionUpdateAsync(context, store, new RestrictionUpdateRequest(id, nextRestrictions))
            .ConfigureAwait(false);
        if (record is null)
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("API key not found"));
        }

        LogApiKeyRestrictionsUpdated(
            logger,
            id,
            record.AllowedReferrers is { Count: > 0 },
            record.AllowedIpRanges is { Count: > 0 });

        return TypedResults.Ok(ApiResponse<AdminApiKeyResponse>.CreateSuccess(ToResponse(record)));
    }

    private sealed record RestrictionUpdateRequest(Guid Id, AdminApiKeyRestrictions Next);

    private static async Task<AdminApiKeyRecord?> ApplyRestrictionUpdateAsync(
        HttpContext context,
        IAdminApiKeyStore store,
        RestrictionUpdateRequest update)
    {
        var previous = await store.GetAsync(update.Id, context.RequestAborted).ConfigureAwait(false);
        if (previous is null || previous.Permissions.Any(AdminApiKeyPermission.IsApprovedOperationGrant))
        {
            return null;
        }

        var previousRestrictions = new AdminApiKeyRestrictions(previous.AllowedReferrers, previous.AllowedIpRanges);
        // An omitted or empty list clears that restriction. The replacement is the whole set.
        var record = await store.UpdateRestrictionsAsync(update.Id, update.Next, context.RequestAborted).ConfigureAwait(false);
        if (record is null)
        {
            return null;
        }

        await AuditOrRollbackRestrictionsAsync(
            context,
            store,
            new RestrictionAuditPayload(record, previousRestrictions, update.Next)).ConfigureAwait(false);
        return record;
    }

    private static async Task<Results<Ok<ApiResponse<AdminApiKeyEffectivePermissionsResponse>>, NotFound<ApiResponse<object>>>>
        HandleGetEffectivePermissions(
            Guid id,
            [FromServices] IAdminApiKeyStore store,
            HttpContext context)
    {
        var record = await store.GetAsync(id, context.RequestAborted);
        if (record is null || record.Permissions.Any(AdminApiKeyPermission.IsApprovedOperationGrant))
        {
            return TypedResults.NotFound(ApiResponse<object>.Failure("API key not found"));
        }

        var status = GetStatus(record);
        var response = new AdminApiKeyEffectivePermissionsResponse
        {
            Id = record.Id,
            Name = record.Name,
            Status = status,
            Kind = AdminApiKeyKind.Of(record.Permissions),
            Permissions = record.Permissions,
            CanAuthenticate = string.Equals(status, "active", StringComparison.Ordinal),
        };

        return TypedResults.Ok(ApiResponse<AdminApiKeyEffectivePermissionsResponse>.CreateSuccess(response));
    }

    // Agent keys are audited as keys issued to an agent. A standard key with the ops grants is a support
    // session a person opened for someone helping operate the server.
    internal static AuditedKeyGrant? AuditedGrantOf(IReadOnlyList<string> permissions)
    {
        if (AdminApiKeyKind.Of(permissions) == AdminApiKeyKind.Agent)
        {
            return new AuditedKeyGrant("admin.api_key.agent", "api_key");
        }

        return permissions.Any(static permission =>
            string.Equals(permission?.Trim(), AdminApiKeyPermission.OpsPropose, StringComparison.OrdinalIgnoreCase)
            || string.Equals(permission?.Trim(), AdminApiKeyPermission.OpsRead, StringComparison.OrdinalIgnoreCase))
            ? new AuditedKeyGrant("ops.support_session", "ops_support_session")
            : null;
    }

    internal static string FormatAuditDetails(AdminApiKeyRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var details = new AdminApiKeyAuditDetails
        {
            KeyId = record.Id.ToString("D"),
            Name = record.Name,
            Permissions = string.Join(",", record.Permissions),
            ExpiresAt = record.ExpiresAt?.ToString("O") ?? "none"
        };
        return JsonSerializer.Serialize(details, AdminApiKeyAuditJsonContext.Default.AdminApiKeyAuditDetails);
    }

    internal sealed record AuditedKeyGrant(string Action, string ResourceType);

    internal sealed record AdminApiKeyAuditDetails
    {
        [JsonPropertyName("keyId")]
        public required string KeyId { get; init; }

        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("permissions")]
        public required string Permissions { get; init; }

        [JsonPropertyName("expiresAt")]
        public required string ExpiresAt { get; init; }
    }

    internal sealed record RestrictionAuditPayload(
        AdminApiKeyRecord Record,
        AdminApiKeyRestrictions Previous,
        AdminApiKeyRestrictions Next);

    internal sealed record AdminApiKeyRestrictionAuditDetails
    {
        [JsonPropertyName("keyId")]
        public required string KeyId { get; init; }

        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("permissions")]
        public required string Permissions { get; init; }

        [JsonPropertyName("previousReferrerCount")]
        public required int PreviousReferrerCount { get; init; }

        [JsonPropertyName("previousIpCount")]
        public required int PreviousIpCount { get; init; }

        [JsonPropertyName("newReferrerCount")]
        public required int NewReferrerCount { get; init; }

        [JsonPropertyName("newIpCount")]
        public required int NewIpCount { get; init; }
    }

    private static void RecordRestrictionAuditExtras(
        HttpContext context,
        AdminApiKeyRestrictions previous,
        AdminApiKeyRestrictions next)
    {
        var previousReferrerCount = previous.AllowedReferrers?.Count ?? 0;
        var previousIpCount = previous.AllowedIpRanges?.Count ?? 0;
        var nextReferrerCount = next.AllowedReferrers?.Count ?? 0;
        var nextIpCount = next.AllowedIpRanges?.Count ?? 0;
        context.Items[HttpAuditEventFactory.ExtraDetailsItemKey] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["previousHasReferrer"] = previousReferrerCount > 0 ? "true" : "false",
            ["previousReferrerCount"] = previousReferrerCount.ToString(CultureInfo.InvariantCulture),
            ["previousHasIp"] = previousIpCount > 0 ? "true" : "false",
            ["previousIpCount"] = previousIpCount.ToString(CultureInfo.InvariantCulture),
            ["newHasReferrer"] = nextReferrerCount > 0 ? "true" : "false",
            ["newReferrerCount"] = nextReferrerCount.ToString(CultureInfo.InvariantCulture),
            ["newHasIp"] = nextIpCount > 0 ? "true" : "false",
            ["newIpCount"] = nextIpCount.ToString(CultureInfo.InvariantCulture),
        };
    }

    private static async Task AuditOrRollbackRestrictionsAsync(
        HttpContext context,
        IAdminApiKeyStore store,
        RestrictionAuditPayload payload)
    {
        RecordRestrictionAuditExtras(context, payload.Previous, payload.Next);
        var auditGrant = AuditedGrantOf(payload.Record.Permissions) ?? new AuditedKeyGrant("admin.api_key", "api_key");
        var audited = false;
        try
        {
            audited = await TryRecordAuditEventAsync(
                context,
                new ApiKeyAuditRequest(
                    auditGrant with { Action = auditGrant.Action + ".restrictions_updated" },
                    payload.Record.Id,
                    SerializeRestrictionAuditDetails(payload))).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await RollbackRestrictionsAsync(store, payload).ConfigureAwait(false);
            throw;
        }

        if (!audited)
        {
            await RollbackRestrictionsAsync(store, payload).ConfigureAwait(false);
            throw new InvalidOperationException("API key restriction update aborted: tamper-evident audit log write failed.");
        }
    }

    private static async Task RollbackRestrictionsAsync(IAdminApiKeyStore store, RestrictionAuditPayload payload)
    {
        using var rollbackTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await store.UpdateRestrictionsAsync(payload.Record.Id, payload.Previous, rollbackTimeout.Token).ConfigureAwait(false);
    }

    private static string SerializeRestrictionAuditDetails(RestrictionAuditPayload payload)
    {
        var record = payload.Record;
        return JsonSerializer.Serialize(
            new AdminApiKeyRestrictionAuditDetails
            {
                KeyId = record.Id.ToString("D"),
                Name = record.Name,
                Permissions = string.Join(",", record.Permissions),
                PreviousReferrerCount = payload.Previous.AllowedReferrers?.Count ?? 0,
                PreviousIpCount = payload.Previous.AllowedIpRanges?.Count ?? 0,
                NewReferrerCount = payload.Next.AllowedReferrers?.Count ?? 0,
                NewIpCount = payload.Next.AllowedIpRanges?.Count ?? 0,
            },
            AdminApiKeyAuditJsonContext.Default.AdminApiKeyRestrictionAuditDetails);
    }

    private readonly record struct ApiKeyAuditRequest(AuditedKeyGrant Grant, Guid KeyId, string Details);

    private static Task<bool> TryAuditKeyGrantAsync(
        HttpContext context,
        AuditedKeyGrant grant,
        AdminApiKeyRecord record)
        => TryRecordAuditEventAsync(context, new ApiKeyAuditRequest(grant, record.Id, FormatAuditDetails(record)));

    private static async Task<bool> TryRecordAuditEventAsync(HttpContext context, ApiKeyAuditRequest audit)
    {
        var auditLog = context.RequestServices.GetService<IAuditLog>();
        if (auditLog is null || auditLog is NullAuditLog || !auditLog.IsPersisted)
        {
            return true;
        }

        var actor = AdminPrincipalHelpers.ResolveCreator(context) ?? AuditEvent.AnonymousActor;
        var resourceId = audit.KeyId.ToString("D");
        var auditId = await auditLog.RecordAsync(
            new AuditEvent
            {
                Timestamp = DateTimeOffset.UtcNow,
                EventType = AuditEventType.AdminAction,
                Actor = actor,
                ActorType = actor == AuditEvent.AnonymousActor ? AuditActorType.Anonymous : AuditActorType.UserId,
                ResourceType = audit.Grant.ResourceType,
                ResourceId = resourceId,
                Action = audit.Grant.Action,
                Outcome = AuditOutcome.Success,
                CorrelationId = context.TraceIdentifier ?? resourceId,
                Details = audit.Details,
            },
            context.RequestAborted).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(auditId);
    }

    private static AdminApiKeyKindResult ResolveKind(
        CreateAdminApiKeyRequest request, IReadOnlyList<string> requested, HttpContext context)
        => AdminApiKeyKind.Resolve(new AdminApiKeyKindRequest
        {
            Kind = request.Kind,
            Permissions = requested,
            Caller = AdminApiKeyKind.CallerOf(context),
        });

    private static bool TryValidateCreateRequest(
        CreateAdminApiKeyRequest request,
        out IReadOnlyList<string> permissions,
        out string validationMessage)
    {
        permissions = [];

        var validationResults = new List<ValidationResult>();
        if (!TrimSafeDataAnnotationValidator.TryValidate(request, validationResults))
        {
            validationMessage = $"Validation failed: {string.Join(", ", validationResults.Select(r => r.ErrorMessage))}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            validationMessage = "Validation failed: name is required";
            return false;
        }

        if (request.Name.Any(char.IsControl))
        {
            validationMessage = "Validation failed: name must not contain control characters";
            return false;
        }

        if (request.Permissions is null)
        {
            validationMessage = "Validation failed: permissions are required";
            return false;
        }

        if (request.Permissions.Count == 0)
        {
            validationMessage = "Validation failed: at least one permission is required";
            return false;
        }

        if (AdminApiKeyGrantVocabulary.FormRefusal(request.Permissions) is { } formRefusal)
        {
            validationMessage = formRefusal;
            return false;
        }

        if (request.ExpiresAt is { } expiresAt && expiresAt <= DateTimeOffset.UtcNow)
        {
            validationMessage = "Validation failed: expiresAt must be in the future";
            return false;
        }

        permissions = request.Permissions;
        validationMessage = string.Empty;
        return true;
    }

    private static bool TryValidateRestrictionLists(
        IReadOnlyList<string>? allowedReferrers,
        IReadOnlyList<string>? allowedIpRanges,
        out AdminApiKeyRestrictions? restrictions,
        out string validationMessage)
    {
        restrictions = null;
        if (!TryNormalizeList(allowedReferrers, "allowedReferrers",
                "an origin such as 'https://app.example.com' or 'https://*.example.com' (no path)",
                ApiKeyRequestRestrictions.TryNormalizeReferrerPattern, out var referrers, out validationMessage) ||
            !TryNormalizeList(allowedIpRanges, "allowedIpRanges",
                "a CIDR range such as '203.0.113.0/24' or '2001:db8::/32', or a single IP address",
                ApiKeyRequestRestrictions.TryNormalizeIpRange, out var ranges, out validationMessage))
        {
            return false;
        }

        if (referrers is not null || ranges is not null)
        {
            restrictions = new AdminApiKeyRestrictions(referrers, ranges);
        }

        return true;
    }

    private delegate bool Normalizer(string? value, out string normalized);

    private static bool TryNormalizeList(
        IReadOnlyList<string>? values,
        string field,
        string expected,
        Normalizer normalize,
        out IReadOnlyList<string>? normalized,
        out string validationMessage)
    {
        normalized = null;
        validationMessage = string.Empty;
        if (values is not { Count: > 0 })
        {
            return true;
        }

        if (values.Count > ApiKeyRequestRestrictions.MaxEntries)
        {
            validationMessage = $"Validation failed: {field} accepts at most {ApiKeyRequestRestrictions.MaxEntries} entries";
            return false;
        }

        var result = new List<string>(values.Count);
        foreach (var value in values)
        {
            if (!normalize(value, out var entry))
            {
                validationMessage = $"Validation failed: each {field} entry must be {expected}";
                return false;
            }

            if (!result.Contains(entry, StringComparer.Ordinal))
            {
                result.Add(entry);
            }
        }

        normalized = result;
        return true;
    }

    private static AdminApiKeyResponse ToResponse(AdminApiKeyRecord record) => new()
    {
        Id = record.Id,
        Name = record.Name,
        KeyPrefix = record.KeyPrefix,
        Kind = AdminApiKeyKind.Of(record.Permissions),
        Permissions = record.Permissions,
        Status = GetStatus(record),
        CreatedAt = record.CreatedAt,
        UpdatedAt = record.UpdatedAt,
        ExpiresAt = record.ExpiresAt,
        LastUsedAt = record.LastUsedAt,
        RotatedAt = record.RotatedAt,
        RevokedAt = record.RevokedAt,
        CreatedBy = record.CreatedBy,
        AllowedReferrers = record.AllowedReferrers,
        AllowedIpRanges = record.AllowedIpRanges,
    };

    private static string GetStatus(AdminApiKeyRecord record)
    {
        if (record.RevokedAt is not null)
        {
            return "revoked";
        }

        if (record.ExpiresAt.HasValue && record.ExpiresAt.Value <= DateTimeOffset.UtcNow)
        {
            return "expired";
        }

        return "active";
    }

    [LoggerMessage(EventId = 4560, Level = LogLevel.Information,
        Message = "Created admin API key {ApiKeyId} named '{Name}'")]
    private static partial void LogApiKeyCreated(ILogger logger, Guid apiKeyId, string name);

    [LoggerMessage(EventId = 4561, Level = LogLevel.Information,
        Message = "Rotated admin API key {ApiKeyId}")]
    private static partial void LogApiKeyRotated(ILogger logger, Guid apiKeyId);

    [LoggerMessage(EventId = 4562, Level = LogLevel.Information,
        Message = "Revoked admin API key {ApiKeyId}")]
    private static partial void LogApiKeyRevoked(ILogger logger, Guid apiKeyId);

    // Kinds only: whether each list is set. Patterns and key material stay out of the log.
    [LoggerMessage(EventId = 4563, Level = LogLevel.Information,
        Message = "Updated admin API key {ApiKeyId} restrictions (referrer={HasReferrer}, ip={HasIp})")]
    private static partial void LogApiKeyRestrictionsUpdated(ILogger logger, Guid apiKeyId, bool hasReferrer, bool hasIp);
}

internal sealed class CreateApiKeyScope
{
    [FromServices]
    public IAdminApiKeyStore Store { get; init; } = null!;

    [FromServices]
    public IMetadataV2GraphProvider GraphProvider { get; init; } = null!;

    [FromServices]
    public ILogger<AdminApiKeyEndpoints.AdminApiKeyEndpointsLog> Logger { get; init; } = null!;

    public HttpContext Context { get; init; } = null!;
}

[JsonSerializable(typeof(AdminApiKeyEndpoints.AdminApiKeyAuditDetails))]
[JsonSerializable(typeof(AdminApiKeyEndpoints.AdminApiKeyRestrictionAuditDetails))]
internal sealed partial class AdminApiKeyAuditJsonContext : JsonSerializerContext;
