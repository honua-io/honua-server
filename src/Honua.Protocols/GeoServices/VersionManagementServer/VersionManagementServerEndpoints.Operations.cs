// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.VersionManagementServer.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private const int DefaultDifferencesPageSize = 1000;
    private const int MaxDifferencesPageSize = 10000;

    private static void MapVersionOperationRoutes(RouteGroupBuilder group)
    {
        group.MapPost("/versions/{versionGuid}/differences",
                (string serviceId, string versionGuid, HttpContext context, CancellationToken cancellationToken)
                    => HandleDifferences(new RouteVersionCall(serviceId, versionGuid, context), cancellationToken))
            .WithName("GetVersionDifferences")
            .WithSummary("List inserts, updates, and deletes in a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/restoreRows",
                (string serviceId, string versionGuid, HttpContext context, CancellationToken cancellationToken)
                    => HandleRestoreRows(new RouteVersionCall(serviceId, versionGuid, context), cancellationToken))
            .WithName("RestoreVersionRows")
            .WithSummary("Restore modified, deleted, or inserted rows in a branch version")
            .WithTags(Tag)
            .AllowAnonymous();

        group.MapPost("/versions/{versionGuid}/purgeLock",
                (string serviceId, string versionGuid, HttpContext context, CancellationToken cancellationToken)
                    => HandlePurgeLock(new RouteVersionCall(serviceId, versionGuid, context), cancellationToken))
            .WithName("PurgeVersionLock")
            .WithSummary("Force-release active read/edit session locks for a branch version")
            .WithTags(Tag)
            .AllowAnonymous();
    }

    private static VersionManagementCapabilities BuildSupportedCapabilities() => new()
    {
        SupportsConflictDetectionByAttribute = true,
        SupportsDifferencesFromMoment = true,
        SupportsDifferencesWithLayers = true,
        SupportsAsyncReconcile = true,
        SupportsAsyncPost = true,
        SupportsMultipleReadersSingleWriterLocking = true,
    };

    private static VersionManagementCapabilities BuildUnsupportedCapabilities() => new()
    {
        SupportsConflictDetectionByAttribute = false,
        SupportsDifferencesFromMoment = false,
        SupportsDifferencesWithLayers = false,
        SupportsAsyncReconcile = false,
        SupportsAsyncPost = false,
        SupportsMultipleReadersSingleWriterLocking = false,
    };

    private static bool IsVersionInService(GdbVersion version, string serviceId)
        => version.ServiceId is null || string.Equals(version.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> HandleDifferences(
        RouteVersionCall call,
        CancellationToken cancellationToken)
    {
        var gate = await AuthorizeDifferencesRequestAsync(call, cancellationToken).ConfigureAwait(false);
        if (gate.Error is not null)
        {
            return gate.Error;
        }

        var versionManager = call.Context.RequestServices.GetRequiredService<IVersionManager>();
        if (gate.VersionId == DefaultVersionId)
        {
            return Results.Json(new VersionDifferencesResponse(), VersionManagementJsonContext.Default.VersionDifferencesResponse,
                contentType: "application/json");
        }

        var parsed = ParseDifferencesRequest(call.Context, gate.VersionId, gate.Values!);
        if (parsed.Error is not null)
        {
            return parsed.Error;
        }

        return await ExecuteDifferencesAsync(
            gate.Service!, parsed.Request, new DifferencesExecution(call.Context, versionManager, cancellationToken))
            .ConfigureAwait(false);
    }

    private static async Task<IResult> ExecuteDifferencesAsync(
        MetadataV2Service service,
        VersionDifferencesRequest request,
        DifferencesExecution execution)
    {
        try
        {
            var result = await execution.VersionManager.GetDifferencesAsync(request, execution.CancellationToken)
                .ConfigureAwait(false);
            var scoped = await ScopeAndRedactDifferencesAsync(
                service, result.Differences, new ContextToken(execution.Context, execution.CancellationToken))
                .ConfigureAwait(false);
            var response = new VersionDifferencesResponse
            {
                FromMoment = result.FromMoment,
                ToMoment = result.ToMoment,
                TotalCount = result.TotalCount,
                ExceededTransferLimit = result.ExceededTransferLimit,
                Differences = scoped,
            };
            return Results.Json(response, VersionManagementJsonContext.Default.VersionDifferencesResponse,
                contentType: "application/json");
        }
        catch (ArgumentOutOfRangeException)
        {
            return StandardErrorHelpers.CreateBadRequest(execution.Context, "Invalid differences pagination or moment parameter.");
        }
        catch (InvalidOperationException)
        {
            return StandardErrorHelpers.CreateNotFound(execution.Context, "Version was not found.");
        }
    }

    private static async Task<IResult> HandleRestoreRows(
        RouteVersionCall call,
        CancellationToken cancellationToken)
    {
        var versionManager = call.Context.RequestServices.GetRequiredService<IVersionManager>();
        var execution = new DifferencesExecution(call.Context, versionManager, cancellationToken);
        var (parsed, error) = await AuthorizeAndParseRestoreRowsAsync(call, execution).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var layerError = await RequireEditableUnmaskedLayersAsync(
            call.ServiceId, parsed.Rows, new ContextToken(call.Context, cancellationToken)).ConfigureAwait(false);
        return layerError ?? await ExecuteRestoreRowsAsync(parsed, execution).ConfigureAwait(false);
    }

    private static async Task<(VersionRestoreRowsRequest Request, IResult? Error)> AuthorizeAndParseRestoreRowsAsync(
        RouteVersionCall call,
        DifferencesExecution execution)
    {
        var (gate, values, versionId) = await AuthorizeReadAndResolveVersionAsync(
            call.ServiceId, call.VersionGuid, call.Context, execution.VersionManager, execution.CancellationToken)
            .ConfigureAwait(false);
        if (gate is not null)
        {
            return (default, gate);
        }

        if (AgentFeatureWriteGuard.IsBlocked)
        {
            return (default, StandardErrorHelpers.CreateForbidden(call.Context, AgentFeatureWriteApprovalRequiredException.DefaultMessage));
        }

        var (owner, ownerError) = TryResolveOwner(call.Context);
        if (ownerError is not null)
        {
            return (default, ownerError);
        }

        return ParseRestoreRowsRequest(call.Context, new RestoreParseInput(versionId, owner!, values!));
    }

    private static async Task<IResult> ExecuteRestoreRowsAsync(
        VersionRestoreRowsRequest request,
        DifferencesExecution execution)
    {
        try
        {
            var result = await execution.VersionManager.RestoreRowsAsync(request, execution.CancellationToken)
                .ConfigureAwait(false);
            await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(execution.Context).ConfigureAwait(false);
            var response = MapRestoreRowsResponse(result);
            return Results.Json(response, VersionManagementJsonContext.Default.RestoreRowsResponse,
                contentType: "application/json");
        }
        catch (AgentFeatureWriteApprovalRequiredException ex)
        {
            return StandardErrorHelpers.CreateForbidden(execution.Context, ex.Message);
        }
        catch (VersionLockedException ex)
        {
            return InProgress(execution.Context, ex);
        }
        catch (NotSupportedException)
        {
            return StandardErrorHelpers.CreateBadRequest(
                execution.Context,
                "Restoring rows from an arbitrary historical moment is not supported.");
        }
        catch (ArgumentException)
        {
            return StandardErrorHelpers.CreateBadRequest(execution.Context, "Invalid restoreRows request parameters.");
        }
    }

    private static RestoreRowsResponse MapRestoreRowsResponse(VersionRestoreRowsResult result) => new()
    {
        RestoredCount = result.RestoredCount,
        BranchGeneration = result.BranchGeneration,
        Outcomes = result.Outcomes.IsDefaultOrEmpty
            ? []
            : result.Outcomes.Select(o => new RestoreRowOutcomeInfo
            {
                LayerId = o.LayerId,
                ObjectId = o.ObjectId,
                Restored = o.Restored,
                Reason = o.Reason,
            }).ToArray(),
    };

    private static async Task<IResult> HandlePurgeLock(
        RouteVersionCall call,
        CancellationToken cancellationToken)
    {
        var versionManager = call.Context.RequestServices.GetRequiredService<IVersionManager>();
        var (gate, values, versionId) = await AuthorizeReadAndResolveVersionAsync(
            call.ServiceId, call.VersionGuid, call.Context, versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        var (owner, ownerError) = TryResolveOwner(call.Context);
        if (ownerError is not null)
        {
            return ownerError;
        }

        var lockOwnerFilter = GeoServicesRequestValueHelpers.GetValueString(values!, "sessionOwner")
            ?? GeoServicesRequestValueHelpers.GetValueString(values!, "lockOwner");
        var result = await versionManager.PurgeLockAsync(
            new VersionPurgeLockRequest(versionId, owner!, lockOwnerFilter), cancellationToken).ConfigureAwait(false);
        await RecordPurgeLockAuditAsync(new PurgeLockAuditRecord
        {
            ServiceId = call.ServiceId,
            VersionGuid = call.VersionGuid,
            Actor = owner!,
            LockOwnerFilter = lockOwnerFilter,
            PurgedCount = result.PurgedSessionCount,
        }, new ContextToken(call.Context, cancellationToken)).ConfigureAwait(false);
        await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(call.Context).ConfigureAwait(false);

        return Results.Json(new PurgeLockResponse
        {
            PurgedSessionCount = result.PurgedSessionCount,
            LockReleased = result.LockReleased,
            Moment = result.Moment,
        }, VersionManagementJsonContext.Default.PurgeLockResponse, contentType: "application/json");
    }
}
