// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Drafts;
using Honua.Core.Features.Studio.Services;
using Honua.Geoprocessing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Studio;

internal sealed record StudioDraftCreation(string PackageKey, StudioPackageEnvelope Envelope)
{
    public Guid? ItemId { get; init; }

    public string? WorkspaceId { get; init; }

    public string? OwnerId { get; init; }

    public Guid? BaseVersionId { get; init; }
}

internal abstract partial class StudioDraftToolBase
{
    private static readonly GuidDraftIdentifierGenerator MapIdentifiers = new();

    // An omitted schema version is the family's current one, and an omitted map body is a valid empty map.
    protected static StudioPackageEnvelope NewEnvelope(
        IStudioPackageLifecycleService lifecycleService, StudioPackageFamily family, string? schemaVersion, JsonElement? body)
    {
        var familyDescriptor = lifecycleService.GetCapabilities().Families
            .FirstOrDefault(descriptor => descriptor.Family == family)
            ?? throw new GeoprocessingValidationException($"Studio package family '{family}' is not available.");
        return new StudioPackageEnvelope
        {
            Family = family,
            SchemaVersion = schemaVersion ?? familyDescriptor.CurrentSchemaVersion,
            Format = familyDescriptor.Format,
            Body = body ?? (family == StudioPackageFamily.Map ? EmptyMapBody(MapIdentifiers.NewIdentifier(MapDraftFactory.IdentifierPrefix)) : null),
        };
    }

    private static JsonElement EmptyMapBody(string mapId)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("mapId", mapId);
            writer.WriteString("format", MapDraftFactory.MapFormat);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    protected async Task<StudioDraftMutationReceipt<StudioPackageDraft>> CreateDraftAsync(
        HttpContext httpContext, ClaimsPrincipal principal, StudioDraftCreation creation, string toolName, CancellationToken cancellationToken)
    {
        var lifecycleService = RequireLifecycleService(httpContext);
        var authorization = RequireAuthorizationService(httpContext);
        var actorId = ActorIdFor(authorization, principal);
        var requestedOwnerId = creation.OwnerId;
        // Match the REST lifecycle boundary: an explicit item id targets an
        // existing content item's recorded owner; otherwise creation is
        // authorized as a new resource owned by the authenticated caller.
        var existingPointers = creation.ItemId is { } itemId
            ? await lifecycleService.GetPointersAsync(itemId, cancellationToken).ConfigureAwait(false)
            : null;
        await EnsureStudioAuthorizedAsync(
            httpContext,
            authorization,
            principal,
            StudioAuthorizationOperation.CreateDraft,
            existingPointers is null ? actorId : existingPointers.OwnerId,
            existingPointers is null ? RequestTenantId(httpContext) : existingPointers.TenantId,
            existingPointers is null ? null : creation.ItemId?.ToString("D"),
            existingPointers is null ? "studio-package-draft" : "studio-content-item",
            OperatorOperation.Create,
            cancellationToken).ConfigureAwait(false);

        // Apply the canonical Studio mode/ownership decision first. This keeps
        // the end-user mode gate's policy code authoritative when that mode is
        // disabled, before applying the admin-only owner-assignment rule.
        await EnsureOwnerAssignmentAuthorizedAsync(
            httpContext,
            authorization,
            principal,
            requestedOwnerId,
            StudioAuthorizationOperation.CreateDraft,
            creation.ItemId?.ToString("D"),
            OperatorOperation.Create).ConfigureAwait(false);

        // A non-admin caller can create only a draft they own. Admins retain
        // the REST surface's ability to assign an explicit owner.
        var ownerId = requestedOwnerId ?? existingPointers?.OwnerId ?? actorId;
        StudioDraftMutationReceipt<StudioPackageDraft> receipt;
        try
        {
            var mutationRuntime = httpContext.RequestServices.GetRequiredService<IStudioDraftMutationRuntime>();
            receipt = await mutationRuntime.CreateAsync(
                new CreateStudioPackageDraftCommand
                {
                    ItemId = creation.ItemId,
                    PackageKey = creation.PackageKey,
                    WorkspaceId = creation.WorkspaceId,
                    OwnerId = ownerId,
                    ExpectedExistingItemOwnerId = existingPointers?.OwnerId,
                    ExpectedExistingItemPresent = existingPointers is not null,
                    Envelope = creation.Envelope,
                    ActorId = actorId,
                    BaseVersionId = creation.BaseVersionId,
                },
                new StudioDraftMutationContext
                {
                    PrincipalId = PolicyPrincipalId(principal, actorId),
                    TenantId = httpContext.RequestServices.GetService<ITenantContext>()?.TenantId,
                    SchemaName = httpContext.RequestServices.GetService<ISchemaContext>()?.CurrentSchema,
                    CorrelationId = httpContext.TraceIdentifier,
                    AuthorizationOutcome = "authorized",
                    Roles = principal.FindAll(ClaimTypes.Role).Select(static claim => claim.Value).ToArray(),
                    ScopeGoverned = OperatorScopeCatalog.IsScopeGoverned(principal),
                    RecognizedScopes = OperatorScopeCatalog.CollectRecognizedScopes(principal)
                        .OrderBy(scope => scope, StringComparer.Ordinal).ToArray(),
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (StudioCompositionConflictException ex)
        {
            // The store performs this ownership check atomically with creation;
            // map the race outcome to the stable MCP permission channel rather
            // than leaking it as an internal error.
            throw await OwnerConflictAsync(httpContext, creation.ItemId, ex.Message).ConfigureAwait(false);
        }

        if (receipt.Operation.Status == OperationHandleStatus.Failed
            && receipt.Operation.Result?.Details.TryGetValue("errorKind", out var errorKind) == true
            && string.Equals(errorKind, "owner-conflict", StringComparison.Ordinal))
        {
            throw await OwnerConflictAsync(
                httpContext,
                creation.ItemId,
                receipt.Operation.Reason ?? "The existing Studio item is owned by another principal.").ConfigureAwait(false);
        }

        if (receipt.Value is { } draft)
        {
            Audit(principal, toolName, draft.DraftId, generationBefore: null, generationAfter: draft.Generation);
        }

        return receipt;
    }

    private static async Task<GeoprocessingAuthorizationException> OwnerConflictAsync(HttpContext httpContext, Guid? itemId, string message)
    {
        await RecordAuthorizationDecisionAsync(
            httpContext,
            StudioAuthorizationOperation.CreateDraft,
            itemId?.ToString("D"),
            StudioAuthorizationDecision.Deny("studio_authorization/owner_conflict", message),
            resourceType: "studio-content-item").ConfigureAwait(false);
        return new GeoprocessingAuthorizationException(
            requiresAuthentication: false,
            message: message,
            resourceType: OperatorResourceType.StudioDraft,
            operation: OperatorOperation.Create,
            policyCode: "studio_authorization/owner_conflict");
    }
}
