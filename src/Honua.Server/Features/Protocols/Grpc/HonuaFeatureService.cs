// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Grpc.Core;
using Honua.Infrastructure.Validation;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Backpressure;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Services;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using FilterExpressionHelpers = Honua.Infrastructure.Helpers.FilterExpressionHelpers;
using AccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

[BindServiceMethod(typeof(HonuaFeatureServiceBinding), nameof(HonuaFeatureServiceBinding.BindService))]
internal sealed partial class HonuaFeatureService : Proto.FeatureService.FeatureServiceBase
{
    private const string GrpcProtocolName = "Grpc";

    private static readonly string[] _readOnlyRpcSuffixes =
    [
        "/QueryFeatures",
        "/QueryFeaturesStream",
        "/QueryRelatedRecords",
        "/DescribeService",
        "/DescribeLayer",
        "/ListAttachments",
        "/GetAttachmentUrl",
        "/DownloadReplicaPage",
    ];

    private static readonly PaginationValidationOptions _grpcPaginationValidation =
        new(MinOffset: 0, MinLimit: 1, OffsetParameterName: "resultOffset", LimitParameterName: "resultRecordCount");

    private readonly IResourceValidator _resourceValidator;
    private readonly IFeatureReader _featureReader;
    private readonly IFeatureWriter _featureWriter;
    private readonly IStreamingFeatureStore _streamingFeatureStore;
    private readonly ICommonQueryValidator _queryValidator;
    private readonly SpatialReferenceResolver _spatialReferenceResolver;
    private readonly FeatureMutationEventService _mutationEventService;
    private readonly ILogger<HonuaFeatureService> _logger;
    private readonly GrpcApplyEditsReceipts _editReceipts;
    private readonly GeometryLimits _geometryLimits;
    private readonly EditLimits _editLimits;
    private readonly int _streamBatchSize;
    private readonly int _maxSendMessageSize;
    private readonly int _maxRecordCount;
    private readonly long _maxReadOnlyPayloadSize;

    public HonuaFeatureService(
        IResourceValidator resourceValidator,
        IFeatureReader featureReader,
        IFeatureWriter featureWriter,
        IStreamingFeatureStore streamingFeatureStore,
        ICommonQueryValidator queryValidator,
        SpatialReferenceResolver spatialReferenceResolver,
        IFeatureChangeEventPublisher featureChangeEventPublisher,
        IOptions<LimitsOptions> limitsOptions,
        IOptions<GrpcOptions> grpcOptions,
        ILogger<HonuaFeatureService> logger,
        GrpcApplyEditsReceipts editReceipts)
        : this(
            resourceValidator,
            featureReader,
            featureWriter,
            streamingFeatureStore,
            queryValidator,
            spatialReferenceResolver,
            new FeatureMutationEventService(featureChangeEventPublisher),
            limitsOptions,
            grpcOptions,
            logger,
            editReceipts)
    {
    }

    [ActivatorUtilitiesConstructor]
    public HonuaFeatureService(
        IResourceValidator resourceValidator,
        IFeatureReader featureReader,
        IFeatureWriter featureWriter,
        IStreamingFeatureStore streamingFeatureStore,
        ICommonQueryValidator queryValidator,
        SpatialReferenceResolver spatialReferenceResolver,
        FeatureMutationEventService mutationEventService,
        IOptions<LimitsOptions> limitsOptions,
        IOptions<GrpcOptions> grpcOptions,
        ILogger<HonuaFeatureService> logger,
        GrpcApplyEditsReceipts editReceipts)
    {
        _resourceValidator = resourceValidator;
        _featureReader = featureReader;
        _featureWriter = featureWriter;
        _streamingFeatureStore = streamingFeatureStore;
        _queryValidator = queryValidator;
        _spatialReferenceResolver = spatialReferenceResolver;
        _mutationEventService = mutationEventService;
        _geometryLimits = limitsOptions?.Value?.Geometry ?? new GeometryLimits();
        _editLimits = limitsOptions?.Value?.Edits ?? new EditLimits();
        var queryLimits = limitsOptions?.Value?.Query ?? new QueryLimits();
        _maxRecordCount = queryLimits.MaxRecordCount;
        _maxReadOnlyPayloadSize = Math.Min(queryLimits.MaxReadOnlyPayloadSize, _editLimits.MaxPayloadSize);
        _streamBatchSize = Math.Max(grpcOptions?.Value?.StreamBatchSize ?? 1000, 1);
        _maxSendMessageSize = grpcOptions?.Value?.MaxSendMessageSize ?? GrpcOptions.DefaultMessageSize;
        _logger = logger;
        _editReceipts = editReceipts;
    }

    internal static void DeclareRequestKinds(IEndpointConventionBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Add(endpoint =>
        {
            if (endpoint is RouteEndpointBuilder { RoutePattern.RawText: { } route })
            {
                endpoint.Metadata.Add(IsReadOnlyRpcRoute(route)
                    ? ReadOnlyRequestMetadata.Instance
                    : HandlerAuthorizedEndpointMetadata.Instance);
            }
        });
    }

    private static bool IsReadOnlyRpcRoute(string route)
    {
        foreach (var suffix in _readOnlyRpcSuffixes)
        {
            if (route.EndsWith(suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public override async Task<Proto.QueryFeaturesResponse> QueryFeatures(
        Proto.QueryFeaturesRequest request,
        ServerCallContext context)
    {
        EnrichActivity("query", request);
        EnsureReadOnlyPayloadWithinLimit(request);

        var layer = await ValidateGrpcLayerAsync(
            request.ServiceId, request.LayerId, context.CancellationToken).ConfigureAwait(false);
        await EnsureReadAccessAsync(context, layer.Service, layer.Resource).ConfigureAwait(false);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
        var queryContext = await CreateQueryContextAsync(
            request, layer, context.GetHttpContext().RequestServices, context.CancellationToken).ConfigureAwait(false);
        var query = queryContext.Query;
        var pkField = layer.ObjectIdFieldName;
        var readOperation = request.ReturnCountOnly
            ? FeatureProviderReadOperation.Count
            : request.ReturnExtentOnly
                ? FeatureProviderReadOperation.Extent
                : FeatureProviderReadOperation.Query;
        var reader = await ResolveReaderAsync(
                layer, readOperation, context.GetHttpContext().RequestServices, context.CancellationToken)
            .ConfigureAwait(false);

        var response = new Proto.QueryFeaturesResponse
        {
            ObjectIdFieldName = pkField,
            GlobalIdFieldName = queryContext.GlobalIdField ?? string.Empty,
            GeometryType = GrpcConversionHelpers.ToProtoGeometryType(layer.GeometryType),
            SpatialReference = GrpcConversionHelpers.ToProtoSpatialReference(queryContext.ResponseSpatialReference)
        };

        // Count-only query
        if (request.ReturnCountOnly)
        {
            response.Count = await reader.CountAsync(
                layer.StorageLayerId, query, context.CancellationToken).ConfigureAwait(false);
            return response;
        }

        // IDs-only query
        if (request.ReturnIdsOnly)
        {
            var objectIds = await reader.QueryObjectIdsAsync(
                layer.StorageLayerId, query, context.CancellationToken).ConfigureAwait(false);
            response.ObjectIds.AddRange(objectIds);
            return response;
        }

        // Extent-only query
        if (request.ReturnExtentOnly)
        {
            var extent = await reader.GetExtentAsync(
                layer.StorageLayerId, query, context.CancellationToken).ConfigureAwait(false);
            if (extent.HasValue)
            {
                response.Extent = GrpcConversionHelpers.ToProtoExtent(extent.Value, queryContext.ResponseSpatialReference);
            }
            return response;
        }

        // Standard feature query
        foreach (var field in queryContext.ResponseFields)
        {
            response.Fields.Add(GrpcConversionHelpers.ToProtoField(field));
        }

        var result = await reader.QueryAsync(
            layer.StorageLayerId, query, context.CancellationToken).ConfigureAwait(false);

        var conversionOptions = BuildFeatureConversionOptions(request, queryContext, pkField);
        var page = new GrpcFeaturePageBuffer(_maxSendMessageSize, int.MaxValue, response);
        var cutByMessageSize = false;
        foreach (var feature in result.Items)
        {
            if (!page.TryAdd(WithGlobalId(
                GrpcConversionHelpers.ToProtoFeatureWithOptions(feature, conversionOptions),
                feature,
                queryContext.GlobalIdField)))
            {
                cutByMessageSize = true;
                break;
            }
        }

        response.Features.AddRange(page.Features);
        response.ExceededTransferLimit = result.HasMoreResults || cutByMessageSize;
        return response;
    }

    public override async Task QueryFeaturesStream(
        Proto.QueryFeaturesRequest request,
        IServerStreamWriter<Proto.FeaturePage> responseStream,
        ServerCallContext context)
    {
        EnrichActivity("query_stream", request);
        EnsureReadOnlyPayloadWithinLimit(request);
        EnsureStreamingFlagsSupported(request);

        var layer = await ValidateGrpcLayerAsync(
            request.ServiceId, request.LayerId, context.CancellationToken).ConfigureAwait(false);
        await EnsureReadAccessAsync(context, layer.Service, layer.Resource).ConfigureAwait(false);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);
        var queryContext = await CreateQueryContextAsync(
            request, layer, context.GetHttpContext().RequestServices, context.CancellationToken, streaming: true).ConfigureAwait(false);
        var query = queryContext.Query;
        var pkField = layer.ObjectIdFieldName;
        var requestServices = context.GetHttpContext().RequestServices;
        var streamingStore = await ResolveStreamingStoreAsync(layer, requestServices, context.CancellationToken)
            .ConfigureAwait(false);
        if (streamingStore is null)
        {
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition,
                "The layer's feature provider does not support streaming queries."));
        }

        var conversionOptions = BuildFeatureConversionOptions(request, queryContext, pkField);
        var page = new GrpcFeaturePageBuffer(
            _maxSendMessageSize,
            _streamBatchSize,
            CreatePage([], layer, queryContext, pkField, isFirstPage: true, isLastPage: true));
        var isFirstPage = true;

        await foreach (var source in streamingStore
            .StreamFeaturesAsync(layer.StorageLayerId, query, context.CancellationToken)
            .WithCancellation(context.CancellationToken)
            .ConfigureAwait(false))
        {
            var feature = WithGlobalId(
                GrpcConversionHelpers.ToProtoFeatureWithOptions(source, conversionOptions),
                source,
                queryContext.GlobalIdField);
            if (page.TryAdd(feature))
            {
                continue;
            }

            var fullPage = CreatePage(page.Features, layer, queryContext, pkField, isFirstPage, isLastPage: false);
            await responseStream.WriteAsync(fullPage, context.CancellationToken).ConfigureAwait(false);
            isFirstPage = false;
            page = new GrpcFeaturePageBuffer(
                _maxSendMessageSize,
                _streamBatchSize,
                CreatePage([], layer, queryContext, pkField, isFirstPage: false, isLastPage: false));
            _ = page.TryAdd(feature);
        }

        var lastPage = CreatePage(page.Features, layer, queryContext, pkField, isFirstPage, isLastPage: true);
        await responseStream.WriteAsync(lastPage, context.CancellationToken).ConfigureAwait(false);
    }

    public override async Task<Proto.ApplyEditsResponse> ApplyEdits(
        Proto.ApplyEditsRequest request,
        ServerCallContext context)
    {
        EnrichActivity("apply_edits", request.ServiceId, request.LayerId);

        var layer = await ValidateGrpcLayerAsync(
            request.ServiceId, request.LayerId, context.CancellationToken).ConfigureAwait(false);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);

        // gRPC ApplyEdits is an open-protocol edit surface and remains Community.
        // Geometry and attributes go through FeatureMutationValidator before the write.

        var prepared = await PrepareGrpcEditAsync(new EditCall(request, layer, context)).ConfigureAwait(false);
        var globalIds = prepared.GlobalIds;

        var idempotencyKey = request.IdempotencyKey?.Trim();
        var fingerprint = string.IsNullOrEmpty(idempotencyKey) ? string.Empty : GrpcApplyEditsReceipts.Fingerprint(request);
        GrpcApplyEditsReceipts.Entry? keyedEdit = null;
        if (!string.IsNullOrEmpty(idempotencyKey))
        {
            // A stored result is replayed only within the same service, layer, effective
            // tenant and scheme/issuer-qualified actor.
            var scope = GrpcApplyEditsReceipts.CreateScope(
                context.GetHttpContext(),
                new GrpcApplyEditsReceipts.ScopeKey(request.ServiceId, request.LayerId, idempotencyKey))
                ?? throw new RpcException(new Status(
                    StatusCode.FailedPrecondition,
                    IdempotencyCaller.UnbindableCallerMessage));
            keyedEdit = await _editReceipts.EnterAsync(scope, context.CancellationToken).ConfigureAwait(false);
        }

        using var heldKeyedEdit = keyedEdit;
        if (keyedEdit?.OutcomeUnknown == true)
        {
            throw OutcomeMayHaveCommitted();
        }

        if (keyedEdit?.Response is not null)
        {
            EnsureEditFingerprint(keyedEdit.RequestFingerprint, fingerprint);
            return FilterResultGlobalIds(globalIds, keyedEdit.Response);
        }

        var untargeted = prepared;
        var editStamp = CallerEditStamp(context);
        prepared = await PrepareGrpcTargetsAsync(untargeted, editStamp).ConfigureAwait(false);
        globalIds = prepared.GlobalIds;
        var requestBatch = prepared.RequestBatch;
        var gate = prepared.Gate!;
        FeatureEditResult result;
        FeatureEditApplication? keyedApplication = null;
        try
        {
            if (keyedEdit is not null)
            {
                using var outboxScope = FeatureMutationOutboxScope.BeginIfNotNull(
                    await ResolveEditOutboxAsync(prepared).ConfigureAwait(false));
                keyedApplication = await _featureWriter.ApplyEditsAsync(
                    layer.StorageLayerId,
                    gate.Written,
                    new FeatureEditIdempotencyReceipt
                    {
                        Scope = keyedEdit.Scope,
                        ExpiresAt = _editReceipts.ResponseExpiresAt,
                        Payload = staged => GrpcApplyEditsReceipts.EncodeReceipt(
                            StampResultGlobalIds(globalIds, GrpcConversionHelpers.ToProtoApplyEditsResponse(gate.Merge(staged))),
                            fingerprint),
                    },
                    context.CancellationToken).ConfigureAwait(false);
                result = keyedApplication.Value.Result;
            }
            else
            {
                (prepared, result) = await WriteUnkeyedEditAsync(untargeted, prepared, editStamp).ConfigureAwait(false);
                globalIds = prepared.GlobalIds;
                requestBatch = prepared.RequestBatch;
                gate = prepared.Gate!;
            }
        }
        catch (OperationCanceledException) when (keyedEdit is not null)
        {
            // The write was dispatched. A cancel here can follow a partial autocommit or an
            // unacknowledged commit, so this node must not run the key again.
            keyedEdit.RetainAmbiguous();
            throw;
        }

        var reported = gate.Merge(result);
        var response = GrpcConversionHelpers.ToProtoApplyEditsResponse(reported);
        StampResultGlobalIds(globalIds, response);

        // A receipt committed under this key replaces this attempt's result, and no change
        // events are published for an attempt that did not commit.
        if (keyedEdit is not null
            && await RecordKeyedOutcomeAsync(
                    new KeyedEditOutcome(keyedEdit, keyedApplication!.Value, response) { Fingerprint = fingerprint },
                    context.CancellationToken)
                .ConfigureAwait(false) is { } committed)
        {
            return FilterResultGlobalIds(globalIds, committed);
        }

        try
        {
            await InvalidateEditedLayerAsync(layer, reported).ConfigureAwait(false);
            await PublishFeatureChangeEventsAsync(
                request.ServiceId ?? "unknown",
                layer.StorageLayerId,
                layer,
                requestBatch,
                reported,
                context).ConfigureAwait(false);
        }
        finally
        {
            // The edit has committed, so its after-hooks run even when publishing its events fails.
            await gate.RunAfterAsync(result).ConfigureAwait(false);
        }

        return response;
    }

    // Records this attempt on this node before any later step can fail, so a retry here
    // replays it, and returns the committed receipt to replay instead when one owns the key.
    private static async Task<Proto.ApplyEditsResponse?> RecordKeyedOutcomeAsync(
        KeyedEditOutcome outcome,
        CancellationToken cancellationToken)
    {
        var (keyedEdit, application, response) = outcome;
        var fingerprint = outcome.Fingerprint;
        // Another node's receipt already owned this scope, so this attempt was rolled back.
        if (application.SupersededByExistingReceipt)
        {
            return await ReplayCommittedReceiptAsync(keyedEdit, fingerprint).ConfigureAwait(false);
        }

        // An unknown commit is not a clean failure: keep the key from running again unless
        // the receipt from that same transaction is readable.
        if (IsAmbiguousCommit(application.Result))
        {
            return await ReadCommittedOrRetainAmbiguousAsync(keyedEdit, fingerprint, cancellationToken).ConfigureAwait(false);
        }

        if (application.ReceiptDurable || !CommittedNothing(application.Result))
        {
            keyedEdit.Complete(response, fingerprint);
            return null;
        }

        // This attempt changed nothing and left no receipt. A same-key duplicate on another
        // node can fail it on the rows themselves, by a conflict, a deadlock or a stale
        // precondition, and commit first. If it did, its receipt is the outcome of this key.
        var committed = await keyedEdit.ReadCommittedAsync(cancellationToken).ConfigureAwait(false);
        if (committed.OutcomeUnknown)
        {
            keyedEdit.RetainAmbiguous();
            throw OutcomeMayHaveCommitted();
        }

        if (committed.Response is null)
        {
            keyedEdit.CompleteUncommitted(response, fingerprint);
        }
        else
        {
            EnsureEditFingerprint(committed.RequestFingerprint, fingerprint);
        }

        return committed.Response;
    }

    private static bool CommittedNothing(FeatureEditResult result)
        => result.WasRolledBack || result.CreatedCount + result.UpdatedCount + result.DeletedCount == 0;

    private static async Task<Proto.ApplyEditsResponse> ReplayCommittedReceiptAsync(
        GrpcApplyEditsReceipts.Entry keyedEdit, string fingerprint)
        => await ReadCommittedOrRetainAmbiguousAsync(keyedEdit, fingerprint, CancellationToken.None).ConfigureAwait(false)
            ?? throw OutcomeMayHaveCommitted();

    // The receipt that owns the key decides the outcome only for the request it was written for.
    private static async Task<Proto.ApplyEditsResponse?> ReadCommittedOrRetainAmbiguousAsync(
        GrpcApplyEditsReceipts.Entry keyedEdit,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        GrpcApplyEditsReceipts.DurableEditReceipt committed;
        try
        {
            committed = await keyedEdit.ReadCommittedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            keyedEdit.RetainAmbiguous();
            throw;
        }

        if (committed.Response is null)
        {
            keyedEdit.RetainAmbiguous();
        }
        else
        {
            EnsureEditFingerprint(committed.RequestFingerprint, fingerprint);
        }

        return committed.Response;
    }

    private readonly record struct KeyedEditOutcome(
        GrpcApplyEditsReceipts.Entry KeyedEdit,
        FeatureEditApplication Application,
        Proto.ApplyEditsResponse Response)
    {
        internal required string Fingerprint { get; init; }
    }

    internal const string EditConflictErrorCode = "edit_conflict";
    internal const string CommitOutcomeUnknownErrorCode = "commit_outcome_unknown";

    private static RpcException OutcomeMayHaveCommitted() => CommitOutcomeUnknown(
        "A previous attempt with this idempotency key may have committed and will not be executed again.");

    private static RpcException CommitOutcomeUnknown(string detail) => new(
        new Status(StatusCode.Aborted, detail),
        new Metadata { { BackpressureMetadata.ErrorCodeKey, CommitOutcomeUnknownErrorCode } });

    private static bool IsAmbiguousCommit(FeatureEditResult result)
    {
        if (result.WasRolledBack || result.CreatedCount + result.UpdatedCount + result.DeletedCount > 0)
        {
            return false;
        }

        return HasUnknownCommit(result.CreateResults)
            || HasUnknownCommit(result.UpdateResults)
            || HasUnknownCommit(result.DeleteResults);
    }

    private static bool HasUnknownCommit(ImmutableArray<EditOperationResult> results)
        => !results.IsDefaultOrEmpty && results.Any(static result => result.IsCommitOutcomeUnknown);

    // The router and graph provider are resolved per request, as the FeatureServer handlers
    // do, so the service stays within the architecture collaborator ceiling.
    private async Task<IFeatureReader> ResolveReaderAsync(
        GrpcLayerContext layer,
        FeatureProviderReadOperation operation,
        IServiceProvider requestServices,
        CancellationToken cancellationToken)
    {
        var providerQueryRouter = requestServices.GetService<FeatureProviderQueryRouter>();
        if (providerQueryRouter is null || layer.Snapshot is null)
        {
            return _featureReader;
        }

        return await providerQueryRouter.ResolveReaderAsync(
            layer.Snapshot,
            layer.Service,
            layer.Resource,
            layer.Publication,
            layer.StorageLayerId,
            operation,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<IStreamingFeatureStore?> ResolveStreamingStoreAsync(
        GrpcLayerContext layer, IServiceProvider requestServices, CancellationToken cancellationToken)
    {
        var reader = await ResolveReaderAsync(layer, FeatureProviderReadOperation.Query, requestServices,
            cancellationToken).ConfigureAwait(false);
        return requestServices.GetService<FeatureProviderQueryRouter>() is null
            && requestServices.GetService<IMetadataV2GraphProvider>() is null
            ? _streamingFeatureStore
            : reader as IStreamingFeatureStore;
    }

    // A row hidden by row-level security is rejected rather than edited, because the edit statement has no row-level predicate.
    [RequiresPublishedLayerScope]
    private async Task<VisibleEditTargets> EnsureEditTargetsVisibleAsync(
        PreparedGrpcEdit edit,
        FeatureEditBatch editBatch,
        CancellationToken cancellationToken)
    {
        var storageLayerId = edit.Call.Layer.StorageLayerId;
        if (editBatch.Updates.IsDefaultOrEmpty && editBatch.Deletes.IsDefaultOrEmpty)
        {
            return new VisibleEditTargets(editBatch, new Dictionary<long, Feature>());
        }

        // Collect distinct target objectids across updates and deletes; a single hidden/missing
        // target fails the whole batch closed.
        var targets = new HashSet<long>();
        if (!editBatch.Updates.IsDefaultOrEmpty)
        {
            var invalidUpdates = edit.InvalidUpdates;
            targets.UnionWith(editBatch.Updates.Where((_, index) => !invalidUpdates.Contains(index)).Select(static update => update.Id));
        }

        if (!editBatch.Deletes.IsDefaultOrEmpty)
        {
            targets.UnionWith(editBatch.Deletes);
        }

        var storedById = new Dictionary<long, Feature>(targets.Count);
        foreach (var objectId in targets)
        {
            var existing = await _featureReader
                .GetAsync(storageLayerId, objectId, cancellationToken)
                .ConfigureAwait(false);
            if (existing is null)
            {
                if (edit.Call.Request.RollbackOnFailure)
                {
                    throw new RpcException(new Status(
                        StatusCode.NotFound,
                        $"Feature with objectid {objectId} was not found."));
                }

                continue;
            }

            storedById[objectId] = existing.Value;
        }

        var missingRows = edit.Call.Request.RollbackOnFailure
            ? []
            : FindMissingTargetRejections(editBatch, edit.InvalidUpdates, storedById);

        return new VisibleEditTargets(BuildVisibleEditBatch(editBatch, storedById), storedById)
        {
            MissingRows = missingRows,
        };
    }

    private static FeatureEditBatch BuildVisibleEditBatch(
        FeatureEditBatch editBatch,
        Dictionary<long, Feature> storedById)
    {
        var mergedUpdates = ImmutableArray.CreateBuilder<Feature>(editBatch.Updates.Length);
        var preconditions = ImmutableArray.CreateBuilder<FeatureEditPrecondition>();
        var guarded = new HashSet<long>();
        if (!editBatch.Preconditions.IsDefaultOrEmpty)
        {
            foreach (var existing in editBatch.Preconditions)
            {
                preconditions.Add(existing);
                guarded.Add(existing.ObjectId);
            }
        }

        foreach (var update in editBatch.Updates)
        {
            mergedUpdates.Add(storedById.TryGetValue(update.Id, out var stored)
                ? MergePartialUpdate(update, stored)
                : update);
        }

        AddSnapshotPreconditions(preconditions, guarded, storedById);

        return editBatch with
        {
            Updates = mergedUpdates.MoveToImmutable(),
            // Count is not known up front, so this builder cannot use MoveToImmutable.
            Preconditions = preconditions.ToImmutable()
        };
    }

    // Both update and delete rules read these snapshots. Bind each target to the row
    // the writer will lock so a concurrent change cannot bypass the validation.
    private static void AddSnapshotPreconditions(
        ImmutableArray<FeatureEditPrecondition>.Builder preconditions,
        HashSet<long> guarded,
        Dictionary<long, Feature> storedById)
    {
        foreach (var stored in storedById.Values)
        {
            if (!guarded.Add(stored.Id))
            {
                continue;
            }

            preconditions.Add(new FeatureEditPrecondition
            {
                ObjectId = stored.Id,
                ExpectedStateToken = FeatureStateToken.FromReadSnapshot(stored),
                MaskedFields = stored.EditValidationAttributes is { } full
                    ? full.Keys.Except(stored.Attributes.Keys, StringComparer.OrdinalIgnoreCase).ToImmutableArray()
                    : ImmutableArray<string>.Empty
            });
        }
    }

    private static List<FeatureEditHookRejection> FindMissingTargetRejections(
        FeatureEditBatch editBatch,
        HashSet<int> invalidUpdates,
        Dictionary<long, Feature> storedById)
    {
        var missing = new List<FeatureEditHookRejection>();
        for (var index = 0; index < editBatch.Updates.Length; index++)
        {
            var objectId = editBatch.Updates[index].Id;
            if (!invalidUpdates.Contains(index) && !storedById.ContainsKey(objectId))
            {
                missing.Add(new(FeatureEditOperationKind.Update, index, $"Feature with objectid {objectId} was not found."));
            }
        }

        for (var index = 0; index < editBatch.Deletes.Length; index++)
        {
            var objectId = editBatch.Deletes[index];
            if (!storedById.ContainsKey(objectId))
            {
                missing.Add(new(FeatureEditOperationKind.Delete, index, $"Feature with objectid {objectId} was not found."));
            }
        }

        return missing;
    }

    // Omitted geometry keeps the stored geometry because there is no protobuf signal for clearing it, and omitted attributes are merged from the locked row.
    private static Feature MergePartialUpdate(Feature update, Feature stored)
        => update with
        {
            Geometry = update.Geometry ?? stored.Geometry,
            PreserveOmittedMaskedAttributes = true
        };

    private Task InvalidateEditedLayerAsync(GrpcLayerContext layer, FeatureEditResult committed)
        => committed.CreateResults.Concat(committed.UpdateResults).Concat(committed.DeleteResults).Any(row => row.IsSuccess)
            ? _mutationEventService.InvalidatePublishedLayerAsync(layer.Publication, layer.StorageLayerId)
            : Task.CompletedTask;

    private async Task PublishFeatureChangeEventsAsync(
        string serviceId,
        int layerId,
        GrpcLayerContext layer,
        FeatureEditBatch editBatch,
        FeatureEditResult editResult,
        ServerCallContext context)
    {
        var requestId = context.GetHttpContext().TraceIdentifier;
        // GrpcConversionHelpers builds WKB through a default GeometryFactory that does
        // not embed SRID metadata. Thread the validated layer SRID through so the
        // enrichment can still emit geometry/geometryCrs to streaming subscribers.
        var layerSrid = layer.SpatialReference.ToSrid();

        for (var i = 0; i < editResult.CreateResults.Length; i++)
        {
            var r = editResult.CreateResults[i];
            if (r.IsSuccess && r.ObjectId.HasValue)
            {
                var hasGeometry = i < editBatch.Creates.Length && editBatch.Creates[i].Geometry != null;
                await _mutationEventService.PublishAsync(
                    context.GetHttpContext(),
                    layerId,
                    r.ObjectId.Value,
                    "create",
                    HonuaTelemetry.Protocols.Grpc,
                    CancellationToken.None,
                    mutationFeature: i < editBatch.Creates.Length ? editBatch.Creates[i] : null,
                    serviceId: serviceId,
                    requestId: requestId,
                    geometryChanged: hasGeometry,
                    layerSrid: layerSrid).ConfigureAwait(false);
            }
        }

        for (var i = 0; i < editResult.UpdateResults.Length; i++)
        {
            var r = editResult.UpdateResults[i];
            if (r.IsSuccess && r.ObjectId.HasValue)
            {
                var hasGeometry = i < editBatch.Updates.Length && editBatch.Updates[i].Geometry != null;
                await _mutationEventService.PublishAsync(
                    context.GetHttpContext(),
                    layerId,
                    r.ObjectId.Value,
                    "update",
                    HonuaTelemetry.Protocols.Grpc,
                    CancellationToken.None,
                    mutationFeature: i < editBatch.Updates.Length ? editBatch.Updates[i] : null,
                    serviceId: serviceId,
                    requestId: requestId,
                    geometryChanged: hasGeometry,
                    layerSrid: layerSrid).ConfigureAwait(false);
            }
        }

        foreach (var r in editResult.DeleteResults.Where(r => r.IsSuccess && r.ObjectId.HasValue))
        {
            // The Where clause above already guarantees ObjectId.HasValue, but the compiler
            // can't propagate that narrowing across the LINQ lambda boundary back into this loop.
            await _mutationEventService.PublishAsync(
                context.GetHttpContext(),
                layerId,
                r.ObjectId!.Value,
                "delete",
                HonuaTelemetry.Protocols.Grpc,
                CancellationToken.None,
                serviceId: serviceId,
                requestId: requestId,
                layerSrid: layerSrid).ConfigureAwait(false);
        }
    }

    private static Dictionary<string, IReadOnlyList<bool>>? BuildPerOperationGeometryChanged(FeatureEditBatch editBatch)
    {
        if (editBatch.Creates.IsDefaultOrEmpty && editBatch.Updates.IsDefaultOrEmpty && editBatch.Deletes.IsDefaultOrEmpty)
        {
            return null;
        }

        var result = new Dictionary<string, IReadOnlyList<bool>>(StringComparer.Ordinal);
        if (!editBatch.Creates.IsDefaultOrEmpty)
        {
            result["create"] = editBatch.Creates.Select(static f => f.Geometry is { Length: > 0 }).ToImmutableArray();
        }
        if (!editBatch.Updates.IsDefaultOrEmpty)
        {
            result["update"] = editBatch.Updates.Select(static f => f.Geometry is { Length: > 0 }).ToImmutableArray();
        }
        if (!editBatch.Deletes.IsDefaultOrEmpty)
        {
            result["delete"] = Enumerable.Repeat(false, editBatch.Deletes.Length).ToImmutableArray();
        }
        return result;
    }

    private async Task<GrpcLayerContext> ValidateGrpcLayerAsync(
        string serviceId,
        int layerId,
        CancellationToken cancellationToken)
    {
        var validation = await _resourceValidator.ValidateServiceLayerV2Async(
            serviceId, layerId, cancellationToken).ConfigureAwait(false);

        if (!validation.IsValid)
        {
            throw new RpcException(new Status(
                validation.ErrorCode == ResourceValidationError.NotFound
                    ? StatusCode.NotFound
                    : StatusCode.InvalidArgument,
                validation.ErrorMessage ?? "Resource validation failed"));
        }

        var triple = validation.Resource;
        var service = triple.Service;
        if (!ServiceProtocols.IsProtocolEnabled(service, triple.Publication, GrpcProtocolName))
        {
            throw new RpcException(new Status(StatusCode.NotFound, "Grpc is not enabled for this service."));
        }

        // The request addresses the layer by its service-local index; the feature
        // reader/writer boundary is keyed on the storage-layer handle. Validation
        // resolves that handle from the same snapshot as the authorized resource;
        // fetching current metadata again could race a publication rebind.
        var storageLayerId = triple.StorageLayerId;
        if (!storageLayerId.HasValue)
        {
            throw new RpcException(new Status(
                StatusCode.NotFound,
                $"Layer {layerId} is not bound to feature storage."));
        }

        return CreateLayerContext(service, triple.Publication, triple.Resource, storageLayerId.Value, triple.Snapshot);
    }

    private static GrpcLayerContext CreateLayerContext(
        MetadataV2Service service,
        MetadataV2Layer publication,
        MetadataV2Object resource,
        int storageLayerId,
        MetadataV2GraphSnapshot? snapshot)
    {
        var spatialReference = ToSpatialReference(resource);
        var geometryType = resource.ReadGeometryType();
        var attributeFields = resource.SchemaFields
            .Where(static field => !field.Hidden && field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .ToArray();
        var objectIdFieldName = resource.FindPrimaryIdField()?.Name ?? "objectid";

        return new GrpcLayerContext(
            service,
            publication,
            resource,
            storageLayerId,
            snapshot,
            spatialReference,
            geometryType,
            attributeFields,
            objectIdFieldName,
            resource.SchemaFields.Where(field => field.Hidden)
                .Select(field => field.Name).ToImmutableHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private static SpatialReference ToSpatialReference(MetadataV2Object resource)
    {
        var srid = resource.ReadSrid();
        return srid.HasValue ? SpatialReference.Create(srid.Value) : SpatialReference.WGS84;
    }

    private static GrpcConversionHelpers.ProtoFeatureConversionOptions BuildFeatureConversionOptions(
        Proto.QueryFeaturesRequest request,
        QueryContext queryContext,
        string pkField)
    {
        return new GrpcConversionHelpers.ProtoFeatureConversionOptions
        {
            IncludeGeometry = queryContext.ReturnGeometry,
            GeometryLimits = queryContext.GeometryLimits,
            ObjectIdFieldName = queryContext.Query.Distinct ? null : pkField,
            HiddenFields = queryContext.AttributeHiddenFields,
            ExactFieldTypes = queryContext.ExactFieldTypes,
            CoordinateEncoding = request.UsePackedCoordinates
                ? CoordinateEncoding.PackedOrdinates
                : CoordinateEncoding.PerVertex,
            AttributeEncoding = request.UsePositionalAttributes
                ? AttributeEncoding.Positional
                : AttributeEncoding.NamedMap,
            PositionalFields = request.UsePositionalAttributes ? queryContext.ResponseFields : null,
        };
    }

    private static Proto.FeaturePage CreatePage(
        List<Proto.Feature> features,
        GrpcLayerContext layer,
        QueryContext queryContext,
        string pkField,
        bool isFirstPage,
        bool isLastPage)
    {
        var page = new Proto.FeaturePage
        {
            IsLastPage = isLastPage
        };

        if (isFirstPage)
        {
            page.ObjectIdFieldName = pkField;
            page.GlobalIdFieldName = queryContext.GlobalIdField ?? string.Empty;
            page.GeometryType = GrpcConversionHelpers.ToProtoGeometryType(layer.GeometryType);
            page.SpatialReference = GrpcConversionHelpers.ToProtoSpatialReference(queryContext.ResponseSpatialReference);

            foreach (var field in queryContext.ResponseFields)
            {
                page.Fields.Add(GrpcConversionHelpers.ToProtoField(field));
            }
        }

        page.Features.AddRange(features);
        return page;
    }

    private async Task<QueryContext> CreateQueryContextAsync(
        Proto.QueryFeaturesRequest request,
        GrpcLayerContext layer,
        IServiceProvider requestServices,
        CancellationToken cancellationToken,
        bool streaming = false)
    {
        EnsureAggregationNotRequested(request);
        EnsureSelectorCountWithinLimit(request, _maxRecordCount);

        var whereValidation = _queryValidator.ValidateWhereClause(request.Where);
        if (!whereValidation.IsValid)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                whereValidation.ErrorMessage ?? "Invalid where clause."));
        }

        var globalIdField = await VisibleGlobalIdFieldAsync(layer, requestServices, cancellationToken).ConfigureAwait(false);
        var whereFilter = SqlFragmentHelpers.CombineSqlFilters(
            await BindWhereClauseAsync(request.Where, layer.Resource, requestServices, cancellationToken).ConfigureAwait(false),
            await GlobalIdFilterAsync(request, new QueryGlobalIds(layer, requestServices, globalIdField), cancellationToken)
                .ConfigureAwait(false));

        // 0.2.0-alpha.1 retired the int32 result_offset / result_record_count fields in favour of
        // the int64 result_offset_long / result_record_count_long; narrow here so the existing
        // pagination validator keeps owning the range and ordering diagnostics.
        var requestedOffset = request.ResultOffsetLong != 0
            ? GrpcConversionHelpers.NarrowPagination(request.ResultOffsetLong, "result_offset_long")
            : (int?)null;
        var requestedLimit = request.ResultRecordCountLong != 0
            ? GrpcConversionHelpers.NarrowPagination(request.ResultRecordCountLong, "result_record_count_long")
            : (int?)null;
        if (!requestedLimit.HasValue && request.ObjectIds.Count + request.GlobalIds.Count > 0)
        {
            requestedLimit = request.ObjectIds.Count + request.GlobalIds.Count;
        }

        var paginationResult = _queryValidator.ValidateAndNormalizePagination(
            requestedOffset,
            requestedLimit,
            _grpcPaginationValidation);
        if (!paginationResult.IsValid)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                paginationResult.ErrorMessage ?? "Invalid pagination parameters."));
        }

        var pagination = paginationResult.Value!;

        var query = GrpcConversionHelpers.ToFeatureQuery(request, _geometryLimits) with
        {
            SqlFilter = whereFilter,
            SqlFilterSupplementsWhere = request.GlobalIds.Count > 0,
            JsonFields = FeatureQuery.JsonFieldsOf(layer.Resource.SchemaFields),
            SpatialReferenceSrid = layer.SpatialReference.ToSrid(),
            Offset = pagination.Offset,
            // Streaming pages the full result set itself, and ids-only responses carry no
            // exceeded_transfer_limit signal, so neither may inherit the default page size when the
            // caller did not ask for one: FeatureServer returnIdsOnly is likewise unbounded.
            Limit = (streaming || request.ReturnIdsOnly) && !requestedLimit.HasValue ? null : pagination.Limit
        };

        var masked = await MaskedFieldNamesAsync(layer.Resource, requestServices, cancellationToken).ConfigureAwait(false);
        query = query with
        {
            OrderBy = ResolveCallerOrderBy(request.OrderBy, layer.Resource, masked)
        };

        var outputSrid = query.OutputSrid;
        if (request.OutSr != null)
        {
            outputSrid = await ResolveSpatialReferenceSridAsync(request.OutSr, cancellationToken).ConfigureAwait(false);
            if (!outputSrid.HasValue)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid out_sr value."));
            }
        }

        if (query.SpatialFilter.HasValue)
        {
            var spatialFilterSrid = query.SpatialFilter.Value.Srid;
            if (request.SpatialFilter?.SpatialReference != null)
            {
                spatialFilterSrid = await ResolveSpatialReferenceSridAsync(
                    request.SpatialFilter.SpatialReference,
                    cancellationToken).ConfigureAwait(false);
                if (!spatialFilterSrid.HasValue)
                {
                    throw new RpcException(new Status(
                        StatusCode.InvalidArgument,
                        "Invalid spatial_filter.spatial_reference value."));
                }
            }

            query = query with
            {
                SpatialFilter = query.SpatialFilter.Value with
                {
                    Srid = spatialFilterSrid ?? layer.SpatialReference.ToSrid()
                }
            };
        }

        query = query with { OutputSrid = outputSrid };

        var responseSpatialReference = outputSrid.HasValue
            ? BuildResponseSpatialReference(request.OutSr, outputSrid.Value)
            : layer.SpatialReference;

        var schemaFields = layer.AttributeFields.Where(field => !masked.Contains(field.Name)).ToArray();
        var (projected, attributeHiddenFields) = WithGlobalIdField(
            query,
            globalIdField,
            masked.Count == 0
                ? layer.HiddenFields
                : new HashSet<string>(layer.HiddenFields.Concat(masked), StringComparer.OrdinalIgnoreCase));
        return new QueryContext(
            projected,
            responseSpatialReference,
            GrpcConversionHelpers.CreateEffectiveGeometryLimits(
                _geometryLimits, request, outputSrid ?? layer.SpatialReference.ToSrid()),
            request.ReturnGeometry)
        {
            GlobalIdField = globalIdField,
            AttributeHiddenFields = attributeHiddenFields,
            SchemaFields = schemaFields,
            ExactFieldTypes = GrpcTypedValues.BuildExactFieldTypeMap(schemaFields),
            ResponseFields = GrpcConversionHelpers.SelectResponseFields(
                schemaFields, query.OutFields, query.Distinct ? null : layer.ObjectIdFieldName),
        };
    }

    // A where clause that names a hidden or masked field is refused.
    private static async Task<SqlFragment?> BindWhereClauseAsync(
        string? where,
        MetadataV2Object resource,
        IServiceProvider requestServices,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(where))
        {
            return null;
        }

        var filterService = requestServices.GetService<IFilterExpressionService>()
            ?? throw new InvalidOperationException("A where clause requires the shared filter expression service.");

        var maskedFields = await MaskedFieldNamesAsync(resource, requestServices, cancellationToken).ConfigureAwait(false);
        var parse = GeoServicesWhereClause.Parse(filterService, resource.WithSchemaFieldsHidden(maskedFields), where);
        if (!parse.IsSuccess || parse.Expression is null)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                parse.ErrorMessage ?? "Invalid where clause."));
        }

        var expression = parse.Expression;
        try
        {
            FeatureQuerySecurity.ValidateFilterExpression(expression, maskedFields, "where");
        }
        catch (MaskedFieldReferenceException ex)
        {
            var refusal = filterService.Translate(
                expression,
                resource.WithSchemaFieldsHidden(maskedFields).WithoutHiddenSchemaFields());
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                !refusal.IsSuccess ? refusal.ErrorMessage ?? ex.Message : ex.Message));
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }

        // GSR clients send "1=1" for "no filter"; providers already accept it as raw text.
        if (IsConstantTrue(expression))
        {
            return null;
        }

        // Hidden fields are left out of every public read path, so a filter cannot name one either.
        var translation = filterService.Translate(expression, resource.WithoutHiddenSchemaFields());
        if (!translation.IsSuccess)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                translation.ErrorMessage ?? "Invalid where clause."));
        }

        return translation.SqlFilter;
    }

    private static bool IsConstantTrue(FilterExpression expression)
        => expression switch
        {
            Literal { Type: LiteralType.Boolean, Value: true } => true,
            BinaryExpression { Operator: BinaryOperator.Equal, Left: Literal left, Right: Literal right }
                => left.Type == right.Type && Equals(left.Value, right.Value),
            _ => false
        };

    private void EnsureReadOnlyPayloadWithinLimit(Proto.QueryFeaturesRequest request)
    {
        var size = request.CalculateSize();
        if (size > _maxReadOnlyPayloadSize)
        {
            throw new RpcException(new Status(
                StatusCode.ResourceExhausted,
                $"QueryFeatures request payload ({size.ToString(CultureInfo.InvariantCulture)} bytes) exceeds Limits:Query:MaxReadOnlyPayloadSize ({_maxReadOnlyPayloadSize.ToString(CultureInfo.InvariantCulture)} bytes)."));
        }
    }

    private static void EnsureSelectorCountWithinLimit(Proto.QueryFeaturesRequest request, int maxRecordCount)
    {
        var maxSelectors = Math.Min(maxRecordCount, GrpcConversionHelpers.MaxQueryObjectIds);
        var selectorCount = (long)request.ObjectIds.Count + request.GlobalIds.Count;
        if (selectorCount > maxSelectors)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                $"object_ids and global_ids combined cannot exceed {maxSelectors.ToString(CultureInfo.InvariantCulture)} values."));
        }
    }

    private static void EnsureAggregationNotRequested(Proto.QueryFeaturesRequest request)
    {
        // The geospatial.v1 contract defines no aggregate result shape. QueryFeaturesResponse and
        // FeaturePage carry the layer's attribute field definitions and feature rows only, so
        // answering out_statistics/group_by would either invent an unpublished response shape
        // or silently return ordinary features. Refuse until the contract defines one.
        if (request.OutStatistics.Count > 0 || request.GroupBy.Count > 0)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "out_statistics and group_by are not supported by geospatial.v1 feature queries. Use the GeoServices FeatureServer query outStatistics and groupByFieldsForStatistics parameters for aggregates."));
        }
    }

    private static void EnsureStreamingFlagsSupported(Proto.QueryFeaturesRequest request)
    {
        if (request.ReturnCountOnly || request.ReturnIdsOnly || request.ReturnExtentOnly)
        {
            throw new RpcException(new Status(
                StatusCode.InvalidArgument,
                "Streaming queries support feature payloads only. return_count_only, return_ids_only, and return_extent_only are not supported for QueryFeaturesStream."));
        }
    }

    private static SpatialReference BuildResponseSpatialReference(
        Proto.SpatialReference? requestedOutSr,
        int outputSrid)
    {
        var wkid = requestedOutSr?.Wkid is > 0 and var requestedWkid
            && SpatialReferenceExtensions.NormalizeWebMercatorSrid(requestedWkid) == outputSrid
            ? requestedWkid
            : outputSrid;
        var wkt = string.IsNullOrWhiteSpace(requestedOutSr?.Wkt) ? null : requestedOutSr.Wkt;
        return SpatialReference.Create(
            wkid,
            outputSrid,
            vcsWkid: null,
            latestVcsWkid: null,
            wkt: wkt);
    }

    private async Task<int?> ResolveSpatialReferenceSridAsync(Proto.SpatialReference? spatialReference, CancellationToken cancellationToken)
    {
        if (spatialReference == null)
        {
            return null;
        }

        var wkid = GrpcConversionHelpers.TryResolveOutputSrid(spatialReference);
        if (wkid.HasValue)
        {
            return await _spatialReferenceResolver.ResolveSridAsync(
                wkid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                geometrySpatialReference: null,
                cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(spatialReference.Wkt))
        {
            return await _spatialReferenceResolver.ResolveSridAsync(
                spatialReference.Wkt,
                geometrySpatialReference: null,
                cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static void EnrichActivity(string operation, Proto.QueryFeaturesRequest request)
    {
        EnrichActivity(operation, request.ServiceId, request.LayerId);
    }

    private static void EnrichActivity(string operation, string? serviceId, int layerId)
    {
        var activity = System.Diagnostics.Activity.Current;
        if (activity == null)
        {
            return;
        }

        activity.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Grpc);
        activity.SetTag(HonuaTelemetry.Tags.Operation, operation);

        if (!string.IsNullOrWhiteSpace(serviceId))
        {
            activity.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        }

        activity.SetTag(HonuaTelemetry.Tags.LayerId, layerId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task EnsureWriteAccessAsync(
        ServerCallContext context,
        GrpcLayerContext layer,
        FeatureEditBatch editBatch)
    {
        // Match the REST ApplyEdits seam: conversion first establishes the bounded
        // set of requested edit kinds, then every present kind must independently
        // pass the canonical resource data-editor gate before reads, outbox
        // resolution, or writes begin.
        if (!editBatch.Creates.IsEmpty)
        {
            await EnsureOperationAccessAsync(context, layer, AuthorizationOperation.Insert).ConfigureAwait(false);
        }

        if (!editBatch.Updates.IsEmpty)
        {
            await EnsureOperationAccessAsync(context, layer, AuthorizationOperation.Update).ConfigureAwait(false);
        }

        if (!editBatch.Deletes.IsEmpty)
        {
            await EnsureOperationAccessAsync(context, layer, AuthorizationOperation.Delete).ConfigureAwait(false);
        }

        // Preserve the prior authorization ceiling for an empty no-op request.
        if (editBatch.Creates.IsEmpty && editBatch.Updates.IsEmpty && editBatch.Deletes.IsEmpty)
        {
            await EnsureOperationAccessAsync(context, layer, AuthorizationOperation.Update).ConfigureAwait(false);
        }
    }

    private static async Task EnsureOperationAccessAsync(
        ServerCallContext context, GrpcLayerContext layer, AuthorizationOperation operation)
    {
        var httpContext = context.GetHttpContext();
        RememberValidatedSnapshot(httpContext, layer);

        var decision = await ServiceDataEditorAuthorization.EvaluateResourceDataEditorAsync(
            httpContext,
            new ServiceDataEditorAuthorization.ResourceWriteRequest(layer.Resource, layer.Service, operation),
            context.CancellationToken).ConfigureAwait(false);

        ThrowIfAccessDenied(decision);

        var canonicalDecision = await LayerValidationHelpers.EvaluateCanonicalServiceWriteAccessAsync(
            httpContext,
            (new LayerValidationHelpers.CanonicalWriteSource(layer.Publication, layer.Resource, layer.Snapshot), operation),
            context.CancellationToken).ConfigureAwait(false);
        ThrowIfAccessDenied(canonicalDecision);
    }

    private static void RememberValidatedSnapshot(HttpContext httpContext, GrpcLayerContext layer)
    {
        if (layer.Snapshot is not null)
        {
            ValidatedMetadataSnapshot.Remember(httpContext, layer.Resource, layer.Snapshot);
        }
    }

    // An edit kind the publication omits is rejected.
    private static void EnsureDeclaredEditCapabilities(
        MetadataV2Service service,
        MetadataV2Layer publication,
        FeatureEditBatch editBatch)
    {
        Check(!editBatch.Creates.IsDefaultOrEmpty, AuthorizationOperation.Insert);
        Check(!editBatch.Updates.IsDefaultOrEmpty, AuthorizationOperation.Update);
        Check(!editBatch.Deletes.IsDefaultOrEmpty, AuthorizationOperation.Delete);

        void Check(bool present, AuthorizationOperation operation)
        {
            if (present &&
                LayerValidationHelpers.FindUndeclaredEditCapability(service, publication, operation) is { } capability)
            {
                throw new RpcException(new Status(
                    StatusCode.FailedPrecondition,
                    LayerValidationHelpers.DescribeUndeclaredEditCapability(capability)));
            }
        }
    }

    private static void EnsureEditLimits(FeatureEditBatch editBatch, EditLimits editLimits)
    {
        var creates = editBatch.Creates.IsDefault ? 0 : editBatch.Creates.Length;
        var updates = editBatch.Updates.IsDefault ? 0 : editBatch.Updates.Length;
        var deletes = editBatch.Deletes.IsDefault ? 0 : editBatch.Deletes.Length;
        GrpcEditLimits.EnsureWithin(new EditCounts(creates, updates, deletes), editLimits);
    }

    private static async Task EnsureReadAccessAsync(
        ServerCallContext context,
        MetadataV2Service service,
        MetadataV2Object resource)
    {
        var httpContext = context.GetHttpContext();

        // Per-operation RBAC grants are consulted first via the shared
        // seam; the coarse AccessPolicy read evaluation is the no-grant fallback.
        // honua-allow: HN0006b Field-mask refusal is checked below via MaskedFieldNamesAsync, sharing the per-request mask cache.
        var decision = await AccessPolicyHelpers.EvaluateResourceAccessAsync(
            httpContext,
            resource,
            service,
            AuthorizationOperation.Query,
            context.CancellationToken).ConfigureAwait(false);

        ThrowIfAccessDenied(decision);

        try
        {
            await MaskedFieldNamesAsync(resource, httpContext.RequestServices, context.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException)
        {
            ThrowIfAccessDenied(AccessDecision.Forbidden(AccessPolicyHelpers.AccessForbiddenMessage));
        }
    }

    private static void ThrowIfAccessDenied(AccessDecision decision)
    {
        if (decision.IsAllowed)
        {
            return;
        }

        throw new RpcException(new Status(
            decision.RequiresAuthentication ? StatusCode.Unauthenticated : StatusCode.PermissionDenied,
            decision.RequiresAuthentication
                ? AccessPolicyHelpers.AuthRequiredMessage
                : AccessPolicyHelpers.AccessForbiddenMessage));
    }

    private static bool IsGrpcEnabled(MetadataV2Service service)
        => service.Protocols.Any(enabled =>
            string.Equals(enabled, GrpcProtocolName, StringComparison.OrdinalIgnoreCase));

    private readonly record struct QueryContext(
        FeatureQuery Query,
        SpatialReference ResponseSpatialReference,
        GeometryLimits GeometryLimits,
        bool ReturnGeometry)
    {
        // The caller-visible global-ID field, and the attributes kept out of responses.
        public string? GlobalIdField { get; init; }

        public IReadOnlySet<string> AttributeHiddenFields { get; init; } = new HashSet<string>();

        // Attribute fields the caller may see; typed conversion of every returned attribute uses them.
        public IReadOnlyList<MetadataV2Field> SchemaFields { get; init; } = [];

        public IReadOnlyDictionary<string, MetadataV2FieldType>? ExactFieldTypes { get; init; }

        // The fields a response declares: those the caller asked for in out_fields, as FeatureServer does.
        public IReadOnlyList<MetadataV2Field> ResponseFields { get; init; } = [];
    }

    internal readonly record struct GrpcLayerContext(
        MetadataV2Service Service,
        MetadataV2Layer Publication,
        MetadataV2Object Resource,
        int StorageLayerId,
        MetadataV2GraphSnapshot? Snapshot,
        SpatialReference SpatialReference,
        MetadataV2GeometryType GeometryType,
        IReadOnlyList<MetadataV2Field> AttributeFields,
        string ObjectIdFieldName,
        IReadOnlySet<string> HiddenFields);
}
