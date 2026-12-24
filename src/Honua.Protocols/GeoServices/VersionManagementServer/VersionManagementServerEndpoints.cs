// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Infrastructure.Caching;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Capabilities;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.VersionManagementServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

// startReading and startEditing do not hold a server session: each returns the branch generation as the moment, and startEditing answers 409 while a reconcile or post holds the version; providers without branches return 501 for mutations and an empty set for reads.
public static partial class VersionManagementServerEndpoints
{
    private const string BasePath = "/rest/services/{serviceId}/VersionManagementServer";
    private const string Tag = "VersionManagementServer";

    // The GeoServices branch-versioning contract identifies the implicit DEFAULT version by this
    // fixed GUID. IVersionManager does not list DEFAULT, so the adapter projects it.
    private static readonly Guid DefaultVersionId = new("BD3F4817-9A00-41AC-B0CC-58F78DBAE0A1");

    public static IEndpointRouteBuilder MapVersionManagementServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        // versioning.branch is built-experimental (ADR-0058): the VMS surface is
        // implemented but gated OFF the GA surface by default. Routes return 404 when the
        // capability resolves experimental-disabled (the production default). Opt in via
        // Capabilities:Experimental:versioning.branch:Enabled=true (or the global master
        // switch Capabilities:Experimental:Enabled=true). This does NOT affect the
        // FeatureServer gdbVersion/replication paths — only the VMS REST surface.
        var group = endpoints.MapGroup(BasePath)
            .WithCapabilityGate("versioning.branch");

        // HANDLER-AUTHORIZED: every route below enforces authorization in its handler —
        // service read (Query) access for the read surface, plus the Pro branch-versioning
        // entitlement and service write authorization (Update + data-editor RBAC) for lifecycle
        // operations. Marked AllowAnonymous so the audit architecture guard records the
        // intentional decision, matching the sibling GeoServices endpoint files.
        group.MapGet("", HandleServiceInfo)
            .WithName("GetVersionManagementServiceInfo")
            .WithSummary("Get VersionManagementServer service metadata")
            .WithTags(Tag)
            .AllowAnonymous();

        // The desktop client's scripting module uses POST even for this read-only discovery resource.
        group.MapPost("", HandleServiceInfo)
            .WithName("PostVersionManagementServiceInfo")
            .WithSummary("Get VersionManagementServer service metadata")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapGet("/versions", HandleListVersions)
            .WithName("ListVersions")
            .WithSummary("List branch versions")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapGet("/versionInfos", HandleVersionInfos)
            .WithName("GetVersionInfos")
            .WithSummary("List DEFAULT and the branch versions visible to the caller")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versionInfos", HandleVersionInfos)
            .WithName("PostVersionInfos")
            .WithSummary("List DEFAULT and the branch versions visible to the caller")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapGet("/versions/{versionGuid}", HandleVersionInfo)
            .WithName("GetVersionInfo")
            .WithSummary("Get a single branch version's metadata")
            .WithTags(Tag)
            .AllowAnonymous();

        // Native clients POST this read-only resource while opening a versioned workspace.
        group.MapPost("/versions/{versionGuid}", HandleVersionInfo)
            .WithName("PostVersionInfo")
            .WithSummary("Get a single branch version's metadata")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/create", HandleCreate)
            .WithName("CreateVersion")
            .WithSummary("Create a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/delete", HandleDeleteByName)
            .WithName("DeleteVersionByName")
            .WithSummary("Delete a branch version by its owner-qualified name")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/delete", HandleDelete)
            .WithName("DeleteVersion")
            .WithSummary("Delete a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/alter", HandleAlter)
            .WithName("AlterVersion")
            .WithSummary("Alter a branch version's metadata")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/startReading", HandleStartReading)
            .WithName("StartReadingVersion")
            .WithSummary("Begin a read session against a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/stopReading", HandleStopReading)
            .WithName("StopReadingVersion")
            .WithSummary("End a read session against a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/startEditing", HandleStartEditing)
            .WithName("StartEditingVersion")
            .WithSummary("Begin an edit session against a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/stopEditing", HandleStopEditing)
            .WithName("StopEditingVersion")
            .WithSummary("End an edit session against a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/reconcile", HandleReconcile)
            .WithName("ReconcileVersion")
            .WithSummary("Reconcile a branch version against DEFAULT")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapGet("/versions/{versionGuid}/inspectConflicts", HandleInspectConflicts)
            .WithName("InspectVersionConflicts")
            .WithSummary("Retrieve the pending conflict set for a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/resolveConflicts", HandleResolveConflicts)
            .WithName("ResolveVersionConflicts")
            .WithSummary("Submit manual conflict resolutions for a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/post", HandlePost)
            .WithName("PostVersion")
            .WithSummary("Post a reconciled branch version's changes onto DEFAULT")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapGet("/versions/{versionGuid}/jobs/{jobId}", HandleJobStatus)
            .WithName("GetVersionJobStatus")
            .WithSummary("Poll the status of an async reconcile/post job")
            .WithTags(Tag)
            .AllowAnonymous();

        MapVersionOperationRoutes(group);

        return endpoints;
    }

    // ---- Read-only surface ---------------------------------------------------------------------

    private static async Task<IResult> HandleServiceInfo(
        string serviceId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        CancellationToken cancellationToken)
    {
        var validation = await ValidateReadableServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return validation.ErrorResult!;
        }

        var entitlementGate = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!await FeatureServerEndpoints.HasAccessibleBranchVersionedPublicationsAsync(
            context, validation.Service!, snapshot, cancellationToken).ConfigureAwait(false))
        {
            return StandardErrorHelpers.CreateNotImplemented(context,
                "Branch versioning is not supported by the service's accessible publications.");
        }

        return Results.Json(BuildServiceInfo(context),
            VersionManagementJsonContext.Default.VersionManagementServiceInfo,
            contentType: "application/json");
    }

    private static async Task<IResult> HandleListVersions(
        string serviceId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var (gate, visible) = await ListVisibleVersionsAsync(
            serviceId, context, resourceValidator, versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        return Results.Json(new VersionListResponse { Versions = [.. visible.Select(ToVersionInfo)] },
            VersionManagementJsonContext.Default.VersionListResponse,
            contentType: "application/json");
    }

    // includeHidden is accepted and changes nothing, because Honua has no hidden access level, and DEFAULT is owned by sde.
    private static async Task<IResult> HandleVersionInfos(
        string serviceId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var (gate, visible) = await ListVisibleVersionsAsync(
            serviceId, context, resourceValidator, versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        var ownerFilter = await GeoServicesRequestValueHelpers.ReadFormValueOrDefaultAsync(
            context.Request, "ownerFilter", context.Request.Query["ownerFilter"].ToString(), cancellationToken)
            .ConfigureAwait(false);
        bool OwnerMatches(string owner) =>
            string.IsNullOrWhiteSpace(ownerFilter) || string.Equals(owner, ownerFilter.Trim(), StringComparison.OrdinalIgnoreCase);

        var entries = visible.Where(v => OwnerMatches(v.Owner)).Select(ToVersionInfosEntry);
        var response = new VersionInfosResponse
        {
            Versions = versionManager.SupportsVersioning && OwnerMatches(DefaultVersionOwner)
                ? [ToVersionInfosEntry(DefaultVersionInfo()), .. entries]
                : [.. entries],
        };

        return Results.Json(response, VersionManagementJsonContext.Default.VersionInfosResponse,
            contentType: "application/json");
    }

    private static async Task<(IResult? Gate, IReadOnlyList<GdbVersion> Visible)> ListVisibleVersionsAsync(
        string serviceId,
        HttpContext context,
        IResourceValidator resourceValidator,
        IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var validation = await ValidateReadableServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return (validation.ErrorResult!, []);
        }

        var entitlementGate = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return (entitlementGate, []);
        }

        var versions = await versionManager.ListAsync(cancellationToken).ConfigureAwait(false);

        // BH3-002: filter the version set before projecting. Private versions are only
        // visible to their owner and service administrators; Public and Protected versions
        // are visible to any query-access caller.
        var canonicalServiceId = validation.Service!.Metadata.Id;
        var callerName = context.User?.Identity?.Name;
        var isAdmin = ServiceDataEditorAuthorization.IsAdminPrincipal(context);
        return (null, [.. versions.Where(v =>
            IsVersionInService(v, canonicalServiceId)
            && VersionAccessPolicy.IsVersionVisible(v, callerName, isAdmin))]);
    }

    private static async Task<IResult> HandleVersionInfo(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var validation = await ValidateReadableServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return validation.ErrorResult!;
        }

        var entitlementGate = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        if (!Guid.TryParse(versionGuid, out var versionId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "versionGuid is not a valid GUID.");
        }

        if (versionId == DefaultVersionId && versionManager.SupportsVersioning)
        {
            return Results.Json(DefaultVersionInfo(), VersionManagementJsonContext.Default.VersionInfo,
                contentType: "application/json");
        }

        // A Private version is only visible to its owner and service admins.
        // Return 404 (not 403) so a non-owner cannot confirm the version's existence.
        if (await FindVisibleVersionAsync(versionManager, versionId, new VersionLookupScope(context, validation.Service!.Metadata.Id))
                .ConfigureAwait(false) is not { } match)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Version '{versionGuid}' was not found.");
        }

        return Results.Json(ToVersionInfo(match), VersionManagementJsonContext.Default.VersionInfo,
            contentType: "application/json");
    }

    // ---- Lifecycle (Pro-gated, write-authorized) ----------------------------------------

    private static async Task<IResult> HandleCreate(
        string serviceId,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var (gate, service, values) = await AuthorizeWriteAndReadAsync(serviceId, context, versionManager, cancellationToken)
            .ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        var versionName = GeoServicesRequestValueHelpers.GetValueString(values!, "versionName");
        if (string.IsNullOrWhiteSpace(versionName))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "versionName parameter is required.");
        }

        return await ExecuteCreateVersionAsync(context, new CreateVersionArgs
        {
            ServiceId = service!.Metadata.Id,
            VersionName = versionName,
            Values = values!,
            VersionManager = versionManager,
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> ExecuteCreateVersionAsync(
        HttpContext context,
        CreateVersionArgs args,
        CancellationToken cancellationToken)
    {
        var (owner, ownerError) = TryResolveOwner(context);
        if (ownerError is not null)
        {
            return ownerError;
        }

        var (access, accessError) = ParseAccess(context, GeoServicesRequestValueHelpers.GetValueString(args.Values, "accessPermission"));
        if (accessError is not null)
        {
            return accessError;
        }

        if (!VersionAccessPolicy.CanCreateVersion(
                access, context.User?.Identity?.Name, context.User?.Identity?.IsAuthenticated == true))
        {
            return AccessPolicyHelpers.CreateAccessDeniedResult(context, AccessDecision.RequiresAuth())!;
        }

        var description = GeoServicesRequestValueHelpers.GetValueString(args.Values, "description");
        var request = new CreateVersionRequest(args.VersionName, owner!, access, ParentVersion: null, Description: description)
        {
            ServiceId = args.ServiceId,
        };
        return await PersistNewVersionAsync(context, (args.VersionManager, request), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> PersistNewVersionAsync(
        HttpContext context,
        (IVersionManager VersionManager, CreateVersionRequest Request) target,
        CancellationToken cancellationToken)
    {
        try
        {
            var created = await target.VersionManager.CreateAsync(target.Request, cancellationToken).ConfigureAwait(false);
            return Results.Json(new CreateVersionResponse { VersionInfo = ToVersionInfo(created) },
                VersionManagementJsonContext.Default.CreateVersionResponse,
                contentType: "application/json");
        }
        catch (DuplicateVersionNameException ex)
        {
            return StandardErrorHelpers.CreateConflict(
                context,
                ex.Message,
                [$"Version '{ex.VersionName}' already exists. Choose a different name or delete the existing version first."]);
        }
        catch (ArgumentException)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "versionName is not a valid branch name.");
        }
    }

    private static async Task<IResult> HandleDelete(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var (gate, _, versionId) = await AuthorizeReadAndResolveVersionAsync(
            new RouteVersionCall(serviceId, versionGuid, context), versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        return await DeleteResolvedVersionAsync(versionId, versionGuid, context, versionManager, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IResult> HandleDeleteByName(
        string serviceId,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var (gate, service, values) = await AuthorizeWriteAndReadAsync(serviceId, context, versionManager, cancellationToken)
            .ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        var canonicalServiceId = service!.Metadata.Id;
        var (versionId, versionName, targetError) = await ResolveDeleteByNameTargetAsync(
            (context, canonicalServiceId), (values!, versionManager), cancellationToken).ConfigureAwait(false);
        if (targetError is not null)
        {
            return targetError;
        }

        var ownershipGate = await RequireVersionOwnerOrAdminAsync(new VersionOwnerCheck
        {
            Context = context,
            VersionManager = versionManager,
            VersionId = versionId,
            VersionGuidString = versionName,
            ServiceId = canonicalServiceId,
        }).ConfigureAwait(false);
        return ownershipGate ?? await DeleteResolvedVersionAsync(
            versionId, versionName, context, versionManager, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> DeleteResolvedVersionAsync(
        Guid versionId,
        string versionGuid,
        HttpContext context,
        IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        // BH6-002: refuse to delete a version that is mid-reconcile or mid-post.
        // Calling DeleteAsync against a locked version produces undefined behavior in the version
        // store — the in-flight reconcile job may write its result to a deleted record, corrupt the
        // DEFAULT branch, or leave dangling change rows that can never be cleaned up. Return 409
        // so the caller retries once the operation completes, mirroring the state guard already
        // present in AcknowledgeSessionAsync (startEditing path).
        var versions = await versionManager.ListAsync(cancellationToken).ConfigureAwait(false);
        var version = versions.FirstOrDefault(v => v.VersionId == versionId);
        if (version.VersionId == versionId && version.State is VersionState.Reconciling or VersionState.Posting)
        {
            return StandardErrorHelpers.CreateConflict(
                context,
                $"Version '{version.VersionName}' is {StatusToString(version.State)} and cannot be deleted.",
                ["A reconcile or post is in progress for this version. Delete it once the operation completes."]);
        }

        var deleted = await versionManager.DeleteAsync(versionId, cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Version '{versionGuid}' was not found.");
        }

        await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(context).ConfigureAwait(false);
        return Moment(true);
    }

    private static async Task<IResult> HandleAlter(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var (gate, values, versionId) = await AuthorizeReadAndResolveVersionAsync(
            new RouteVersionCall(serviceId, versionGuid, context), versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        var newName = GeoServicesRequestValueHelpers.GetValueString(values!, "versionName");
        var accessRaw = GeoServicesRequestValueHelpers.GetValueString(values!, "accessPermission");
        var description = GeoServicesRequestValueHelpers.GetValueString(values!, "description");
        var (access, accessError) = ParseOptionalAccess(context, accessRaw);
        if (accessError is not null)
        {
            return accessError;
        }

        var request = new AlterVersionRequest(versionId, newName, access, description);
        var (altered, error) = await TryAlterVersionAsync(
            request, new AlterVersionCall(context, versionManager, cancellationToken)).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        if (altered is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Version '{versionGuid}' was not found.");
        }

        await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(context).ConfigureAwait(false);
        return Moment(true);
    }

    private readonly record struct AlterVersionCall(
        HttpContext Context,
        IVersionManager VersionManager,
        CancellationToken CancellationToken);

    private static async Task<(GdbVersion? Altered, IResult? Error)> TryAlterVersionAsync(
        AlterVersionRequest request,
        AlterVersionCall call)
    {
        try
        {
            var altered = await call.VersionManager.AlterAsync(request, call.CancellationToken).ConfigureAwait(false);
            return (altered, null);
        }
        catch (DuplicateVersionNameException ex)
        {
            var conflict = StandardErrorHelpers.CreateConflict(
                call.Context,
                ex.Message,
                [$"Version '{ex.VersionName}' already exists. Choose a different name or delete the existing version first."]);
            return (null, conflict);
        }
        catch (ArgumentException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(call.Context, "versionName is not a valid branch name."));
        }
    }

    private static Task<IResult> HandleStartReading(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
        => HandleReadSessionAsync(new ReadSessionCall
        {
            ServiceId = serviceId,
            VersionGuid = versionGuid,
            Context = context,
            ResourceValidator = resourceValidator,
            VersionManager = versionManager,
            Action = VersionSessionAction.Start,
            CancellationToken = cancellationToken,
        });

    private static Task<IResult> HandleStopReading(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
        => HandleReadSessionAsync(new ReadSessionCall
        {
            ServiceId = serviceId,
            VersionGuid = versionGuid,
            Context = context,
            ResourceValidator = resourceValidator,
            VersionManager = versionManager,
            Action = VersionSessionAction.Stop,
            CancellationToken = cancellationToken,
        });

    private static Task<IResult> HandleStartEditing(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
        => HandleEditSessionAsync(new RouteVersionCall(serviceId, versionGuid, context), versionManager, (VersionSessionAction.Start, cancellationToken));

    private static Task<IResult> HandleStopEditing(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
        => HandleEditSessionAsync(new RouteVersionCall(serviceId, versionGuid, context), versionManager, (VersionSessionAction.Stop, cancellationToken));

    private static async Task<IResult> HandleReconcile(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        [FromServices] IVersionJobRunner jobRunner,
        CancellationToken cancellationToken)
    {
        var (gate, values, versionId) = await AuthorizeReadAndResolveVersionAsync(
            new RouteVersionCall(serviceId, versionGuid, context), versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        if (AgentFeatureWriteGuard.IsBlocked)
        {
            return StandardErrorHelpers.CreateForbidden(context, AgentFeatureWriteApprovalRequiredException.DefaultMessage);
        }

        var (policy, policyError) = ParseReconcilePolicy(context, values!);
        if (policyError is not null)
        {
            return policyError;
        }

        var (detection, detectionError) = ParseConflictDetection(context, values!);
        if (detectionError is not null)
        {
            return detectionError;
        }

        var editSessionBlock = await EnsureNoBlockingEditSessionAsync(
            versionId, versionManager, new ContextToken(context, cancellationToken)).ConfigureAwait(false);
        if (editSessionBlock is not null)
        {
            return editSessionBlock;
        }

        // Async fast path: start a durable, pollable job under the version lock and return 202 with a
        // job handle. The synchronous path stays the default for small/fast versions.
        if (ParseAsyncRequested(values!))
        {
            var job = await jobRunner.StartReconcileAsync(serviceId, versionId, policy, detection, cancellationToken)
                .ConfigureAwait(false);
            return AcceptedJob(context, serviceId, versionGuid, job);
        }

        var call = new RouteVersionCall(serviceId, versionGuid, context);
        var execution = new ReconcileExecution
        {
            VersionManager = versionManager,
            VersionId = versionId,
            Policy = policy,
            Detection = detection,
        };
        return ParseFlag(values!, "withPost")
            ? await ExecuteReconcileAndPostAsync(call, execution, cancellationToken).ConfigureAwait(false)
            : await ExecuteReconcileOnlyAsync(call, execution, cancellationToken).ConfigureAwait(false);
    }

    private static (VersionAccess? Access, IResult? Error) ParseOptionalAccess(HttpContext context, string? accessRaw)
    {
        if (string.IsNullOrWhiteSpace(accessRaw))
        {
            return (null, null);
        }

        var (parsedAccess, accessError) = ParseAccess(context, accessRaw);
        return accessError is not null ? (null, accessError) : (parsedAccess, null);
    }

    private static Task<IResult> ExecuteReconcileOnlyAsync(
        RouteVersionCall call,
        ReconcileExecution execution,
        CancellationToken cancellationToken)
        => RunReconcileCoreAsync((call, execution), BuildReconcileResponseAsync, cancellationToken);

    private static Task<IResult> ExecuteReconcileAndPostAsync(
        RouteVersionCall call,
        ReconcileExecution execution,
        CancellationToken cancellationToken)
        => RunReconcileCoreAsync((call, execution), BuildReconcileAndPostResponseAsync, cancellationToken);

    private static async Task<IResult> RunReconcileCoreAsync(
        (RouteVersionCall Call, ReconcileExecution Execution) target,
        Func<RouteVersionCall, (ReconcileExecution Execution, VersionReconcileResult Result), CancellationToken, Task<ReconcileResponse>> buildResponse,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await target.Execution.VersionManager.ReconcileAsync(
                target.Execution.VersionId, target.Execution.Policy, target.Execution.Detection, cancellationToken)
                .ConfigureAwait(false);
            var response = await buildResponse(target.Call, (target.Execution, result), cancellationToken)
                .ConfigureAwait(false);
            await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(target.Call.Context).ConfigureAwait(false);
            return Results.Json(response, VersionManagementJsonContext.Default.ReconcileResponse,
                contentType: "application/json");
        }
        catch (AgentFeatureWriteApprovalRequiredException ex)
        {
            return StandardErrorHelpers.CreateForbidden(target.Call.Context, ex.Message);
        }
        catch (VersionLockedException ex)
        {
            return InProgress(target.Call.Context, ex);
        }
    }

    private static Task<ReconcileResponse> BuildReconcileResponseAsync(
        RouteVersionCall call,
        (ReconcileExecution Execution, VersionReconcileResult Result) outcome,
        CancellationToken cancellationToken)
        => BuildReconcilePayloadAsync(call, new(outcome.Execution, outcome.Result, (false, 0, 0L, outcome.Result.CanPost)), cancellationToken);

    private static async Task<ReconcileResponse> BuildReconcileAndPostResponseAsync(
        RouteVersionCall call,
        (ReconcileExecution Execution, VersionReconcileResult Result) outcome,
        CancellationToken cancellationToken)
    {
        var (execution, result) = outcome;
        var hasConflicts = !result.Conflicts.IsDefaultOrEmpty && result.Conflicts.Length > 0;
        var postState = (Posted: false, AppliedChanges: 0, ServerGeneration: 0L, CanPost: result.CanPost);
        if (result.CanPost && !hasConflicts)
        {
            var post = await execution.VersionManager.PostAsync(execution.VersionId, cancellationToken).ConfigureAwait(false);
            postState = (post.Posted, post.AppliedChanges, post.ServerGeneration, !post.BlockedByConflicts && post.Posted);
        }

        return await BuildReconcilePayloadAsync(call, new(execution, result, postState), cancellationToken).ConfigureAwait(false);
    }

    private sealed record CompletedReconcile(
        ReconcileExecution Execution,
        VersionReconcileResult Result,
        (bool Posted, int AppliedChanges, long ServerGeneration, bool CanPost) PostState);

    private static async Task<ReconcileResponse> BuildReconcilePayloadAsync(
        RouteVersionCall call,
        CompletedReconcile completed,
        CancellationToken cancellationToken)
    {
        var (execution, result, postState) = completed;
        var hasConflicts = !result.Conflicts.IsDefaultOrEmpty && result.Conflicts.Length > 0;
        var visibleConflicts = hasConflicts
            ? await ReadConflictsAsync(call.ServiceId, execution, new ContextToken(call.Context, cancellationToken)).ConfigureAwait(false)
            : [];
        return new ReconcileResponse
        {
            HasConflicts = hasConflicts,
            CanPost = postState.CanPost,
            AutoResolvedCount = result.AutoResolvedCount,
            Posted = postState.Posted,
            AppliedChanges = postState.AppliedChanges,
            ServerGeneration = postState.ServerGeneration,
            Conflicts = visibleConflicts,
        };
    }

    private static async Task<IResult> HandleInspectConflicts(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        // Read-only review surface: gate on the entitlement + service validation, but no write auth and
        // no request body (GET). Resolve the version directly.
        var serviceValidation = await ValidateReadableServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (!serviceValidation.IsValid)
        {
            return serviceValidation.ErrorResult!;
        }

        var entitlementGate = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        if (!versionManager.SupportsVersioning)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "Branch versioning is not supported by the configured data provider.",
                ["Branch versioning requires a PostgreSQL/PostGIS feature provider."]);
        }

        if (!Guid.TryParse(versionGuid, out var versionId))
        {
            return StandardErrorHelpers.CreateBadRequest(context, "versionGuid is not a valid GUID.");
        }

        // BH3-003 / BH6-001: conflict records contain full before/after attribute and geometry
        // images. Load the version record and enforce ownership before exposing conflict data.
        // Private AND Protected versions require owner-or-admin (CanManageVersion). Only Public
        // versions (whose conflict state is intentionally world-readable by design) bypass the
        // ownership check. A comment at the original site incorrectly equated query-level access
        // with authorization to view raw conflict diffs for Protected versions — BH6-001 corrects
        // the conditional so Protected versions are now gated on CanManageVersion, matching the
        // sibling HandleResolveConflicts which checks unconditionally via AuthorizeReadAndResolveVersionAsync.
        if (await FindVisibleVersionAsync(versionManager, versionId, new VersionLookupScope(context, serviceValidation.Service!.Metadata.Id))
                .ConfigureAwait(false) is not { } conflictVersion)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Version '{versionGuid}' was not found.");
        }

        if (conflictVersion.Access is VersionAccess.Private or VersionAccess.Protected &&
            !VersionAccessPolicy.CanManageVersion(conflictVersion, context.User?.Identity?.Name,
                ServiceDataEditorAuthorization.IsAdminPrincipal(context)))
        {
            return StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        var scopedConflicts = await ReadConflictsAsync(
                serviceValidation.Service!, versionId, versionManager, new ContextToken(context, cancellationToken))
            .ConfigureAwait(false);
        var response = new InspectConflictsResponse
        {
            HasConflicts = scopedConflicts.Length > 0,
            Conflicts = scopedConflicts,
        };

        return Results.Json(response, VersionManagementJsonContext.Default.InspectConflictsResponse,
            contentType: "application/json");
    }

    private static async Task<IResult> HandleResolveConflicts(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var (gate, values, versionId) = await AuthorizeReadAndResolveVersionAsync(
            new RouteVersionCall(serviceId, versionGuid, context), versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        if (AgentFeatureWriteGuard.IsBlocked)
        {
            return StandardErrorHelpers.CreateForbidden(context, AgentFeatureWriteApprovalRequiredException.DefaultMessage);
        }

        var (resolutions, parseError) = ParseResolutions(context, values!);
        if (parseError is not null)
        {
            return parseError;
        }

        var (resolutionLayers, resolutionScopeError) = await RequireAuthorizedConflictLayersAsync(
                serviceId, context, resolutions!, cancellationToken)
            .ConfigureAwait(false);
        if (resolutionScopeError is not null)
        {
            return resolutionScopeError;
        }

        try
        {
            using var layerScope = LayerDefinitionFilterScope.PushEach(resolutionLayers!.Publications);
            var result = await versionManager.ResolveConflictsAsync(
                    versionId, [.. resolutions!.Select(static requested => requested.Resolution)], cancellationToken)
                .ConfigureAwait(false);
            var response = new ResolveConflictsResponse
            {
                Resolved = result.Resolved,
                Remaining = result.Remaining,
                CanPost = result.CanPost,
            };

            return Results.Json(response, VersionManagementJsonContext.Default.ResolveConflictsResponse,
                contentType: "application/json");
        }
        catch (AgentFeatureWriteApprovalRequiredException ex)
        {
            return StandardErrorHelpers.CreateForbidden(context, ex.Message);
        }
        catch (ResourceAccessDeniedException)
        {
            return StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
        }
        catch (VersionLockedException ex)
        {
            return InProgress(context, ex);
        }
    }

    private static async Task<IResult> HandlePost(
        string serviceId,
        string versionGuid,
        HttpContext context,
        [FromServices] IVersionManager versionManager,
        [FromServices] IVersionJobRunner jobRunner,
        CancellationToken cancellationToken)
    {
        var (gate, service, values, versionId) = await AuthorizeReadServiceAndVersionAsync(
            serviceId, versionGuid, context, versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        if (AgentFeatureWriteGuard.IsBlocked)
        {
            return StandardErrorHelpers.CreateForbidden(context, AgentFeatureWriteApprovalRequiredException.DefaultMessage);
        }

        var (partialPost, rowsError) = await ParsePostRowsAsync(
            service!, new RowsParseInput(versionId, values!), new ContextToken(context, cancellationToken)).ConfigureAwait(false);
        if (rowsError is not null)
        {
            return rowsError;
        }

        var editSessionBlock = await EnsureNoBlockingEditSessionAsync(
            versionId, versionManager, new ContextToken(context, cancellationToken)).ConfigureAwait(false);
        if (editSessionBlock is not null)
        {
            return editSessionBlock;
        }

        // Async fast path: start a durable, pollable post job under the version lock.
        if (ParseAsyncRequested(values!))
        {
            var job = await StartPostJobAsync(jobRunner, new PostTarget(serviceId, versionId, partialPost), new ContextToken(context, cancellationToken)).ConfigureAwait(false);
            return AcceptedJob(context, serviceId, versionGuid, job);
        }

        try
        {
            var result = await PostVersionAsync(versionManager, new PostTarget(serviceId, versionId, partialPost), cancellationToken).ConfigureAwait(false);
            var response = new PostResponse
            {
                Success = result.Posted,
                AppliedChanges = result.AppliedChanges,
                ServerGeneration = result.ServerGeneration,
                BlockedByConflicts = result.BlockedByConflicts,
            };

            await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(context).ConfigureAwait(false);
            return Results.Json(response, VersionManagementJsonContext.Default.PostResponse,
                contentType: "application/json");
        }
        catch (AgentFeatureWriteApprovalRequiredException ex)
        {
            return StandardErrorHelpers.CreateForbidden(context, ex.Message);
        }
        catch (ResourceAccessDeniedException)
        {
            return StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage);
        }
        catch (VersionLockedException ex)
        {
            return InProgress(context, ex);
        }
    }

    private static async Task<IResult> HandleJobStatus(
        string serviceId,
        string versionGuid,
        string jobId,
        HttpContext context,
        [FromServices] IResourceValidator resourceValidator,
        [FromServices] IVersionManager versionManager,
        [FromServices] IVersionJobRunner jobRunner,
        CancellationToken cancellationToken)
    {
        // Read-only poll: gate on the entitlement + service validation only (no write auth, no body).
        var validation = await ValidateReadableServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return validation.ErrorResult!;
        }

        var canonicalServiceId = validation.Service!.Metadata.Id;

        var entitlementGate = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        if (!versionManager.SupportsVersioning)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "Branch versioning is not supported by the configured data provider.",
                ["Branch versioning requires a PostgreSQL/PostGIS feature provider."]);
        }

        var route = new JobStatusRoute
        {
            ServiceId = serviceId,
            VersionGuid = versionGuid,
            JobId = jobId,
            Context = context,
            ResourceValidator = resourceValidator,
            VersionManager = versionManager,
            JobRunner = jobRunner,
        };
        var (job, jobError) = await ResolveAuthorizedJobAsync(route, canonicalServiceId, cancellationToken)
            .ConfigureAwait(false);
        return jobError ?? Results.Json(ToJobResponse(context, serviceId, versionGuid, job!),
            VersionManagementJsonContext.Default.VersionJobResponse, contentType: "application/json");
    }

    // ---- Shared adapter plumbing ---------------------------------------------------------------

    private enum VersionSessionAction
    {
        Start = 0,
        Stop = 1,
    }

    // Version GUIDs on the GeoServices wire are registry-format: braced and upper case. Native
    // clients do not follow a version reference given in another form: DEFAULT is never opened,
    // and a created version is reported as a failed create. Routes and gdbVersion accept
    // either form, because clients strip the braces when they build a version URL.
    private static string ToWireGuid(Guid versionId) => versionId.ToString("B").ToUpperInvariant();

    private const string DefaultVersionOwner = "sde";

    private static VersionInfo DefaultVersionInfo() => new()
    {
        VersionGuid = ToWireGuid(DefaultVersionId),
        VersionName = "sde.DEFAULT",
        Owner = DefaultVersionOwner,
        Access = AccessToString(VersionAccess.Public),
        Status = StatusToString(VersionState.Active),
        Description = "Instance default version.",
    };

    private static IResult Moment(bool success) =>
        Results.Json(
            new VersionMomentResponse { Success = success, Moment = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
            VersionManagementJsonContext.Default.VersionMomentResponse,
            contentType: "application/json");

    private static IResult Moment(long moment) =>
        Results.Json(
            new VersionMomentResponse { Success = true, Moment = moment },
            VersionManagementJsonContext.Default.VersionMomentResponse,
            contentType: "application/json");

    private static async Task<IResult?> ValidateServiceAsync(
        string serviceId,
        HttpContext context,
        IResourceValidator resourceValidator,
        CancellationToken cancellationToken)
        => (await ValidateReadableServiceAsync(serviceId, context, resourceValidator, cancellationToken)
            .ConfigureAwait(false)).ErrorResult;

    private static async Task<FeatureServerResourceValidationHelpers.ServiceValidationV2Result> ValidateReadableServiceAsync(
        string serviceId,
        HttpContext context,
        IResourceValidator resourceValidator,
        CancellationToken cancellationToken)
    {
        var validation = await FeatureServerResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator, serviceId, context, logger: null, cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid)
        {
            return validation;
        }

        // Read-surface RBAC parity with the sibling FeatureServer/GPServer handlers: version
        // metadata (owners, names) and conflict payloads (attribute/geometry images) must not be
        // readable on a service the caller cannot query. Write operations layer the stricter
        // Update + data-editor checks on top via VersionManagementAuthorization.
        var accessError = await AccessPolicyHelpers.RequireServiceAccessAsync(
            context, validation.Service!, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false);
        return accessError is null
            ? validation
            : new FeatureServerResourceValidationHelpers.ServiceValidationV2Result(false, null, accessError);
    }

    private static async Task<VersionConflictInfo[]> ReadConflictsAsync(
        string serviceId,
        ReconcileExecution execution,
        ContextToken call)
    {
        var service = await FindServiceAsync(serviceId, call).ConfigureAwait(false);
        return service is null
            ? []
            : await ReadConflictsAsync(service, execution.VersionId, execution.VersionManager, call).ConfigureAwait(false);
    }

    // A row in conflict is reported once, with each of its images that one of the service's layers shows.
    private static async Task<VersionConflictInfo[]> ReadConflictsAsync(
        MetadataV2Service service,
        Guid versionId,
        IVersionManager versionManager,
        ContextToken call)
    {
        var layers = await ResolveAuthorizedLayerMapAsync(service, AuthorizationOperation.Query, call).ConfigureAwait(false);
        var conflicts = new Dictionary<(int LayerId, long ObjectId), ShownConflict>();
        foreach (var sameRows in layers.ByPublicId.Values.OrderBy(static layer => layer.HasFilter).GroupBy(static layer => layer.View))
        {
            var layer = sameRows.First();
            using var layerScope = LayerDefinitionFilterScope.Push(layer.Publication);
            foreach (var conflict in await versionManager.GetPendingConflictsAsync(
                         versionId, [layer.StorageLayerId], call.CancellationToken).ConfigureAwait(false))
            {
                var row = (conflict.LayerId, conflict.ObjectId);
                var shownBy = sameRows.Select(static same => same.PublicLayerId);
                conflicts[row] = conflicts.TryGetValue(row, out var shown)
                    ? new ShownConflict(WithImagesOf(shown.Conflict, conflict), [.. shown.ServiceLayerIds, .. shownBy])
                    : new ShownConflict(conflict, [.. shownBy]);
            }
        }

        return await RedactConflictsAsync(
                [.. conflicts.OrderBy(static entry => entry.Key).Select(static entry => entry.Value)], layers, call)
            .ConfigureAwait(false);
    }

    private static VersionReconcileConflict WithImagesOf(VersionReconcileConflict shown, VersionReconcileConflict other)
        => shown with
        {
            BaseAttributesJson = shown.BaseAttributesJson ?? other.BaseAttributesJson,
            DefaultAttributesJson = shown.DefaultAttributesJson ?? other.DefaultAttributesJson,
            VersionAttributesJson = shown.VersionAttributesJson ?? other.VersionAttributesJson,
            BaseGeometryWkt = shown.BaseGeometryWkt ?? other.BaseGeometryWkt,
            DefaultGeometryWkt = shown.DefaultGeometryWkt ?? other.DefaultGeometryWkt,
            VersionGeometryWkt = shown.VersionGeometryWkt ?? other.VersionGeometryWkt,
            FieldDiffs = shown.FieldDiffs.IsDefaultOrEmpty ? other.FieldDiffs : shown.FieldDiffs,
        };

    private static async Task<MetadataV2Service?> FindServiceAsync(string serviceId, ContextToken call)
    {
        if (call.Context.RequestServices.GetService<IMetadataV2GraphProvider>() is not { } graphProvider)
        {
            return null;
        }

        var snapshot = await graphProvider.GetCurrentAsync(call.CancellationToken).ConfigureAwait(false);
        return snapshot.Graph.Services.FirstOrDefault(service =>
            string.Equals(service.Metadata.Name, serviceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(service.EffectivePublicName, serviceId, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<VersionConflictInfo[]> RedactConflictsAsync(
        IReadOnlyList<ShownConflict> conflicts,
        VmsLayerMap layers,
        ContextToken call)
    {
        var withheldByLayer = new Dictionary<int, IReadOnlySet<string>>();
        var projected = new List<VersionConflictInfo>(conflicts.Count);
        foreach (var (conflict, serviceLayerIds) in conflicts)
        {
            if (!withheldByLayer.TryGetValue(conflict.LayerId, out var withheld))
            {
                withheld = await GeoServicesWithheldFields
                    .WithheldFieldNamesAsync(call.Context, layers.ByStorageId[conflict.LayerId].Resource, call.CancellationToken)
                    .ConfigureAwait(false);
                withheldByLayer[conflict.LayerId] = withheld;
            }

            var info = ToConflictInfo(conflict, serviceLayerIds);
            if (withheld.Count > 0)
            {
                info = new VersionConflictInfo
                {
                    LayerId = info.LayerId,
                    ServiceLayerIds = info.ServiceLayerIds,
                    ObjectId = info.ObjectId,
                    ConflictType = info.ConflictType,
                    BaseAttributes = StripWithheldJsonFields(info.BaseAttributes, withheld),
                    DefaultAttributes = StripWithheldJsonFields(info.DefaultAttributes, withheld),
                    VersionAttributes = StripWithheldJsonFields(info.VersionAttributes, withheld),
                    BaseGeometry = info.BaseGeometry,
                    DefaultGeometry = info.DefaultGeometry,
                    VersionGeometry = info.VersionGeometry,
                    FieldDiffs = info.FieldDiffs
                        .Where(diff => !withheld.Contains(diff.Name))
                        .ToArray(),
                };
            }

            projected.Add(info);
        }

        return projected.ToArray();
    }

    private static async Task<(VmsLayerMap? Layers, IResult? Error)> RequireAuthorizedConflictLayersAsync(
        string serviceId,
        HttpContext context,
        IReadOnlyList<RequestedResolution> resolutions,
        CancellationToken cancellationToken)
    {
        var call = new ContextToken(context, cancellationToken);
        var layers = await FindServiceAsync(serviceId, call).ConfigureAwait(false) is { } service
            ? await ResolveAuthorizedLayerMapAsync(service, AuthorizationOperation.Update, call).ConfigureAwait(false)
            : new VmsLayerMap([], []);
        if (!resolutions.All(layers.Has))
        {
            return (null, StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage));
        }

        try
        {
            return layers.ThroughLayersOf(resolutions) is { } resolvedThrough
                ? (resolvedThrough, null)
                : (null, StandardErrorHelpers.CreateBadRequest(
                    context, "Layers with different filters over one dataset cannot be resolved together. Send one request for each layer."));
        }
        catch (PublishedLayerNotNamedException ex)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context, ex.Message, ["Give each conflict a serviceLayerId: one of the serviceLayerIds that inspectConflicts lists for it."]));
        }
    }

    private static string? StripWithheldJsonFields(string? json, IReadOnlySet<string> withheld)
    {
        if (string.IsNullOrWhiteSpace(json) || withheld.Count == 0)
        {
            return json;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject obj)
            {
                return null;
            }

            var toRemove = obj
                .Where(kvp => withheld.Contains(kvp.Key))
                .Select(kvp => kvp.Key)
                .ToArray();
            if (toRemove.Length == 0)
            {
                return json;
            }

            foreach (var key in toRemove)
            {
                obj.Remove(key);
            }

            return obj.ToJsonString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<(IResult? Gate, MetadataV2Service? Service, IReadOnlyDictionary<string, StringValues>? Values)> AuthorizeWriteAndReadAsync(
        string serviceId,
        HttpContext context,
        IVersionManager versionManager,
        CancellationToken cancellationToken)
    {
        var entitlementGate = LicenseGate.RequireEntitlement(
            context, FeatureCatalog.BranchVersioningKey, "Branch versioning");
        if (entitlementGate is not null)
        {
            return (entitlementGate, null, null);
        }

        if (!versionManager.SupportsVersioning)
        {
            return (StandardErrorHelpers.CreateNotImplemented(
                context,
                "Branch versioning is not supported by the configured data provider.",
                ["Branch versioning requires a PostgreSQL/PostGIS feature provider."]), null, null);
        }

        var (writeError, service) = await VersionManagementAuthorization.AuthorizeServiceWriteAsync(
            serviceId, context, cancellationToken).ConfigureAwait(false);
        if (writeError is not null)
        {
            return (writeError, null, null);
        }

        var (values, readError) = await GeoServicesRequestValueHelpers.TryReadRequestValuesAsync(
            context.Request, cancellationToken).ConfigureAwait(false);
        if (values is null)
        {
            if (GeoServicesRequestValueHelpers.TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return (GeoServicesRequestValueHelpers.CreateUnsupportedRequestContentTypeResult(context, receivedContentType), null, null);
            }

            return (StandardErrorHelpers.CreateBadRequest(
                context, "Invalid request body.", [readError ?? "Invalid request body."]), null, null);
        }

        return (null, service, values);
    }

    private static async Task<(IResult? Gate, IReadOnlyDictionary<string, StringValues>? Values, Guid VersionId)>
        AuthorizeReadAndResolveVersionAsync(
            RouteVersionCall call,
            IVersionManager versionManager,
            CancellationToken cancellationToken)
    {
        var (gate, _, values, versionId) = await AuthorizeReadServiceAndVersionAsync(
            call.ServiceId, call.VersionGuid, call.Context, versionManager, cancellationToken).ConfigureAwait(false);
        return (gate, values, versionId);
    }

    private static async Task<(IResult? Gate, MetadataV2Service? Service, IReadOnlyDictionary<string, StringValues>? Values, Guid VersionId)>
        AuthorizeReadServiceAndVersionAsync(
            string serviceId,
            string versionGuid,
            HttpContext context,
            IVersionManager versionManager,
            CancellationToken cancellationToken)
    {
        var (gate, service, values) = await AuthorizeWriteAndReadAsync(serviceId, context, versionManager, cancellationToken)
            .ConfigureAwait(false);
        if (gate is not null)
        {
            return (gate, null, null, Guid.Empty);
        }

        if (!Guid.TryParse(versionGuid, out var versionId))
        {
            return (StandardErrorHelpers.CreateBadRequest(context, "versionGuid is not a valid GUID."), null, null, Guid.Empty);
        }

        // BH3-004: lifecycle operations (delete, alter, reconcile, post, resolveConflicts,
        // start/stop editing) are restricted to the version owner and service admins,
        // regardless of the version's access level. Load the version and enforce ownership here
        // so every lifecycle handler gets the check for free via this shared entry point.
        var ownershipGate = await RequireVersionOwnerOrAdminAsync(new VersionOwnerCheck
        {
            Context = context,
            VersionManager = versionManager,
            VersionId = versionId,
            VersionGuidString = versionGuid,
            ServiceId = service!.Metadata.Id,
        }).ConfigureAwait(false);
        if (ownershipGate is not null)
        {
            return (ownershipGate, null, null, Guid.Empty);
        }

        return (null, service, values, versionId);
    }

    private static async Task<IResult?> RequireVersionOwnerOrAdminAsync(VersionOwnerCheck check)
    {
        // A private version the caller cannot see answers exactly like an unknown GUID, so a
        // refusal never confirms that someone else's private version exists.
        if (await FindVisibleVersionAsync(
                check.VersionManager, check.VersionId, new VersionLookupScope(check.Context, check.ServiceId))
                .ConfigureAwait(false) is not { } version)
        {
            return StandardErrorHelpers.CreateNotFound(check.Context, $"Version '{check.VersionGuidString}' was not found.");
        }

        if (!VersionAccessPolicy.CanManageVersion(version, check.Context.User?.Identity?.Name,
                ServiceDataEditorAuthorization.IsAdminPrincipal(check.Context)))
        {
            return StandardErrorHelpers.CreateForbidden(check.Context, AccessPolicyHelpers.AccessForbiddenMessage);
        }

        return null;
    }

    private static string AccessToString(VersionAccess access) => access switch
    {
        VersionAccess.Public => "public",
        VersionAccess.Protected => "protected",
        _ => "private",
    };

    private static string StatusToString(VersionState state) => state switch
    {
        VersionState.Reconciling => "reconciling",
        VersionState.Posting => "posting",
        VersionState.Deleted => "deleted",
        _ => "active",
    };

    // Native clients use the versionInfos identity for lifecycle requests, including root delete.
    // Storage may contain a bare create input or an already-qualified name;
    // every response must expose the same owner.name identity without qualifying it twice.
    private static string ToWireVersionName(GdbVersion version)
    {
        var ownerPrefix = version.Owner + ".";
        return version.VersionName.StartsWith(ownerPrefix, StringComparison.OrdinalIgnoreCase)
            ? version.VersionName
            : ownerPrefix + version.VersionName;
    }

    private static VersionInfo ToVersionInfo(GdbVersion version) => new()
    {
        VersionGuid = ToWireGuid(version.VersionId),
        VersionName = ToWireVersionName(version),
        Owner = version.Owner,
        Access = AccessToString(version.Access),
        Status = StatusToString(version.State),
        Description = version.Description,
        ParentVersionGuid = version.ParentVersion is { } parent ? ToWireGuid(parent) : null,
        CreationMoment = version.CreatedAt.ToUnixTimeMilliseconds(),
        ModifiedMoment = version.ModifiedAt.ToUnixTimeMilliseconds(),
    };

    private static VersionInfosEntry ToVersionInfosEntry(VersionInfo info) => new()
    {
        VersionName = info.VersionName,
        VersionGuid = info.VersionGuid,
        Description = info.Description,
        CreationDate = info.CreationMoment,
        ModifiedDate = info.ModifiedMoment,
        Access = info.Access,
    };

    private static VersionInfosEntry ToVersionInfosEntry(GdbVersion version) => ToVersionInfosEntry(ToVersionInfo(version));

    private static VersionConflictInfo ToConflictInfo(VersionReconcileConflict conflict, int[] serviceLayerIds) => new()
    {
        LayerId = conflict.LayerId,
        ServiceLayerIds = [.. serviceLayerIds.Order()],
        ObjectId = conflict.ObjectId,
        ConflictType = ConflictTypeToString(conflict.ConflictType),
        BaseAttributes = conflict.BaseAttributesJson,
        DefaultAttributes = conflict.DefaultAttributesJson,
        VersionAttributes = conflict.VersionAttributesJson,
        BaseGeometry = conflict.BaseGeometryWkt,
        DefaultGeometry = conflict.DefaultGeometryWkt,
        VersionGeometry = conflict.VersionGeometryWkt,
        FieldDiffs = conflict.FieldDiffs.IsDefaultOrEmpty
            ? []
            : conflict.FieldDiffs.Select(d => new VersionConflictFieldDiffInfo
            {
                Name = d.Name,
                Base = d.Base,
                Default = d.Default,
                Version = d.Version,
            }).ToArray(),
    };

    private static (VersionReconcilePolicy Policy, IResult? Error) ParseReconcilePolicy(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(values, "conflictResolution")
            ?? GeoServicesRequestValueHelpers.GetValueString(values, "resolutionPolicy");

        // abortIfConflicts=true is the GSR "do not auto-resolve" intent; force manual review.
        var abortRaw = GeoServicesRequestValueHelpers.GetValueString(values, "abortIfConflicts");
        if (string.Equals(abortRaw?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return (VersionReconcilePolicy.None, null);
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return (VersionReconcilePolicy.None, null);
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "none" or "manual" => (VersionReconcilePolicy.None, null),
            "lastwritewins" or "last-write-wins" => (VersionReconcilePolicy.LastWriteWins, null),
            "versionwins" or "version-wins" or "favoreditversion" => (VersionReconcilePolicy.VersionWins, null),
            "defaultwins" or "default-wins" or "favortargetversion" => (VersionReconcilePolicy.DefaultWins, null),
            _ => (VersionReconcilePolicy.None, StandardErrorHelpers.CreateBadRequest(
                context,
                "Unsupported conflictResolution policy.",
                ["Supported policies: none, lastWriteWins, versionWins, defaultWins."])),
        };
    }

    private static (VersionConflictDetection Detection, IResult? Error) ParseConflictDetection(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(values, "conflictDetection");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (VersionConflictDetection.ByAttribute, null);
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "byattribute" or "esrireconcilebyattribute" or "attribute" => (VersionConflictDetection.ByAttribute, null),
            "byobject" or "esrireconcilebyobject" or "object" => (VersionConflictDetection.ByObject, null),
            _ => (VersionConflictDetection.ByAttribute, StandardErrorHelpers.CreateBadRequest(
                context,
                "Unsupported conflictDetection mode.",
                ["Supported modes: byObject, byAttribute."])),
        };
    }

    private static bool ParseFlag(IReadOnlyDictionary<string, StringValues> values, string name)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(values, name);
        return string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static (IReadOnlyList<RequestedResolution>? Resolutions, IResult? Error) ParseResolutions(
        HttpContext context,
        IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(values, "conflicts")
            ?? GeoServicesRequestValueHelpers.GetValueString(values, "resolutions");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                context, "conflicts parameter is required.",
                ["Provide a JSON array of { layerId, objectId, choice } resolution objects. serviceLayerId is optional."]));
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return (null, StandardErrorHelpers.CreateBadRequest(context, "conflicts must be a JSON array."));
            }

            var resolutions = new List<RequestedResolution>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != System.Text.Json.JsonValueKind.Object ||
                    !element.TryGetProperty("layerId", out var layerProp) ||
                    !element.TryGetProperty("objectId", out var objectProp) ||
                    !element.TryGetProperty("choice", out var choiceProp))
                {
                    return (null, StandardErrorHelpers.CreateBadRequest(
                        context, "Each conflict resolution requires layerId, objectId, and choice."));
                }

                if (choiceProp.ValueKind != System.Text.Json.JsonValueKind.String ||
                    !TryParseChoice(choiceProp.GetString(), out var choice))
                {
                    return (null, StandardErrorHelpers.CreateBadRequest(
                        context, "Unsupported resolution choice.",
                        ["Supported choices: version, default, base."]));
                }

                // Guard the value kinds before reading: GetInt32/GetInt64 throw
                // InvalidOperationException (not a JsonException) on non-numeric kinds, which
                // would surface as a 500 instead of the intended 400.
                if (layerProp.ValueKind != System.Text.Json.JsonValueKind.Number ||
                    !layerProp.TryGetInt32(out var layerId) ||
                    objectProp.ValueKind != System.Text.Json.JsonValueKind.Number ||
                    !objectProp.TryGetInt64(out var objectId))
                {
                    return (null, StandardErrorHelpers.CreateBadRequest(
                        context, "conflicts contains an invalid layerId/objectId."));
                }

                int? serviceLayerId = null;
                if (element.TryGetProperty("serviceLayerId", out var serviceLayerProp))
                {
                    if (serviceLayerProp.ValueKind != System.Text.Json.JsonValueKind.Number ||
                        !serviceLayerProp.TryGetInt32(out var number))
                    {
                        return (null, StandardErrorHelpers.CreateBadRequest(context, "conflicts contains an invalid serviceLayerId."));
                    }

                    serviceLayerId = number;
                }

                resolutions.Add(new RequestedResolution(new VersionConflictResolution(layerId, objectId, choice), serviceLayerId));
            }

            return (resolutions, null);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(context, "conflicts is not valid JSON."));
        }
    }

    private static bool TryParseChoice(string? raw, out VersionConflictResolutionChoice choice)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "version":
            case "takeversion":
                choice = VersionConflictResolutionChoice.TakeVersion;
                return true;
            case "default":
            case "takedefault":
                choice = VersionConflictResolutionChoice.TakeDefault;
                return true;
            case "base":
            case "takebase":
                choice = VersionConflictResolutionChoice.TakeBase;
                return true;
            default:
                choice = VersionConflictResolutionChoice.TakeVersion;
                return false;
        }
    }

    private static bool ParseAsyncRequested(IReadOnlyDictionary<string, StringValues> values)
    {
        var asyncRaw = GeoServicesRequestValueHelpers.GetValueString(values, "async");
        if (string.Equals(asyncRaw?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var modeRaw = GeoServicesRequestValueHelpers.GetValueString(values, "mode");
        return string.Equals(modeRaw?.Trim(), "async", StringComparison.OrdinalIgnoreCase);
    }

    private static IResult AcceptedJob(HttpContext context, string serviceId, string versionGuid, VersionJob job)
    {
        var response = ToJobResponse(context, serviceId, versionGuid, job);
        return Results.Json(response, VersionManagementJsonContext.Default.VersionJobResponse,
            statusCode: StatusCodes.Status202Accepted, contentType: "application/json");
    }

    private static IResult InProgress(HttpContext context, VersionLockedException ex)
        => StandardErrorHelpers.CreateConflict(
            context,
            ex.Message,
            ["A reconcile or post for this version is already in progress. Retry once it completes, or poll the in-flight job."]);

    private static VersionJobResponse ToJobResponse(HttpContext context, string serviceId, string versionGuid, VersionJob job) => new()
    {
        JobId = job.JobId.ToString(),
        Kind = job.Kind == VersionJobKind.Reconcile ? "reconcile" : "post",
        Status = JobStatusToString(job.Status),
        StatusUrl = $"{GeoServicesServiceUrls.RequestedLocation(context, serviceId, "VersionManagementServer")}/versions/{versionGuid}/jobs/{job.JobId}",
        ConflictCount = job.ConflictCount,
        AutoResolvedCount = job.AutoResolvedCount,
        CanPost = job.CanPost,
        AppliedChanges = job.AppliedChanges,
        ServerGeneration = job.ServerGeneration,
        BlockedByConflicts = job.BlockedByConflicts,
        Error = job.ErrorMessage,
    };

    private static string JobStatusToString(VersionJobStatus status) => status switch
    {
        VersionJobStatus.Pending => "pending",
        VersionJobStatus.Running => "running",
        VersionJobStatus.Succeeded => "succeeded",
        VersionJobStatus.Failed => "failed",
        VersionJobStatus.LockContended => "lockContended",
        _ => status.ToString().ToLower(CultureInfo.InvariantCulture),
    };

    private static string ConflictTypeToString(ReplicaConflictType type) => type switch
    {
        ReplicaConflictType.Attribute => "attribute",
        ReplicaConflictType.Geometry => "geometry",
        ReplicaConflictType.DeleteUpdate => "deleteUpdate",
        ReplicaConflictType.UpdateDelete => "updateDelete",
        ReplicaConflictType.DuplicateInsert => "duplicateInsert",
        ReplicaConflictType.Attachment => "attachment",
        ReplicaConflictType.Relationship => "relationship",
        _ => type.ToString().ToLower(CultureInfo.InvariantCulture),
    };
}
