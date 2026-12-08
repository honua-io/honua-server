// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Ai.Protocols.Mcp;
using Honua.Server.Features.Admin;

namespace Honua.Server.Features.Operations;

internal sealed class ServicePublishExecutor
    : Honua.Core.Features.Operations.Abstractions.IOperationExecutor, IOperationRequestPreparer
{
    private readonly ILayerPublishingService _publishingService;
    private readonly ISecureConnectionResolver _connectionResolver;
    private readonly IMetadataV2GraphProvider _metadataGraphProvider;
    private readonly TimeProvider _clock;
    private readonly IMcpNotificationPublisher? _notifications;
    private readonly ILayerPublishJobs? _jobs;
    private readonly IPublishedServiceStore? _publishedServices;
    private readonly CommittedSinkPublicationSources? _sourceProof;
    private readonly ISecureConnectionRegistry? _connectionRegistry;

    public ServicePublishExecutor(
        ILayerPublishingService publishingService,
        ISecureConnectionResolver connectionResolver,
        IMetadataV2GraphProvider metadataGraphProvider,
        TimeProvider clock,
        IMcpNotificationPublisher? notifications = null,
        ILayerPublishJobs? jobs = null,
        IPublishedServiceStore? publishedServices = null,
        CommittedSinkPublicationSources? sourceProof = null,
        ISecureConnectionRegistry? connectionRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(publishingService);
        ArgumentNullException.ThrowIfNull(connectionResolver);
        ArgumentNullException.ThrowIfNull(metadataGraphProvider);
        ArgumentNullException.ThrowIfNull(clock);
        _publishingService = publishingService;
        _connectionResolver = connectionResolver;
        _metadataGraphProvider = metadataGraphProvider;
        _clock = clock;
        _notifications = notifications;
        _jobs = jobs;
        _publishedServices = publishedServices;
        _sourceProof = sourceProof;
        _connectionRegistry = connectionRegistry;
    }

    public string OperationId => ServicePublishOperation.OperationId;

    public async Task<OperationRequest> PrepareAsync(
        OperationRequest request,
        OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var canonical = await CanonicalizeConnectionAsync(request, context, cancellationToken).ConfigureAwait(false);
        var pinned = await PinMetadataBaseAsync(canonical, context, cancellationToken).ConfigureAwait(false);
        return await PrepareSourceAsync(pinned, context, cancellationToken).ConfigureAwait(false);
    }

    // The published layer is recorded against the connection id that deletion and listing look up,
    // so a connection name is swapped for its id before a proposal seals the request.
    private async Task<OperationRequest> CanonicalizeConnectionAsync(
        OperationRequest request, OperationPolicyContext context, CancellationToken cancellationToken)
    {
        if (context.ApprovedProposalId is not null ||
            _connectionRegistry is null ||
            string.IsNullOrWhiteSpace(request.ConnectionId) ||
            Guid.TryParse(request.ConnectionId, out _))
        {
            return request;
        }

        var connection = await _connectionRegistry
            .GetConnectionByNameAsync(request.ConnectionId, cancellationToken).ConfigureAwait(false);
        return connection is null
            ? request
            : request with { ConnectionId = connection.ConnectionId.ToString("D") };
    }

    // A proposal records the write base it was made against; approved replay must still find it.
    private async Task<OperationRequest> PinMetadataBaseAsync(
        OperationRequest request, OperationPolicyContext context, CancellationToken cancellationToken)
    {
        if (_publishingService is not ILayerPublicationBaseReader baseReader)
        {
            return request;
        }

        if (context.ApprovedProposalId is not null)
        {
            _ = ServicePublishMetadataPin.Require(request);
            return request;
        }

        if (ServicePublishMetadataPin.HasAny(request))
        {
            throw new InvalidOperationException("The metadata pin is server-set; do not supply it.");
        }

        var publicationBase = await baseReader.ReadPublicationBaseAsync(cancellationToken).ConfigureAwait(false);
        return request with { Parameters = ServicePublishMetadataPin.With(request.Parameters, publicationBase) };
    }

    private async Task<OperationRequest> PrepareSourceAsync(
        OperationRequest request,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        var sourceJobId = GetOptional(request, VerifiedCommittedSinkPublication.SourceJobIdKey);
        var sourceArtifactId = GetOptional(request, VerifiedCommittedSinkPublication.SourceArtifactIdKey);
        var claimedFingerprint = GetOptional(request, ConnectionEndpointFingerprint.MetadataKey);
        var claimedPublisher = GetOptional(request, VerifiedCommittedSinkPublication.PublisherActorIdKey);
        var claimedAdministrator = GetOptional(request, VerifiedCommittedSinkPublication.PublisherWasAdministratorKey);
        if (sourceJobId is null && sourceArtifactId is null)
        {
            if (claimedFingerprint is not null || claimedPublisher is not null || claimedAdministrator is not null)
            {
                throw new InvalidOperationException("A committed sink publication requires its source job and artifact.");
            }

            return request with { VerifiedCommittedSinkPublication = null };
        }

        if (sourceJobId is null || sourceArtifactId is null ||
            _sourceProof is null ||
            !Guid.TryParse(request.ConnectionId, out var connectionId) || connectionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(context.PrincipalId) ||
            (claimedPublisher is not null &&
             !string.Equals(claimedPublisher, context.PrincipalId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The committed sink source cannot be verified.");
        }

        var isAdministrator = context.Roles.Contains("admin", StringComparer.OrdinalIgnoreCase);
        if (claimedAdministrator is not null)
        {
            if (!bool.TryParse(claimedAdministrator, out var wasAdministrator) ||
                (!isAdministrator &&
                 !(wasAdministrator && context.ApprovedProposalId is not null &&
                   string.Equals(claimedPublisher, context.PrincipalId, StringComparison.Ordinal))))
            {
                throw new InvalidOperationException("The committed sink publisher cannot be verified.");
            }

            isAdministrator = wasAdministrator;
        }

        var verified = await _sourceProof.VerifyAsync(
            sourceJobId, sourceArtifactId, connectionId,
            GetRequired(request, "schema"), GetRequired(request, "table"), claimedFingerprint,
            context.TenantId, context.PrincipalId, isAdministrator,
            expectedSourceOwnerActorId: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        var parameters = new Dictionary<string, string?>(request.Parameters, StringComparer.Ordinal)
        {
            [ConnectionEndpointFingerprint.MetadataKey] = verified.EndpointFingerprint,
            [VerifiedCommittedSinkPublication.PublisherActorIdKey] = verified.PublisherActorId,
            [VerifiedCommittedSinkPublication.PublisherWasAdministratorKey] =
                verified.PublisherWasAdministrator.ToString()
        };
        return request with
        {
            Parameters = parameters,
            VerifiedCommittedSinkPublication = verified
        };
    }

    public async Task<OperationValidation> ValidateAsync(
        OperationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        VerifyPreparedSink(request);
        if (!Guid.TryParse(request.ConnectionId, out var connectionId))
        {
            return new OperationValidation
            {
                IsValid = false,
                Status = "invalid",
                Messages = [UnknownConnectionMessage(request.ConnectionId)],
            };
        }

        var connectionString = await _connectionResolver.ResolveConnectionStringAsync(connectionId, cancellationToken)
            .ConfigureAwait(false);
        var validationRequest = new TablePublishValidationRequest
        {
            Schema = GetRequired(request, "schema"),
            Table = GetRequired(request, "table"),
            LayerName = GetOptional(request, "layerName"),
            ServiceName = request.ServiceName,
            PublicName = request.Parameters.GetValueOrDefault("publicName"),
            TargetSrid = GetInt(request, "srid"),
            GeometryColumn = GetOptional(request, "geometryColumn"),
            PrimaryKey = GetOptional(request, "primaryKey"),
            ExactTypes = GetBool(request, "exactTypes"),
            Fields = request.Fields,
            ConnectionEndpointFingerprint = GetOptional(request, ConnectionEndpointFingerprint.MetadataKey),
            CommittedSinkPublication = request.VerifiedCommittedSinkPublication
        };

        var result = await _publishingService
            .ValidateTableForPublishAsync(connectionString, validationRequest, cancellationToken)
            .ConfigureAwait(false);

        return new OperationValidation
        {
            IsValid = result.IsValid,
            Status = result.Status,
            Messages = result.Checks.Select(check => $"{check.Severity}: {check.Message}").ToArray()
        };
    }

    public async Task<OperationHandle> SubmitAsync(
        OperationRequest request,
        OperationPolicyContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            return await SubmitPublicationAsync(request, context, cancellationToken).ConfigureAwait(false);
        }
        catch (LayerPublishingException ex) when (
            context.ApprovedProposalId is not null && LayerPublicationBaseChanged.Matches(ex))
        {
            // The approved pin is stale: a fresh proposal can succeed, so say that instead of an actuation fault.
            var now = _clock.GetUtcNow();
            return new OperationHandle
            {
                OperationInstanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}",
                OperationId = OperationId,
                CorrelationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}",
                Status = OperationHandleStatus.Failed,
                CreatedAt = now,
                UpdatedAt = now,
                Reason = LayerPublicationBaseChanged.ProposalReason,
                Result = new OperationResultSummary { Summary = LayerPublicationBaseChanged.ProposalReason },
            };
        }
    }

    private async Task<OperationHandle> SubmitPublicationAsync(
        OperationRequest request,
        OperationPolicyContext context,
        CancellationToken cancellationToken)
    {
        VerifyPreparedSink(request);
        if (request.VerifiedCommittedSinkPublication is { } prepared &&
            (!string.Equals(prepared.PublisherActorId, context.PrincipalId, StringComparison.Ordinal) ||
             !string.Equals(prepared.TenantId, context.TenantId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The committed sink publisher changed after verification.");
        }

        var connectionId = RequireConnectionId(request);
        var connectionString = context.ResolvedConnectionString
            ?? await _connectionResolver.ResolveConnectionStringAsync(connectionId, cancellationToken).ConfigureAwait(false);
        var publishRequest = new LayerPublishRequest
        {
            Schema = GetRequired(request, "schema"),
            Table = GetRequired(request, "table"),
            LayerName = GetRequired(request, "layerName"),
            Description = GetOptional(request, "description"),
            GeometryColumn = GetOptional(request, "geometryColumn"),
            GeometryType = GetOptional(request, "geometryType"),
            Srid = GetInt(request, "srid"),
            PrimaryKey = GetOptional(request, "primaryKey"),
            ExactTypes = GetBool(request, "exactTypes"),
            Fields = request.Fields,
            ServiceName = request.ServiceName,
            ServiceLayerIndex = GetInt(request, "serviceLayerIndex"),
            FolderId = request.Parameters.TryGetValue("folderId", out var folderId)
                ? new MetadataV2FolderSelection(folderId) : default,
            PublicName = request.Parameters.GetValueOrDefault("publicName"),
            Namespace = request.Parameters.GetValueOrDefault("namespace"),
            ConnectionId = connectionId,
            ConnectionEndpointFingerprint = GetOptional(request, ConnectionEndpointFingerprint.MetadataKey)
        };
        publishRequest.CommittedSinkPublication = request.VerifiedCommittedSinkPublication;
        // Only an approved proposal enforces its pin; a direct publish keeps conflict retries.
        if (context.ApprovedProposalId is not null && ServicePublishMetadataPin.TryRead(request) is { } pin)
        {
            publishRequest.ExpectedMetadataRevision = pin.Revision;
            publishRequest.ExpectedMetadataEtag = pin.Etag;
        }

        PublishedLayerSummary summary;
        if (_jobs is not null)
        {
            var routeId = request.ConnectionId!;
            var admission = await _jobs.SubmitAsync(
                connectionString,
                connectionId,
                publishRequest,
                routeId,
                cancellationToken).ConfigureAwait(false);
            if (admission.Kind == LayerPublishAdmissionKind.Unavailable)
            {
                throw LayerPublishRefusals.Unavailable();
            }

            if (admission.Kind == LayerPublishAdmissionKind.Queued)
            {
                var queuedAt = _clock.GetUtcNow();
                return new OperationHandle
                {
                    OperationInstanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}",
                    OperationId = OperationId,
                    CorrelationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}",
                    Status = OperationHandleStatus.Queued,
                    CreatedAt = queuedAt,
                    UpdatedAt = queuedAt,
                    JobId = admission.JobId,
                    Result = new OperationResultSummary
                    {
                        Summary = $"Queued layer publish ({admission.RowsTotal.ToString(CultureInfo.InvariantCulture)} rows).",
                        Details = QueuedDetails(request, admission)
                    }
                };
            }

            summary = admission.Layer!;
        }
        else
        {
            if (publishRequest.CommittedSinkPublication is { } claim)
            {
                publishRequest.CommittedSinkPublication = await (_sourceProof ??
                    throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                        "Committed sink source evidence is unavailable.")).RevalidateAsync(
                    claim, connectionId, publishRequest.Schema, publishRequest.Table,
                    publishRequest.ConnectionEndpointFingerprint, context.TenantId, cancellationToken)
                    .ConfigureAwait(false);
            }
            summary = await _publishingService
                .PublishLayerAsync(connectionString, publishRequest, cancellationToken)
                .ConfigureAwait(false);
        }

        // The publisher returns the revision of its own committed graph mutation.
        // A later current-graph read could attribute another publisher's revision to this job.
        if (_notifications is { } notifications)
        {
            await TryNotifyAsync(() => notifications.BroadcastResourcesListChanged()).ConfigureAwait(false);
            await TryNotifyAsync(() => notifications.BroadcastToolsListChanged()).ConfigureAwait(false);
        }
        var now = _clock.GetUtcNow();
        var (identity, promotionReadback) = await ResolvePublishedLayerReadbackAsync(
            summary.StorageLayerId, context.TenantId, CancellationToken.None).ConfigureAwait(false);
        if (promotionReadback == PromotionReadback.Available &&
            !string.Equals(identity?.ServiceName, summary.ServiceName, StringComparison.Ordinal))
        {
            promotionReadback = await ResolvePromotionReadbackAsync(summary.ServiceName, CancellationToken.None)
                .ConfigureAwait(false);
        }
        var resultDetails = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["storageLayerId"] = summary.StorageLayerId.ToString(CultureInfo.InvariantCulture),
            ["layerName"] = summary.LayerName,
            ["geometryType"] = summary.GeometryType,
        };
        CopyPublishResultAttribution(request, resultDetails);
        var resourceIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["storageLayerId"] = summary.StorageLayerId.ToString(CultureInfo.InvariantCulture),
        };
        if (promotionReadback != PromotionReadback.Available)
        {
            resultDetails["readbackStatus"] = "Unavailable";
            resultDetails["readbackReason"] = promotionReadback == PromotionReadback.Collision
                ? "The published service identity conflicts with a promotion record."
                : "The published service identity could not be checked after publication committed.";
        }
        else
        {
            resultDetails["serviceName"] = summary.ServiceName;
            resourceIds["serviceName"] = summary.ServiceName;
            if (identity is { } publishedLayer &&
                string.Equals(publishedLayer.ServiceName, summary.ServiceName, StringComparison.Ordinal))
            {
                AddServiceLayerIndex(publishedLayer, resultDetails, resourceIds);
            }
        }
        if (summary.MetadataRevision is > 0)
        {
            resultDetails["metadataRevision"] = summary.MetadataRevision.Value.ToString(CultureInfo.InvariantCulture);
        }

        return new OperationHandle
        {
            OperationInstanceId = context.OperationInstanceId ?? $"opinst-{Guid.NewGuid():N}",
            OperationId = OperationId,
            CorrelationId = context.CorrelationId ?? $"corr-{Guid.NewGuid():N}",
            Status = OperationHandleStatus.Completed,
            CreatedAt = now,
            UpdatedAt = now,
            MetadataRevision = summary.MetadataRevision,
            ResourceIds = resourceIds,
            Result = new OperationResultSummary
            {
                Summary = $"Published storage layer '{summary.LayerName}' (handle {summary.StorageLayerId}) to service '{summary.ServiceName}'.",
                Details = resultDetails
            }
        };
    }

    private static Dictionary<string, string> QueuedDetails(OperationRequest request, LayerPublishAdmission admission)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["jobId"] = admission.JobId!,
            ["statusUrl"] = admission.StatusUrl!,
            ["rowsTotal"] = admission.RowsTotal.ToString(CultureInfo.InvariantCulture),
        };
        CopyPublishResultAttribution(request, details);
        return details;
    }

    private static void CopyPublishResultAttribution(OperationRequest request, Dictionary<string, string> details)
    {
        if (request.VerifiedPublishResultAttribution is { } attribution)
        {
            details[PublishResultAttribution.SourceJobDetailKey] = attribution.SourceJobId;
            details[PublishResultAttribution.ArtifactDetailKey] = attribution.ArtifactId;
        }
    }

    public async Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (_jobs is null || string.IsNullOrWhiteSpace(handle.JobId))
        {
            return Echo(handle);
        }

        var progress = await _jobs.GetAsync(handle.JobId, cancellationToken).ConfigureAwait(false);
        if (progress is null)
        {
            return Echo(handle);
        }

        var view = LayerPublishJobStatusProjection.Describe(handle, progress);
        var (details, resourceIds) = view;
        foreach (var key in new[] { "statusUrl", PublishResultAttribution.SourceJobDetailKey, PublishResultAttribution.ArtifactDetailKey })
        {
            if (handle.Result?.Details.TryGetValue(key, out var value) == true)
            {
                details[key] = value;
            }
        }
        // A prior poll may have advertised this identity. Re-resolve it from
        // the current persisted stores on every poll before carrying it forward.
        resourceIds.Remove("serviceName");
        resourceIds.Remove("serviceUri");
        resourceIds.Remove("layerId");
        resourceIds.Remove("serviceLayerIndex");
        var metadataRevision = progress.MetadataRevision ?? handle.MetadataRevision;

        if (progress.Status == Honua.Core.Features.Infrastructure.Domain.OperationStatus.Completed &&
            progress.LayerId is int committedLayerId)
        {
            var (identity, promotionReadback) = await ResolvePublishedLayerReadbackAsync(
                committedLayerId, progress.TenantId, cancellationToken).ConfigureAwait(false);
            if (identity is { } publishedLayer && promotionReadback == PromotionReadback.Available)
            {
                details["serviceName"] = publishedLayer.ServiceName;
                details["serviceUri"] = McpResourceUris.PublishedServiceUri(publishedLayer.ServiceName);
                if (metadataRevision is > 0)
                {
                    details["metadataRevision"] = metadataRevision.Value.ToString(CultureInfo.InvariantCulture);
                }
                details["readbackStatus"] = "Resolved";
                resourceIds["serviceName"] = publishedLayer.ServiceName;
                AddServiceLayerIndex(publishedLayer, details, resourceIds);
            }
            else
            {
                // The publication committed, but a missing or ambiguous catalog
                // identity cannot truthfully produce a service URI. Never retry it.
                details["readbackStatus"] = "Unavailable";
                details["readbackReason"] = promotionReadback switch
                {
                    PromotionReadback.Collision => "The published service identity conflicts with a promotion record.",
                    PromotionReadback.Unavailable => "The published service identity could not be checked after publication committed.",
                    _ => "The committed layer has no unique persisted feature-service identity.",
                };
            }
        }

        return LayerPublishJobStatusProjection.Apply(Echo(handle), progress, view);
    }

    private async Task<(PublishedLayerIdentity? Identity, PromotionReadback Promotion)> ResolvePublishedLayerReadbackAsync(
        int storageLayerId,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        try
        {
            var graph = await _metadataGraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var identity = ResolvePublishedLayerIdentity(graph, storageLayerId, tenantId);
            var promotion = identity is { } publishedLayer
                ? await ResolvePromotionReadbackAsync(publishedLayer.ServiceName, cancellationToken).ConfigureAwait(false)
                : PromotionReadback.Available;
            return (identity, promotion);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Readback failure cannot make the committed publication retryable.
            return (null, PromotionReadback.Unavailable);
        }
    }

    private static void AddServiceLayerIndex(
        PublishedLayerIdentity identity,
        Dictionary<string, string> details,
        Dictionary<string, string> resourceIds)
    {
        if (identity.ServiceLayerIndex is int index)
        {
            var indexText = index.ToString(CultureInfo.InvariantCulture);
            details["serviceLayerIndex"] = indexText;
            resourceIds["serviceLayerIndex"] = indexText;
        }
    }

    private enum PromotionReadback
    {
        Available,
        Collision,
        Unavailable,
    }

    private static async Task TryNotifyAsync(Func<ValueTask<int>> notify)
    {
        try
        {
            await notify().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Notification fanout is best effort after the catalog commit.
            // A listener outage cannot make a non-idempotent publish retryable.
        }
    }

    private async Task<PromotionReadback> ResolvePromotionReadbackAsync(
        string serviceName,
        CancellationToken cancellationToken)
    {
        if (_publishedServices is null)
        {
            return PromotionReadback.Available;
        }

        try
        {
            return await _publishedServices.FindByPublicIdAsync(serviceName, cancellationToken)
                .ConfigureAwait(false) is null
                ? PromotionReadback.Available
                : PromotionReadback.Collision;
        }
        catch (PublishedServiceIdentityAmbiguousException)
        {
            // The layer is already committed. Ambiguous promotions make its URI
            // unreadable, but must not turn completion into a retryable failure.
            return PromotionReadback.Collision;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A store outage after actuation cannot make this non-idempotent
            // publish safe to retry. Withhold the readback URI instead.
            return PromotionReadback.Unavailable;
        }
    }

    private readonly record struct PublishedLayerIdentity(string ServiceName, int? ServiceLayerIndex);

    private static PublishedLayerIdentity? ResolvePublishedLayerIdentity(
        MetadataV2GraphSnapshot? snapshot,
        int storageLayerId,
        string? tenantId)
    {
        if (snapshot is null)
        {
            return null;
        }

        // Durable completion records the storage-layer identity. A public layer
        // index can differ, and the submitted service name may have been an alias.
        // Reconstruct only from the committed graph, including after a restart.
        var publications = snapshot.Graph.Publications
            .Where(publication =>
                publication.PublicationType == MetadataV2LayerType.EsriFeatureLayer &&
                publication.LayerIndex is >= 0 &&
                snapshot.ResolveResource(publication) is not null &&
                snapshot.ResolveStorageBinding(publication) is { } binding &&
                binding.ResourceId == publication.ResourceId &&
                binding.StorageLayerId is >= 0 &&
                (string.IsNullOrEmpty(publication.StorageBindingId) ||
                    publication.StorageBindingId == binding.Metadata.Id) &&
                snapshot.Index.ServicesById.ContainsKey(publication.ServiceId))
            .Where(publication => MetadataV2TenantVisibility.IsVisibleToTenant(
                publication, snapshot.ResolveResource(publication),
                snapshot.Index.ServicesById[publication.ServiceId], tenantId))
            .ToArray();
        var matchingPublications = publications
            .Where(publication => snapshot.ResolveStorageBinding(publication)!.StorageLayerId == storageLayerId)
            .ToArray();
        var services = matchingPublications
            .Select(publication => snapshot.Index.ServicesById[publication.ServiceId])
            .DistinctBy(service => service.Metadata.Id, StringComparer.Ordinal)
            .Take(2)
            .ToArray();
        if (services.Length != 1 || string.IsNullOrWhiteSpace(services[0].Metadata.Name))
        {
            return null;
        }

        // A resource URI uses the public name, so a different storage layer in
        // another service with that same name is still an ambiguous readback.
        var selected = services[0];
        if (publications.Any(publication =>
                publication.ServiceId != selected.Metadata.Id &&
                string.Equals(snapshot.Index.ServicesById[publication.ServiceId].Metadata.Name,
                    selected.Metadata.Name, StringComparison.OrdinalIgnoreCase)) ||
            publications.Where(publication => publication.ServiceId == selected.Metadata.Id)
                .GroupBy(publication => publication.LayerIndex).Any(group => group.Count() > 1))
        {
            return null;
        }

        // Publishing into a stopped service can complete successfully. Returning
        // its identity does not reactivate it; the resource reports its lifecycle.
        var indices = matchingPublications.Select(publication => publication.LayerIndex!.Value)
            .Distinct().Take(2).ToArray();
        return new PublishedLayerIdentity(selected.Metadata.Name, indices.Length == 1 ? indices[0] : null);
    }

    private static OperationStatus Echo(OperationHandle handle)
        => new()
        {
            OperationInstanceId = handle.OperationInstanceId,
            OperationId = handle.OperationId,
            CorrelationId = handle.CorrelationId,
            AuditId = handle.AuditId,
            ProposalId = handle.ProposalId,
            CreatedAt = handle.CreatedAt,
            UpdatedAt = handle.UpdatedAt,
            AuthorizationOutcome = handle.AuthorizationOutcome,
            PolicyDecision = handle.PolicyDecision,
            Status = handle.Status,
            Result = handle.Result,
            JobId = handle.JobId,
            MetadataRevision = handle.MetadataRevision,
            ApprovalLane = handle.ApprovalLane,
            Reason = handle.Reason,
            ResourceIds = handle.ResourceIds,
            EvidenceRefs = handle.EvidenceRefs,
        };

    private static Guid RequireConnectionId(OperationRequest request)
        => Guid.TryParse(request.ConnectionId, out var connectionId)
            ? connectionId
            : throw new ArgumentException(UnknownConnectionMessage(request.ConnectionId));

    private static string UnknownConnectionMessage(string? connectionKey)
        => string.IsNullOrWhiteSpace(connectionKey)
            ? "service.publish requires a 'connectionId' on the operation request."
            : $"Connection '{connectionKey}' is not a registered connection. Pass a connection id from the connections list.";

    private static string GetRequired(OperationRequest request, string name)
        => request.Parameters.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value!
            : throw new ArgumentException($"Required operation parameter '{name}' is missing.");

    private static void VerifyPreparedSink(OperationRequest request)
    {
        var fingerprint = GetOptional(request, ConnectionEndpointFingerprint.MetadataKey);
        var sourceJobId = GetOptional(request, VerifiedCommittedSinkPublication.SourceJobIdKey);
        var sourceArtifactId = GetOptional(request, VerifiedCommittedSinkPublication.SourceArtifactIdKey);
        if (fingerprint is null && sourceJobId is null && sourceArtifactId is null)
        {
            return;
        }

        var proof = request.VerifiedCommittedSinkPublication;
        if (proof is null ||
            !string.Equals(proof.SourceJobId, sourceJobId, StringComparison.Ordinal) ||
            !string.Equals(proof.SourceArtifactId, sourceArtifactId, StringComparison.Ordinal) ||
            !Guid.TryParse(request.ConnectionId, out var connectionId) ||
            connectionId != proof.ConnectionId ||
            !string.Equals(GetRequired(request, "schema"), proof.Schema, StringComparison.Ordinal) ||
            !string.Equals(GetRequired(request, "table"), proof.Table, StringComparison.Ordinal) ||
            !string.Equals(GetOptional(request, VerifiedCommittedSinkPublication.PublisherActorIdKey),
                proof.PublisherActorId, StringComparison.Ordinal) ||
            !bool.TryParse(GetOptional(request, VerifiedCommittedSinkPublication.PublisherWasAdministratorKey),
                out var publisherWasAdministrator) ||
            publisherWasAdministrator != proof.PublisherWasAdministrator ||
            !string.Equals(fingerprint, proof.EndpointFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The committed sink publication has no verified source artifact.");
        }
    }

    private static string? GetOptional(OperationRequest request, string name)
        => request.Parameters.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static bool GetBool(OperationRequest request, string name)
        => request.Parameters.TryGetValue(name, out var value)
            && bool.TryParse(value, out var parsed)
            && parsed;

    private static int? GetInt(OperationRequest request, string name)
        => request.Parameters.TryGetValue(name, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

}
