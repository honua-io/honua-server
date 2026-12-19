// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.VersionManagementServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private const int DefaultDifferencesPageSize = 1000;
    private const int MaxDifferencesPageSize = 10000;

    private static VersionManagementCapabilities BuildCapabilities(bool supportsVersioning) => new()
    {
        SupportsConflictDetectionByAttribute = supportsVersioning,
        SupportsDifferencesFromMoment = supportsVersioning,
        SupportsDifferencesWithLayers = supportsVersioning,
        SupportsAsyncReconcile = supportsVersioning,
        SupportsAsyncPost = supportsVersioning,
        SupportsMultipleReadersSingleWriterLocking = supportsVersioning,
    };

    private static bool IsVersionInService(GdbVersion version, string serviceId)
        => version.ServiceId is null || string.Equals(version.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> HandleDifferences(
        string serviceId,
        string versionGuid,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var gate = await AuthorizeDifferencesRequestAsync(
            new RouteVersionCall(serviceId, versionGuid, context), cancellationToken).ConfigureAwait(false);
        if (gate.Error is not null)
        {
            return gate.Error;
        }

        var versionManager = context.RequestServices.GetRequiredService<IVersionManager>();
        if (gate.VersionId == DefaultVersionId)
        {
            return Results.Json(new VersionDifferencesResponse(), VersionManagementJsonContext.Default.VersionDifferencesResponse,
                contentType: "application/json");
        }

        var parsed = ParseDifferencesRequest(context, gate.VersionId, gate.Values!);
        if (parsed.Error is not null)
        {
            return parsed.Error;
        }

        return await ExecuteDifferencesAsync(gate.Service!, parsed.Request, new DifferencesExecution(context, versionManager, cancellationToken))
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
            var scoped = await ScopeAndRedactDifferencesAsync(service, execution.Context, result.Differences, execution.CancellationToken)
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
        string serviceId,
        string versionGuid,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var versionManager = context.RequestServices.GetRequiredService<IVersionManager>();
        var (gate, values, versionId) = await AuthorizeReadAndResolveVersionAsync(
            serviceId, versionGuid, context, versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        if (AgentFeatureWriteGuard.IsBlocked)
        {
            return StandardErrorHelpers.CreateForbidden(context, AgentFeatureWriteApprovalRequiredException.DefaultMessage);
        }

        var (owner, ownerError) = TryResolveOwner(context);
        if (ownerError is not null)
        {
            return ownerError;
        }

        var parsed = ParseRestoreRowsRequest(context, new RestoreParseInput(versionId, owner!, values!));
        if (parsed.Error is not null)
        {
            return parsed.Error;
        }

        var layerError = await RequireEditableUnmaskedLayersAsync(
            serviceId, parsed.Request.Rows, new ContextToken(context, cancellationToken)).ConfigureAwait(false);
        if (layerError is not null)
        {
            return layerError;
        }

        return await ExecuteRestoreRowsAsync(parsed.Request, new DifferencesExecution(context, versionManager, cancellationToken))
            .ConfigureAwait(false);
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
            var response = new RestoreRowsResponse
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

    private static async Task<IResult> HandlePurgeLock(
        string serviceId,
        string versionGuid,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var versionManager = context.RequestServices.GetRequiredService<IVersionManager>();
        var (gate, values, versionId) = await AuthorizeReadAndResolveVersionAsync(
            serviceId, versionGuid, context, versionManager, cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        var (owner, ownerError) = TryResolveOwner(context);
        if (ownerError is not null)
        {
            return ownerError;
        }

        var lockOwnerFilter = GeoServicesRequestValueHelpers.GetValueString(values!, "sessionOwner")
            ?? GeoServicesRequestValueHelpers.GetValueString(values!, "lockOwner");
        var result = await versionManager.PurgeLockAsync(
            new VersionPurgeLockRequest(versionId, owner!, lockOwnerFilter), cancellationToken).ConfigureAwait(false);
        await RecordPurgeLockAuditAsync(
            new PurgeLockAuditRecord(serviceId, versionGuid, owner!, lockOwnerFilter, result.PurgedSessionCount),
            new ContextToken(context, cancellationToken)).ConfigureAwait(false);
        await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(context).ConfigureAwait(false);

        return Results.Json(new PurgeLockResponse
        {
            PurgedSessionCount = result.PurgedSessionCount,
            LockReleased = result.LockReleased,
            Moment = result.Moment,
        }, VersionManagementJsonContext.Default.PurgeLockResponse, contentType: "application/json");
    }
}
