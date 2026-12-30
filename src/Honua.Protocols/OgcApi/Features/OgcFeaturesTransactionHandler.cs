// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using BatchOperationModel = Honua.Protocols.Ogc.Api.Features.Models.BatchOperation;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesTransactionHandler(
    OgcFeaturesEditDependencies dependencies,
    ILogger<OgcFeaturesTransactionHandler> logger)
{
    private readonly IFeatureReader _featureReader = dependencies?.FeatureReader ?? throw new ArgumentNullException(nameof(dependencies));
    private readonly IFeatureWriter _featureWriter = dependencies.FeatureWriter;
    private readonly ICrsRegistry _crsRegistry = dependencies.CrsRegistry;
    private readonly OgcFeaturesGeometryServices _geometryServices = dependencies.GeometryServices;
    private readonly IEditParameterAdapter<OgcFeaturesEditRequest> _editParameterAdapter = dependencies.EditParameterAdapter;
    private readonly IEditProcessor _editProcessor = dependencies.EditProcessor;
    private readonly IQueryProcessor _queryProcessor = dependencies.QueryProcessor;
    private readonly IETagService _etagService = dependencies.ETagService;
    private readonly FeatureMutationValidator _mutationValidator = dependencies.MutationValidator;
    private readonly FeatureMutationEventService _mutationEventService = dependencies.MutationEventService;
    private readonly ILogger<OgcFeaturesTransactionHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private const string OgcFeaturesProtocolName = "OgcFeatures";

    // Open-protocol feature mutations are Community: no entitlement gate here. The
    // Pro editing gate applies only to the GSR GeoServices FeatureServer write surface.

    public async Task<IResult> HandleBatchOperationAsync(
        string collectionId,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var layerValidation = await LayerValidationHelpers.ValidateCollectionWriteAccessV2Async(
                context, collectionId, cancellationToken: cancellationToken);
            if (!layerValidation.IsValid)
            {
                return layerValidation.ErrorResult!;
            }
            var resource = layerValidation.Resource!;
            var publication = layerValidation.Publication!;
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);

            var (layerId, snapshot, bound, bindingError) = await dependencies.BindAsync(context, layerValidation, cancellationToken)
                .ConfigureAwait(false);
            if (bindingError is not null)
            {
                return bindingError;
            }
            var handler = ReferenceEquals(bound, dependencies) ? this : new OgcFeaturesTransactionHandler(bound, _logger);

            using var activity = HonuaTelemetry.ActivitySource.StartActivity(
                HonuaTelemetry.Activities.FeatureEdit, ActivityKind.Internal);
            activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OgcFeatures);
            activity?.SetTag(HonuaTelemetry.Tags.Operation, "batch");
            activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

            var crsResult = await OgcRequestCrsResolver.TryResolveInputCrsAsync(
                context.Request,
                resource,
                _crsRegistry,
                cancellationToken);
            if (!crsResult.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(context, crsResult.Error ?? "Invalid Content-Crs header.");
            }

            var inputCrs = crsResult.Definition;

            var contentTypeError = OgcFeaturePayloadReader.ValidateJsonContentType(context);
            if (contentTypeError is not null)
            {
                return contentTypeError;
            }

            var (batchRequest, requestErrorResult, requestError) = await ReadBatchRequestAsync(context, cancellationToken);
            if (requestErrorResult is not null)
            {
                return requestErrorResult;
            }

            if (batchRequest == null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, requestError ?? "Invalid batch request payload.");
            }

            const int maxBatchOperations = 1000;
            if (batchRequest.Operations.Count > maxBatchOperations)
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    $"Batch request exceeds maximum of {maxBatchOperations} operations.");
            }

            // Per-operation authorization (BH3-001/BH3-014): the coarse write gate above authorizes
            // any-write; a mixed batch must additionally require the caller to hold each specific
            // operation present in the body. A CREATE item requires Insert, UPDATE requires Update,
            // DELETE requires Delete — so an insert-only grantee cannot slip an update or delete
            // through the batch surface. Each distinct kind is checked once.
            var batchOperationError = await AuthorizeBatchOperationKindsAsync(
                context, resource, layerValidation.Service, publication, batchRequest, cancellationToken).ConfigureAwait(false);
            if (batchOperationError is not null)
            {
                return batchOperationError;
            }

            var preparedBatch = await handler.PrepareBatchOperationsAsync(
                context,
                layerId,
                snapshot,
                layerValidation.Service,
                publication,
                resource,
                batchRequest,
                inputCrs,
                cancellationToken).ConfigureAwait(false);

            List<BatchOperationResult> results;
            long?[]? objectIdsByOperationIndex = null;
            var hasErrors = false;

            if (preparedBatch.ShortCircuitResults is { Count: > 0 })
            {
                results = preparedBatch.ShortCircuitResults;
                hasErrors = true;
            }
            else if (preparedBatch.EditBatch.IsEmpty)
            {
                results = [];
            }
            else
            {
                // Capture per-subrequest request ids in input order so the outbox payload
                // preserves the same correlation that the legacy post-commit publish
                // produced (TraceIdentifier:operationId). The data layer invokes the entry
                // factory once per row, so per-kind queues align with ApplyEditsAsync's
                // create-then-update-then-delete dispatch (or ordered ops when the adapter
                // returns Operations).
                var batchPerOperationRequestIds = BuildBatchPerOperationRequestIds(
                    context.TraceIdentifier,
                    preparedBatch.PreparedOperations,
                    batchRequest.Operations);
                // Build per-row geometry-change flags from prepared operations so Replace-mode
                // batch updates that clear an existing non-null geometry surface the change
                // even when the request body omits Geometry. The fallback inference inside
                // handler.ExecuteEditAsync only sees the request feature's WKB and would under-report.
                var batchPerOperationGeometryChanged = BuildBatchPerOperationGeometryChanged(
                    preparedBatch.PreparedOperations);

                var editResult = await handler.ExecuteEditAsync(
                    context,
                    layerId,
                    resource,
                    new OgcFeaturesEditRequest
                    {
                        Operation = OgcFeaturesEditOperation.Batch,
                        RollbackOnFailure = true,
                        ServiceName = layerValidation.Service?.Metadata.Name,
                        PublicLayerId = publication.LayerIndex,
                        BatchOperations = preparedBatch.PreparedOperations
                            .Select(static operation => new OgcFeaturesBatchEditOperation
                            {
                                Operation = operation.OperationKind switch
                                {
                                    BatchOperationKind.Create => OgcFeaturesEditOperation.Create,
                                    BatchOperationKind.Update => OgcFeaturesEditOperation.Replace,
                                    BatchOperationKind.Delete => OgcFeaturesEditOperation.Delete,
                                    _ => throw new InvalidOperationException($"Unsupported batch operation kind {operation.OperationKind}.")
                                },
                                Feature = operation.Feature,
                                ObjectId = operation.ObjectId,
                                StoredFeature = operation.StoredFeature
                            })
                            .ToImmutableArray()
                    },
                    cancellationToken,
                    perOperationRequestIds: batchPerOperationRequestIds,
                    perOperationGeometryChangedOverride: batchPerOperationGeometryChanged).ConfigureAwait(false);

                objectIdsByOperationIndex = MapBatchObjectIdsByOperationIndex(
                    batchRequest.Operations.Count,
                    preparedBatch.PreparedOperations,
                    editResult);
                results = await handler.MapBatchEditResultsAsync(
                    batchRequest.Operations.Count,
                    layerId,
                    resource,
                    inputCrs,
                    preparedBatch.PreparedOperations,
                    editResult,
                    cancellationToken).ConfigureAwait(false);
                hasErrors = results.Any(result => !result.IsSuccess);
            }

            if (!hasErrors)
            {
                PreparedBatchOperation?[]? preparedOperationsByIndex = null;
                if (!preparedBatch.PreparedOperations.IsDefaultOrEmpty)
                {
                    preparedOperationsByIndex = new PreparedBatchOperation?[batchRequest.Operations.Count];
                    foreach (var preparedOperation in preparedBatch.PreparedOperations)
                    {
                        preparedOperationsByIndex[preparedOperation.Index] = preparedOperation;
                    }
                }

                for (var index = 0; index < results.Count && index < batchRequest.Operations.Count; index++)
                {
                    var operation = batchRequest.Operations[index];
                    var result = results[index];
                    var preparedOperation = preparedOperationsByIndex?[index];
                    if (!TryGetBatchEventOperation(
                            operation,
                            result,
                            preparedOperation,
                            objectIdsByOperationIndex?[index],
                            out var eventOperation,
                            out var objectId))
                    {
                        continue;
                    }

                    // Inline-publish path (active on non-outbox backends). Mirror the per-row
                    // geometry-change formula used by the outbox scope so Replace-mode batch
                    // updates that clear an existing non-null geometry surface the change here
                    // too — a body-less Replace with an existing non-null row should not be
                    // silently published as GeometryChanged=false.
                    var inlineGeometryChanged = preparedOperation is not null
                        && preparedOperation.OperationKind != BatchOperationKind.Delete
                        && (preparedOperation.Feature?.Geometry is { Length: > 0 }
                            || (preparedOperation.OperationKind == BatchOperationKind.Update
                                && preparedOperation.ExistingHadGeometry));
                    try
                    {
                        await handler._mutationEventService.PublishAsync(
                            context,
                            layerId,
                            objectId,
                            eventOperation,
                            HonuaTelemetry.Protocols.OgcFeatures,
                            CancellationToken.None,
                            serviceProtocol: OgcFeaturesProtocolName,
                            requestId: $"{context.TraceIdentifier}:{operation.Id ?? "batch"}",
                            mutationFeature: preparedOperation?.OperationKind == BatchOperationKind.Delete
                                ? null
                                : preparedOperation?.Feature,
                            geometryChanged: inlineGeometryChanged).ConfigureAwait(false);
                    }
                    // Intentionally generic: the edit is already committed, so a publish failure
                    // must not fail the request or stop events for the remaining operations
                    // (mirrors OgcFeaturesCrudHandler.TryPublishFeatureChangeAsync).
                    catch (Exception publishEx) when (publishEx is not OutOfMemoryException)
                    {
                        Log.FeatureChangePublishFailed(_logger, layerId, objectId, publishEx);
                    }
                }
            }

            var response = new BatchOperationResponse
            {
                Results = results,
                HasErrors = hasErrors,
                ProcessedCount = results.Count,
                SuccessCount = results.Count(r => r.IsSuccess)
            };

            var statusCode = hasErrors ? DetermineRolledBackBatchStatus(results) : StatusCodes.Status200OK;
            if (results.Any(result => result.IsSuccess))
            {
                await _mutationEventService.InvalidatePublishedLayerAsync(publication, layerId);
            }
            context.Response.Headers["Content-Crs"] = $"<{inputCrs.Uri}>";
            RecordBatchOutcome(activity, collectionId, (response, statusCode));
            return Results.Json(response, OgcJsonContext.Default.BatchOperationResponse, statusCode: statusCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ValidationException ex)
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateValidationError(context, ex);
        }
        catch (ResourceAccessDeniedException ex)
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (Exception ex) when (ex is NotSupportedException || ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure must map to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.BatchTransactionFailed(_logger, collectionId, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while processing the batch operation.");
        }
    }

    private void RecordBatchOutcome(
        Activity? activity,
        string collectionId,
        (BatchOperationResponse Response, int StatusCode) outcome)
    {
        if (!outcome.Response.HasErrors)
        {
            HonuaTelemetry.SetSuccess(activity, outcome.Response.SuccessCount);
            return;
        }

        HonuaTelemetry.SetError(activity);
        if (outcome.StatusCode >= StatusCodes.Status500InternalServerError)
        {
            Log.BatchTransactionFailedStatus(_logger, collectionId, outcome.StatusCode);
        }
    }

    private static async Task<IResult?> AuthorizeBatchOperationKindsAsync(
        HttpContext context,
        MetadataV2Object resource,
        MetadataV2Service? service,
        MetadataV2Layer publication,
        BatchRequest batchRequest,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<AuthorizationOperation>();
        foreach (var item in batchRequest.Operations)
        {
            if (string.IsNullOrWhiteSpace(item.Type))
            {
                continue;
            }

            AuthorizationOperation? operation = item.Type.ToUpperInvariant() switch
            {
                "CREATE" => AuthorizationOperation.Insert,
                "UPDATE" => AuthorizationOperation.Update,
                "DELETE" => AuthorizationOperation.Delete,
                _ => null,
            };

            if (operation is not { } op || !seen.Add(op))
            {
                continue;
            }

            var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, resource, op, service, cancellationToken).ConfigureAwait(false);
            if (accessError is not null)
            {
                return accessError;
            }

            var error = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                context, resource, service, op, cancellationToken).ConfigureAwait(false);
            if (error is not null)
            {
                return error;
            }

            // The single-feature surfaces get this from ValidateCollectionWriteAccessV2Async,
            // which is called here without a specific operation because a batch body may mix
            // kinds. Each distinct kind present must still be declared by the publication,
            // otherwise the batch surface accepts edits the collection never advertised.
            if (service is not null)
            {
                var capability = op switch
                {
                    AuthorizationOperation.Insert => MetadataV2EditCapabilities.Create,
                    AuthorizationOperation.Update => MetadataV2EditCapabilities.Update,
                    _ => MetadataV2EditCapabilities.Delete
                };
                var capabilityError = LayerValidationHelpers.ValidateDeclaredEditCapability(
                    context, service, publication, capability);
                if (capabilityError is not null)
                {
                    return capabilityError;
                }
            }
        }

        return null;
    }

    internal sealed record UpdateTarget(
        LayerValidationHelpers.MetadataV2ValidationResult Validation,
        (int LayerId, OgcFeatureIdentifierResolver.ResolvedFeature Feature) Storage,
        OgcFeaturesTransactionHandler Handler);

    internal sealed record UpdateResponse(HttpContext Context, string CollectionId, CrsDefinition Crs)
    {
        internal bool GeometryChanged { get; init; }
        internal Activity? Activity { get; init; }
    }

    private async Task<(UpdateTarget? Target, IResult? Error)> ResolveUpdateTargetAsync(
        HttpContext context, (string Collection, string Feature, string LeaseOperation) ids, CancellationToken cancellationToken)
    {
        var validation = await LayerValidationHelpers.ValidateCollectionWriteAccessV2Async(
            context, ids.Collection, operation: AuthorizationOperation.Update, cancellationToken: cancellationToken);
        if (!validation.IsValid)
        {
            return (null, validation.ErrorResult!);
        }

        var (layerId, snapshot, bound, error) = await dependencies.BindAsync(context, validation, cancellationToken);
        if (error is not null)
        {
            return (null, error);
        }
        var handler = ReferenceEquals(bound, dependencies) ? this : new OgcFeaturesTransactionHandler(bound, _logger);
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(validation.Publication);
        var feature = await OgcFeatureIdentifierResolver.ResolveAsync(
            bound.FeatureReader, _queryProcessor, snapshot, validation.Publication!, validation.Resource!,
            ids.Feature, requireEditSnapshot: true, cancellationToken).ConfigureAwait(false);
        if (feature is not { } row)
        {
            return (null, StandardErrorHelpers.CreateNotFound(context, $"Feature '{ids.Feature}' not found."));
        }
        var locked = await OgcFeatureLockGuard.RejectIfLockedAsync(
            context, validation.Service, validation.Publication!, layerId, row.ObjectId, ids.LeaseOperation, cancellationToken)
            .ConfigureAwait(false);
        return locked is null ? (new UpdateTarget(validation, (layerId, row), handler), null) : (null, locked);
    }

    private static Activity? StartUpdateActivity(string operation, int layerId)
    {
        var activity = HonuaTelemetry.ActivitySource.StartActivity(HonuaTelemetry.Activities.FeatureEdit, ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.OgcFeatures);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, operation);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);
        return activity;
    }

    [RequiresPublishedLayerScope]
    internal async Task<IResult> CompleteUpdateAsync(UpdateTarget target, UpdateResponse response, CancellationToken cancellationToken)
    {
        var (layerId, row) = target.Storage;
        var resource = target.Validation.Resource!;
        await _mutationEventService.InvalidatePublishedLayerAsync(target.Validation.Publication!, layerId);
        var updated = await CommittedEditReadback.ReadOrFallbackAsync(
            () => _featureReader.GetAsync(layerId, row.ObjectId, cancellationToken), null).ConfigureAwait(false);
        await PublishUpdateMutationAsync(target, response, updated).ConfigureAwait(false);
        HonuaTelemetry.SetSuccess(response.Activity);
        var hasQueryAccess = await AccessPolicyHelpers.IsResourceAccessibleAsync(
            response.Context, resource, target.Validation.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false);
        var visibleResource = hasQueryAccess
            ? await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(response.Context, resource, cancellationToken).ConfigureAwait(false)
            : null;
        return visibleResource is null || updated is not { } stored
            ? Results.NoContent()
            : await BuildUpdateGeoJsonResultAsync((target, response), (visibleResource, stored), cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishUpdateMutationAsync(UpdateTarget target, UpdateResponse response, Feature? updated)
    {
        var (layerId, row) = target.Storage;
        try
        {
            await _mutationEventService.PublishAsync(response.Context, layerId, row.ObjectId, "update",
                HonuaTelemetry.Protocols.OgcFeatures, CancellationToken.None, mutationFeature: updated,
                serviceProtocol: OgcFeaturesProtocolName, geometryChanged: response.GeometryChanged).ConfigureAwait(false);
        }
        catch (Exception publishEx) when (publishEx is not OutOfMemoryException)
        {
            Log.FeatureChangePublishFailed(_logger, layerId, row.ObjectId, publishEx);
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<IResult> BuildUpdateGeoJsonResultAsync(
        (UpdateTarget Target, UpdateResponse Response) call,
        (MetadataV2Object Resource, Feature Stored) payload,
        CancellationToken cancellationToken)
    {
        var (target, response) = call;
        var (context, collectionId, crs) = response;
        var projected = await CommittedEditReadback.ReadOrFallbackAsync(
            () => OgcFeaturesResponseHelpers.LoadFeatureForResponseAsync(
                _featureReader, target.Storage.LayerId, payload.Resource, target.Storage.Feature.ObjectId, crs, cancellationToken),
            null).ConfigureAwait(false);
        if (projected is not { } projectedFeature)
        {
            return Results.NoContent();
        }

        var links = OgcFeaturesUtilities.BuildFeatureLinks(context.Request, collectionId,
            OgcFeatureIdentifierResolver.FormatPublicId(projectedFeature, payload.Resource), MediaTypes.GeoJson, crs.Uri);
        context.Response.Headers.ETag = OgcFeatureEntityTag.Compute(payload.Stored, _etagService, payload.Resource);
        context.Response.Headers["Content-Crs"] = $"<{crs.Uri}>";
        var feature = ToOgcFeature(projectedFeature, payload.Resource, crs.AxisOrder, links);
        return Results.Json(feature, OgcJsonContext.Default.GeoJsonFeature, contentType: MediaTypes.GeoJson);
    }

    public async Task<IResult> HandleReplaceFeatureAsync(
        string collectionId,
        string featureId,
        string? ifMatch,
        HttpContext context,
        CancellationToken cancellationToken,
        string? ifNoneMatch = null)
    {
        try
        {
            var (target, targetError) = await ResolveUpdateTargetAsync(context, (collectionId, featureId, "replace"), cancellationToken);
            if (targetError is not null)
            {
                return targetError;
            }
            var (layerValidation, (layerId, row), handler) = target!;
            var resource = layerValidation.Resource!;
            var publication = layerValidation.Publication!;
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
            var (objectId, existing) = row;
            using var activity = StartUpdateActivity("replace", layerId);
            var expectedFeatureId = OgcFeatureIdentifierResolver.FormatPublicId(existing, resource);

            // Check if feature exists and validate ETag preconditions if provided. The pre-check gives
            // a fast 412 without parsing/validating the payload; the canonical state token
            // computed from the same snapshot is re-validated by the feature writer inside
            // the write transaction so a concurrent commit between this check and the
            // write cannot be silently overwritten (TOCTOU).
            string? expectedStateToken = null;
            var preconditionInput = new OgcFeatureEntityTag.PreconditionInput
            {
                Existing = existing,
                Resource = resource,
                IfMatch = ifMatch,
                IfNoneMatch = ifNoneMatch
            };
            if (OgcFeatureEntityTag.ValidatePreconditions(context, preconditionInput, _etagService) is { } preconditionFailure)
            {
                return preconditionFailure;
            }

            if (!string.IsNullOrWhiteSpace(ifMatch) || !string.IsNullOrWhiteSpace(ifNoneMatch) || !string.IsNullOrWhiteSpace(context.Request.Headers.IfNoneMatch.ToString()))
            {
                expectedStateToken = FeatureStateToken.FromReadSnapshot(existing);
            }

            var contentTypeError = OgcFeaturePayloadReader.ValidateFeatureContentType(context);
            if (contentTypeError is not null)
            {
                return contentTypeError;
            }

            var (requestFeature, requestErrorResult, requestError) =
                await OgcFeaturePayloadReader.ReadGeoJsonFeatureAsync(context, cancellationToken);
            if (requestErrorResult is not null)
            {
                return requestErrorResult;
            }

            if (requestFeature == null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, requestError ?? "Invalid GeoJSON payload.");
            }

            var payloadFeatureId = OgcFeatureIdentifierResolver.FormatPayloadId(requestFeature.Id);
            if (payloadFeatureId is not null &&
                !string.Equals(payloadFeatureId, expectedFeatureId, StringComparison.Ordinal))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Payload feature ID '{payloadFeatureId}' does not match route feature ID '{featureId}'.");
            }

            var payloadPublicId = OgcFeatureIdentifierResolver.FormatPayloadPublicId(requestFeature.Properties, resource);
            if (payloadPublicId is not null &&
                !string.Equals(payloadPublicId, expectedFeatureId, StringComparison.Ordinal))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Payload public feature ID '{payloadPublicId}' does not match route feature ID '{featureId}'.");
            }
            requestFeature = PrepareReplacement(requestFeature, resource, existing);

            var buildResult = await OgcFeatureMutationHelpers.TryBuildFeatureAsync(
                context.Request,
                resource,
                requestFeature,
                _crsRegistry,
                _geometryServices,
                _mutationValidator,
                objectId,
                isUpdate: true,
                cancellationToken);
            if (!buildResult.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    buildResult.ErrorMessage ?? "Invalid feature payload.");
            }

            var inputCrs = buildResult.InputCrs!.Value;
            var feature = buildResult.Feature
                ?? throw new InvalidOperationException("Feature build result was missing the feature payload.");
            if (EditProcessor.DescribeReplaceAttributeRejection(resource, feature.Attributes) is { } missingRequiredError)
            {
                return StandardErrorHelpers.CreateBadRequest(context, missingRequiredError);
            }

            try
            {
                // Replace overwrites the existing row entirely; flag the geometry change
                // when either the existing row or the replacement carries geometry so a
                // body-less Replace that clears a non-null geometry surfaces the cleared
                // state to consumers. Only null-to-null replace stays false.
                var geometryChangedForReplace = existing.Geometry is { Length: > 0 }
                    || feature.Geometry is { Length: > 0 };
                var editResult = await handler.ExecuteEditAsync(
                    context,
                    layerId,
                    resource,
                    new OgcFeaturesEditRequest
                    {
                        Operation = OgcFeaturesEditOperation.Replace,
                        Feature = feature,
                        ObjectId = objectId,
                        IfMatch = ifMatch,
                        ExpectedStateToken = expectedStateToken,
                        ServiceName = layerValidation.Service?.Metadata.Name,
                        PublicLayerId = publication.LayerIndex
                    },
                    cancellationToken,
                    geometryChangedOverride: geometryChangedForReplace);
                var updateResult = editResult.UpdateResults.FirstOrDefault();
                if (!updateResult.IsSuccess)
                {
                    if (updateResult.IsPreconditionFailure)
                    {
                        return CreateConcurrentUpdateResult(updateResult.PreconditionFailureFeature, (ifMatch, ResolveEffectiveIfNoneMatch(context, ifNoneMatch)), resource);
                    }

                    if (IsNotFound(updateResult))
                    {
                        Log.ReplaceFeatureNotFound(_logger, collectionId, featureId);
                        return StandardErrorHelpers.CreateNotFound(context, $"Feature '{featureId}' not found.");
                    }

                    return OgcFeatureEditFailureMapper.ToResult(
                        context, updateResult, "An error occurred while replacing the feature.");
                }

                return await handler.CompleteUpdateAsync(target!, new UpdateResponse(context, collectionId, inputCrs)
                {
                    Activity = activity,
                    GeometryChanged = geometryChangedForReplace
                }, cancellationToken);
            }
            catch (ResourceConflictException ex)
            {
                Log.ReplaceFeatureConflict(_logger, collectionId, featureId);
                HonuaTelemetry.RecordException(Activity.Current, ex);
                return StandardErrorHelpers.CreateFromException(context, ex);
            }
            catch (ResourceNotFoundException)
            {
                Log.ReplaceFeatureNotFound(_logger, collectionId, featureId);
                HonuaTelemetry.RecordException(Activity.Current, new ResourceNotFoundException($"Feature '{featureId}' not found."));
                return StandardErrorHelpers.CreateNotFound(context, $"Feature '{featureId}' not found.");
            }
            catch (InvalidOperationException ex)
            {
                Log.ReplaceFeatureFailed(_logger, collectionId, ex);
                HonuaTelemetry.RecordException(Activity.Current, ex);
                return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while replacing the feature.");
            }
            catch (ArgumentException ex)
            {
                Log.ReplaceFeatureInvalidPayload(_logger, collectionId, featureId, ex.Message);
                HonuaTelemetry.RecordException(Activity.Current, ex);
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid feature payload.");
            }
            catch (NotSupportedException ex)
            {
                HonuaTelemetry.RecordException(Activity.Current, ex);
                return StandardErrorHelpers.CreateFromException(context, ex);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ValidationException ex)
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateValidationError(context, ex);
        }
        catch (ResourceAccessDeniedException ex)
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (Exception ex) when (ex is NotSupportedException || ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure not already handled by the specific catches above must map
        // to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.ReplaceFeatureFailed(_logger, collectionId, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while replacing the feature.");
        }
    }

    private static string? ResolveEffectiveIfNoneMatch(HttpContext context, string? ifNoneMatch)
        => string.IsNullOrWhiteSpace(ifNoneMatch)
            ? context.Request.Headers.IfNoneMatch.ToString()
            : ifNoneMatch;

    private IResult CreateConcurrentUpdateResult(
        Feature? current,
        (string? IfMatch, string? IfNoneMatch) preconditions,
        MetadataV2Object resource)
    {
        var currentETag = current.HasValue
            ? OgcFeatureEntityTag.Compute(current.Value, _etagService, resource)
            : null;
        if (!string.IsNullOrWhiteSpace(preconditions.IfMatch) &&
            (currentETag is null || !OgcFeatureEntityTag.MatchesEntityOrRepresentation(preconditions.IfMatch, currentETag, _etagService)))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status412PreconditionFailed,
                title: "Precondition Failed",
                detail: "The resource has been modified since the provided ETag.");
        }

        if (!string.IsNullOrWhiteSpace(preconditions.IfNoneMatch) &&
            currentETag is not null &&
            OgcFeatureEntityTag.MatchesEntityOrRepresentation(preconditions.IfNoneMatch, currentETag, _etagService, allowWeak: true))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status412PreconditionFailed,
                title: "Precondition Failed",
                detail: "The resource matches the If-None-Match precondition.");
        }

        return Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Conflict",
            detail: EditOperationResult.ConcurrentChangeMessage);
    }

    public async Task<IResult> HandlePatchFeatureAsync(
        string collectionId,
        string featureId,
        string? ifMatch,
        HttpContext context,
        CancellationToken cancellationToken,
        string? ifNoneMatch = null)
    {
        try
        {
            var (target, targetError) = await ResolveUpdateTargetAsync(context, (collectionId, featureId, "update"), cancellationToken);
            if (targetError is not null)
            {
                return targetError;
            }
            var (layerValidation, (layerId, row), handler) = target!;
            var resource = layerValidation.Resource!;
            var publication = layerValidation.Publication!;
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
            var (objectId, existing) = row;
            using var activity = StartUpdateActivity("patch", layerId);
            var expectedFeatureId = OgcFeatureIdentifierResolver.FormatPublicId(existing, resource);

            // PATCH is validated against a read snapshot. Always revalidate it inside the write
            // transaction, including requests without an explicit If-Match precondition.
            var expectedStateToken = FeatureStateToken.FromReadSnapshot(existing);
            var preconditionInput = new OgcFeatureEntityTag.PreconditionInput
            {
                Existing = existing,
                Resource = resource,
                IfMatch = ifMatch,
                IfNoneMatch = ifNoneMatch
            };
            if (OgcFeatureEntityTag.ValidatePreconditions(context, preconditionInput, _etagService) is { } preconditionFailure)
            {
                return preconditionFailure;
            }

            var contentTypeError = OgcFeaturePayloadReader.ValidatePatchContentType(context);
            if (contentTypeError is not null)
            {
                return contentTypeError;
            }

            var (patchRequest, patchErrorResult, patchError) = await ReadPatchRequestAsync(context, cancellationToken);
            if (patchErrorResult is not null)
            {
                return patchErrorResult;
            }

            if (patchRequest == null)
            {
                return StandardErrorHelpers.CreateBadRequest(context, patchError ?? "Invalid patch payload.");
            }

            if (patchRequest.FeatureId is not null &&
                !string.Equals(patchRequest.FeatureId, expectedFeatureId, StringComparison.Ordinal))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Payload feature ID '{patchRequest.FeatureId}' does not match route feature ID '{featureId}'.");
            }

            if (patchRequest.HasProperties)
            {
                var payloadPublicId = OgcFeatureIdentifierResolver.FormatPayloadPublicId(patchRequest.Properties, resource);
                if (payloadPublicId is not null &&
                    !string.Equals(payloadPublicId, expectedFeatureId, StringComparison.Ordinal))
                {
                    return StandardErrorHelpers.CreateBadRequest(
                        context,
                        $"Payload public feature ID '{payloadPublicId}' does not match route feature ID '{featureId}'.");
                }
            }

            var crsResult = await OgcRequestCrsResolver.TryResolveInputCrsAsync(
                context.Request,
                resource,
                _crsRegistry,
                cancellationToken);
            if (!crsResult.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(context, crsResult.Error ?? "Invalid Content-Crs header.");
            }

            var inputCrs = crsResult.Definition;

            byte[]? geometryWkb = existing.Geometry;
            if (patchRequest.HasGeometry)
            {
                if (patchRequest.Geometry == null)
                {
                    geometryWkb = null;
                }
                else
                {
                    var wkbResult = await _geometryServices.TryCreateWkbFromGeoJsonAsync(
                        patchRequest.Geometry,
                        inputCrs.Srid,
                        resource.ReadSrid() ?? 4326,
                        inputCrs.AxisOrder,
                        cancellationToken);
                    if (!wkbResult.IsSuccess)
                    {
                        return StandardErrorHelpers.CreateBadRequest(
                            context,
                            wkbResult.ErrorMessage ?? "Invalid geometry payload.");
                    }

                    geometryWkb = wkbResult.Wkb;
                }
            }

            // Enforce the layer geometry type and CRS checks only on a geometry the PATCH supplies;
            // an existing geometry carried through a property-only patch is not re-typed.
            var geometryValidation = patchRequest.HasGeometry
                ? await _mutationValidator.ValidateGeometryAsync(resource, geometryWkb, cancellationToken)
                : await _mutationValidator.ValidateGeometryAsync(geometryWkb, MetadataV2GeometryType.None, cancellationToken);
            if (!geometryValidation.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Invalid geometry: {geometryValidation.ErrorMessage}");
            }

            var fieldsByName = resource.SchemaFields.ToDictionary(field => field.Name, StringComparer.OrdinalIgnoreCase);
            var properties = (patchRequest.Properties is { } submittedProperties
                    ? UpdateEchoes.Omit(resource, submittedProperties, existing.Attributes)
                    : null)
                ?.ToImmutableDictionary(
                    property => property.Key,
                    property => MergePropertyValueWithExisting(existing.Attributes, fieldsByName, property.Key, property.Value),
                    StringComparer.OrdinalIgnoreCase);
            var removals = ImmutableArray.CreateBuilder<string>();
            foreach (var (name, value) in (IReadOnlyDictionary<string, object?>?)properties ?? ImmutableDictionary<string, object?>.Empty)
            {
                if (value is not null)
                {
                    continue;
                }
                if (fieldsByName.TryGetValue(name, out var field) && field is not null &&
                    AttributeMutationPolicy.IsReadOnlyOnUpdate(resource, field))
                {
                    return StandardErrorHelpers.CreateBadRequest(context, $"Field '{field.Name}' is not editable.");
                }
                removals.Add(field?.Name ?? name);
            }
            var submittedAttributes = _mutationValidator.ValidateUpdate(
                resource,
                new AttributeUpdate(
                    (properties ?? ImmutableDictionary<string, object?>.Empty)
                        .Where(property => property.Value is not null)
                        .ToImmutableDictionary(property => property.Key, property => property.Value, StringComparer.OrdinalIgnoreCase),
                    existing.Attributes.RemoveRange(removals)),
                ValidationExtensions.AttributeValidationMode.Json);
            if (!submittedAttributes.IsValid)
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    submittedAttributes.ErrorMessage ?? "Invalid attributes.");
            }

            var attributesBuilder = existing.Attributes.ToBuilder();
            if (patchRequest.HasProperties && patchRequest.Properties is null)
            {
                var publicIdField = OgcFeatureIdentifierResolver.ResolveWritablePublicIdField(resource);
                var hiddenFields = resource.HiddenSchemaFieldNames();
                foreach (var existingKey in existing.Attributes.Keys)
                {
                    if (publicIdField is not null &&
                        string.Equals(existingKey, publicIdField.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (hiddenFields.Contains(existingKey))
                    {
                        continue;
                    }

                    attributesBuilder.Remove(existingKey);
                    removals.Add(existingKey);
                }
            }
            else
            {
                foreach (var name in removals)
                {
                    attributesBuilder.Remove(name);
                }
                foreach (var (key, value) in submittedAttributes.Value!)
                {
                    attributesBuilder[key] = value;
                }
            }

            var feature = Feature.Create(
                objectId,
                geometryValidation.Geometry,
                attributesBuilder.ToImmutable()) with
            {
                ExplicitAttributeRemovals = removals.ToImmutable()
            };

            try
            {
                // PATCH preserves existing geometry when the request body omits Geometry, so
                // the merged Feature's WKB cannot tell us whether geometry actually changed.
                // Thread patchRequest.HasGeometry through as an explicit override so the
                // outbox payload tracks the request's intent rather than the preserved WKB.
                var editResult = await handler.ExecuteEditAsync(
                    context,
                    layerId,
                    resource,
                    new OgcFeaturesEditRequest
                    {
                        Operation = OgcFeaturesEditOperation.Patch,
                        Feature = feature,
                        ObjectId = objectId,
                        IfMatch = ifMatch,
                        ClearAllProperties = patchRequest.HasProperties && patchRequest.Properties is null,
                        PatchChange = new(existing, submittedAttributes.Value!.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase))
                        {
                            NamesGeometry = patchRequest.HasGeometry
                        },
                        ExpectedStateToken = expectedStateToken,
                        ServiceName = layerValidation.Service?.Metadata.Name,
                        PublicLayerId = publication.LayerIndex
                    },
                    cancellationToken,
                    geometryChangedOverride: patchRequest.HasGeometry);
                var updateResult = editResult.UpdateResults.FirstOrDefault();
                if (!updateResult.IsSuccess)
                {
                    if (updateResult.IsPreconditionFailure)
                    {
                        return CreateConcurrentUpdateResult(
                            updateResult.PreconditionFailureFeature,
                            (ifMatch, ResolveEffectiveIfNoneMatch(context, ifNoneMatch)),
                            resource);
                    }

                    if (IsNotFound(updateResult))
                    {
                        Log.PatchFeatureNotFound(_logger, collectionId, featureId);
                        return StandardErrorHelpers.CreateNotFound(context, $"Feature '{featureId}' not found.");
                    }

                    return OgcFeatureEditFailureMapper.ToResult(
                        context, updateResult, "An error occurred while patching the feature.");
                }

                return await handler.CompleteUpdateAsync(target!, new UpdateResponse(context, collectionId, inputCrs)
                {
                    Activity = activity,
                    GeometryChanged = patchRequest.HasGeometry
                }, cancellationToken);
            }
            catch (ResourceConflictException ex)
            {
                Log.PatchFeatureConflict(_logger, collectionId, featureId);
                HonuaTelemetry.RecordException(Activity.Current, ex);
                return StandardErrorHelpers.CreateFromException(context, ex);
            }
            catch (ResourceNotFoundException)
            {
                Log.PatchFeatureNotFound(_logger, collectionId, featureId);
                HonuaTelemetry.RecordException(Activity.Current, new ResourceNotFoundException($"Feature '{featureId}' not found."));
                return StandardErrorHelpers.CreateNotFound(context, $"Feature '{featureId}' not found.");
            }
            catch (InvalidOperationException ex)
            {
                Log.PatchFeatureFailed(_logger, collectionId, ex);
                HonuaTelemetry.RecordException(Activity.Current, ex);
                return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while patching the feature.");
            }
            catch (ArgumentException ex)
            {
                Log.PatchFeatureInvalidPayload(_logger, collectionId, featureId, ex.Message);
                HonuaTelemetry.RecordException(Activity.Current, ex);
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid feature payload.");
            }
            catch (NotSupportedException ex)
            {
                HonuaTelemetry.RecordException(Activity.Current, ex);
                return StandardErrorHelpers.CreateFromException(context, ex);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ValidationException ex)
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateValidationError(context, ex);
        }
        catch (ResourceAccessDeniedException ex)
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        catch (Exception ex) when (ex is NotSupportedException || ExceptionMapper.IsLayerSourceRefusal(ex))
        {
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is the top-level request handler boundary; any
        // unanticipated failure not already handled by the specific catches above must map
        // to a generic 500 rather than crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.PatchFeatureFailed(_logger, collectionId, ex);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An error occurred while patching the feature.");
        }
    }

    [RequiresPublishedLayerScope]
    internal async Task<FeatureEditResult> ExecuteEditAsync(
        HttpContext context,
        int layerId,
        MetadataV2Object resource,
        OgcFeaturesEditRequest request,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? perOperationRequestIds = null,
        bool? geometryChangedOverride = null,
        IReadOnlyDictionary<string, IReadOnlyList<bool>>? perOperationGeometryChangedOverride = null)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var editAdapterResult = await _editParameterAdapter.ConvertAsync(request, resource, cancellationToken);
        if (!editAdapterResult.IsSuccess || editAdapterResult.EditRequest == null)
        {
            throw new ValidationException(editAdapterResult.ErrorMessage ?? "Invalid edit request.");
        }

        var optimizedEdit = _editProcessor.OptimizeEdit(editAdapterResult.EditRequest.Value, resource);
        var editValidation = _editProcessor.ValidateEdit(optimizedEdit, resource);
        if (!editValidation.IsValid)
        {
            throw new ValidationException(editValidation.ErrorMessage ?? "Invalid edit request.");
        }

        var gateTarget = new OgcFeatureEditGate.Target(context, resource, request) { LayerId = layerId, Reader = _featureReader };
        var (editBatch, ended) = await OgcFeatureEditGate.PrepareAsync(
            gateTarget,
            _editProcessor.ToFeatureEditBatch(optimizedEdit, resource),
            cancellationToken).ConfigureAwait(false);
        if (ended is { } stopped)
        {
            return stopped;
        }

        // Per-row geometry-change semantics: a single-op caller (PATCH, single-op
        // Replace) passes geometryChangedOverride so the attribute-only or replace-of-
        // null cases are tracked precisely without inferring from the merged feature's
        // WKB. A batch caller passes perOperationGeometryChangedOverride built from
        // PreparedBatchOperation.ExistingHadGeometry so Replace-mode batch rows with no
        // body geometry still flag the change when they clear an existing non-null
        // value. The fallback BuildPerOperationGeometryChanged path infers from
        // request-feature WKB only and is kept for callers (other protocols) that don't
        // surface existing-geometry state at this level.
        IReadOnlyDictionary<string, IReadOnlyList<bool>>? perOperationGeometryChanged = null;
        bool? geometryChanged = null;
        if (geometryChangedOverride.HasValue)
        {
            geometryChanged = geometryChangedOverride.Value;
        }
        else
        {
            perOperationGeometryChanged = perOperationGeometryChangedOverride
                ?? BuildPerOperationGeometryChanged(editBatch);
        }

        var outboxScopeData = await _mutationEventService.ResolveOutboxScopeAsync(
            context,
            layerId,
            HonuaTelemetry.Protocols.OgcFeatures,
            serviceProtocol: OgcFeaturesProtocolName,
            // V2 storage SRID is read from MetadataV2SpatialExtensions.ReadSrid so the
            // outbox enrichment fallback matches the inline-publish path.
            layerSrid: resource.ReadSrid(),
            perOperationRequestIds: perOperationRequestIds,
            geometryChanged: geometryChanged,
            perOperationGeometryChanged: perOperationGeometryChanged,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        FeatureEditResult result;
        using (Honua.Core.Features.Infrastructure.Events.Outbox.FeatureMutationOutboxScope.BeginIfNotNull(outboxScopeData))
        {
            result = await _featureWriter.ApplyEditsAsync(layerId, OgcPatchPayloadHelpers.OnlyPatchChanges(editBatch, request.PatchChange), cancellationToken).ConfigureAwait(false);
        }

        await OgcFeatureEditGate.RunAfterAsync(gateTarget, editBatch, result).ConfigureAwait(false);
        return result;
    }

    private static Dictionary<string, IReadOnlyList<bool>>? BuildPerOperationGeometryChanged(FeatureEditBatch editBatch)
    {
        if (editBatch.IsEmpty)
        {
            return null;
        }

        var creates = new List<bool>();
        var updates = new List<bool>();
        var deletes = new List<bool>();

        if (!editBatch.Operations.IsDefaultOrEmpty)
        {
            foreach (var operation in editBatch.Operations)
            {
                switch (operation.Kind)
                {
                    case FeatureEditOperationKind.Create:
                        creates.Add(operation.Feature?.Geometry is { Length: > 0 });
                        break;
                    case FeatureEditOperationKind.Update:
                        updates.Add(operation.Feature?.Geometry is { Length: > 0 });
                        break;
                    case FeatureEditOperationKind.Delete:
                        deletes.Add(false);
                        break;
                }
            }
        }
        else
        {
            if (!editBatch.Creates.IsDefaultOrEmpty)
            {
                foreach (var feature in editBatch.Creates)
                {
                    creates.Add(feature.Geometry is { Length: > 0 });
                }
            }
            if (!editBatch.Updates.IsDefaultOrEmpty)
            {
                foreach (var feature in editBatch.Updates)
                {
                    updates.Add(feature.Geometry is { Length: > 0 });
                }
            }
            if (!editBatch.Deletes.IsDefaultOrEmpty)
            {
                deletes.AddRange(Enumerable.Repeat(false, editBatch.Deletes.Length));
            }
        }

        if (creates.Count == 0 && updates.Count == 0 && deletes.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, IReadOnlyList<bool>>(StringComparer.Ordinal);
        if (creates.Count > 0) result["create"] = creates;
        if (updates.Count > 0) result["update"] = updates;
        if (deletes.Count > 0) result["delete"] = deletes;
        return result;
    }

    // A rule or plugin rejection is never "not found", whatever its wording.
    private static bool IsNotFound(EditOperationResult result)
        => result.ErrorCode != FeatureEditGate.RejectedErrorCode &&
           !string.IsNullOrWhiteSpace(result.ErrorMessage) &&
           result.ErrorMessage.Contains("not found", StringComparison.OrdinalIgnoreCase);

    [RequiresPublishedLayerScope]
    private async Task<IReadOnlyDictionary<string, OgcFeatureIdentifierResolver.ResolvedFeature>> ResolveBatchOperationTargetsAsync(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object resource,
        BatchRequest batchRequest,
        CancellationToken cancellationToken)
    {
        List<string>? featureIds = null;
        HashSet<string>? seen = null;
        foreach (var operation in batchRequest.Operations)
        {
            if (string.IsNullOrWhiteSpace(operation.Type) || string.IsNullOrWhiteSpace(operation.FeatureId))
            {
                continue;
            }

            var operationType = operation.Type.ToUpperInvariant();
            if (operationType is not ("UPDATE" or "DELETE"))
            {
                continue;
            }

            featureIds ??= new List<string>(batchRequest.Operations.Count);
            seen ??= new HashSet<string>(StringComparer.Ordinal);
            if (seen.Add(operation.FeatureId))
            {
                featureIds.Add(operation.FeatureId);
            }
        }

        if (featureIds is null || featureIds.Count == 0)
        {
            return ImmutableDictionary<string, OgcFeatureIdentifierResolver.ResolvedFeature>.Empty;
        }

        return await OgcFeatureIdentifierResolver.ResolveManyAsync(
            _featureReader,
            _queryProcessor,
            snapshot,
            publication,
            resource,
            featureIds,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<PreparedBatchValidationResult> PrepareBatchOperationAsync(
        int layerId,
        MetadataV2Object resource,
        BatchOperationModel operation,
        BatchPreparationState state,
        CrsDefinition inputCrs,
        IReadOnlyDictionary<string, OgcFeatureIdentifierResolver.ResolvedFeature> resolvedFeatures,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(operation.Type))
            {
                return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                    operation.Id,
                    "Batch operation type is required.",
                    400));
            }

            switch (operation.Type.ToUpperInvariant())
            {
                case "CREATE":
                    return await PrepareCreateOperationAsync(layerId, resource, operation, inputCrs, cancellationToken);
                case "UPDATE":
                    return await PrepareUpdateOperationAsync(resource, operation, state, inputCrs, resolvedFeatures, cancellationToken);
                case "DELETE":
                    return PrepareDeleteOperation(operation, state, resolvedFeatures);
                default:
                    return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                        operation.Id,
                        $"Unsupported operation type: {operation.Type}",
                        400));
            }
        }
        // Intentionally generic: this prepares a single operation within a batch transaction;
        // any unanticipated failure must be reported as that operation's own batch-item error
        // rather than aborting or crashing the entire batch request.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.BatchOperationFailed(_logger, layerId.ToString(), operation.Id ?? "unknown", ex);
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                "An error occurred processing the operation.",
                500));
        }
    }

    private async Task<PreparedBatchValidationResult> PrepareCreateOperationAsync(
        int layerId,
        MetadataV2Object resource,
        BatchOperationModel operation,
        CrsDefinition inputCrs,
        CancellationToken cancellationToken)
    {
        _ = layerId;
        if (operation.Feature == null)
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                "Feature data is required for create operation.",
                400));
        }

        var buildResult = await OgcFeatureMutationHelpers.TryBuildFeatureAsync(
            resource,
            operation.Feature,
            inputCrs,
            _geometryServices,
            _mutationValidator,
            objectId: 0,
            isUpdate: false,
            cancellationToken);
        if (!buildResult.IsValid)
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                buildResult.ErrorMessage ?? "Invalid feature payload.",
                400));
        }

        var feature = buildResult.Feature
            ?? throw new InvalidOperationException("Feature build result was missing the feature payload.");
        if (EditProcessor.DescribeCreateAttributeRejection(resource, feature.Attributes) is { } requiredError)
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(operation.Id, requiredError, 400));
        }

        return PreparedBatchValidationResult.Success(new PreparedBatchOperation(
            OperationKind: BatchOperationKind.Create,
            Operation: operation,
            Feature: feature,
            ObjectId: null));
    }

    private async Task<PreparedBatchValidationResult> PrepareUpdateOperationAsync(
        MetadataV2Object resource,
        BatchOperationModel operation,
        BatchPreparationState state,
        CrsDefinition inputCrs,
        IReadOnlyDictionary<string, OgcFeatureIdentifierResolver.ResolvedFeature> resolvedFeatures,
        CancellationToken cancellationToken)
    {
        if (operation.Feature == null || string.IsNullOrWhiteSpace(operation.FeatureId))
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                "Feature data and feature ID are required for update operation.",
                400));
        }

        if (!resolvedFeatures.TryGetValue(operation.FeatureId, out var resolvedFeature))
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                $"Feature '{operation.FeatureId}' not found.",
                404));
        }

        var objectId = resolvedFeature.ObjectId;
        var expectedFeatureId = OgcFeatureIdentifierResolver.FormatPublicId(resolvedFeature.Feature, resource);

        if (TryValidateRequestFeaturePublicId(
                operation.Feature,
                resource,
                expectedFeatureId,
                out var identityError))
        {
            operation = operation with
            {
                Feature = PrepareReplacement(operation.Feature, resource, resolvedFeature.Feature)
            };
        }
        else
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                identityError ?? "Payload feature ID does not match operation feature ID.",
                400));
        }

        if (state.DeletedObjectIds.Contains(objectId))
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                $"Feature '{operation.FeatureId}' not found.",
                404));
        }

        var buildResult = await OgcFeatureMutationHelpers.TryBuildFeatureAsync(
            resource,
            operation.Feature,
            inputCrs,
            _geometryServices,
            _mutationValidator,
            objectId,
            isUpdate: true,
            cancellationToken);
        if (!buildResult.IsValid)
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                buildResult.ErrorMessage ?? "Invalid feature payload.",
                400));
        }

        var feature = buildResult.Feature
            ?? throw new InvalidOperationException("Feature build result was missing the feature payload.");
        if (EditProcessor.DescribeReplaceAttributeRejection(resource, feature.Attributes) is { } missingRequiredError)
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(operation.Id, missingRequiredError, 400));
        }
        return PreparedBatchValidationResult.Success(new PreparedBatchOperation(
            OperationKind: BatchOperationKind.Update,
            Operation: operation,
            Feature: feature,
            ObjectId: objectId)
        {
            ExistingHadGeometry = resolvedFeature.Feature.Geometry is { Length: > 0 }
        });
    }

    private static bool TryValidateRequestFeaturePublicId(
        GeoJsonFeature feature,
        MetadataV2Object resource,
        string expectedFeatureId,
        out string? error)
    {
        error = null;

        var payloadFeatureId = OgcFeatureIdentifierResolver.FormatPayloadId(feature.Id);
        if (payloadFeatureId is not null &&
            !string.Equals(payloadFeatureId, expectedFeatureId, StringComparison.Ordinal))
        {
            error = $"Payload feature ID '{payloadFeatureId}' does not match operation feature ID '{expectedFeatureId}'.";
            return false;
        }

        var payloadPublicId = OgcFeatureIdentifierResolver.FormatPayloadPublicId(feature.Properties, resource);
        if (payloadPublicId is not null &&
            !string.Equals(payloadPublicId, expectedFeatureId, StringComparison.Ordinal))
        {
            error = $"Payload public feature ID '{payloadPublicId}' does not match operation feature ID '{expectedFeatureId}'.";
            return false;
        }

        return true;
    }

    // The caller has matched any submitted id to the addressed row. The replacement keeps that row's
    // public id, and read-only values that only echo the stored row are not treated as changes.
    private static GeoJsonFeature PrepareReplacement(GeoJsonFeature feature, MetadataV2Object resource, Feature stored)
    {
        var withPublicId = EnsureFeaturePublicId(feature, resource, OgcFeatureIdentifierResolver.FormatPublicId(stored, resource));
        return withPublicId with
        {
            Id = null,
            Properties = UpdateEchoes.Omit(resource, withPublicId.Properties, StoredValuesWithPublicId(stored, resource)),
        };
    }

    // A row that keeps its public id as its key rather than as an attribute still has that id to echo.
    private static ImmutableDictionary<string, object?> StoredValuesWithPublicId(Feature stored, MetadataV2Object resource)
        => OgcFeatureIdentifierResolver.ResolveWritablePublicIdField(resource) is { } field && !stored.Attributes.ContainsKey(field.Name)
            ? stored.Attributes.SetItem(field.Name, stored.Id)
            : stored.Attributes;

    private static GeoJsonFeature EnsureFeaturePublicId(
        GeoJsonFeature feature,
        MetadataV2Object resource,
        string expectedFeatureId)
    {
        var publicIdField = OgcFeatureIdentifierResolver.ResolveWritablePublicIdField(resource);
        if (publicIdField is null ||
            feature.Properties.ContainsKey(publicIdField.Name))
        {
            return feature;
        }

        var properties = new Dictionary<string, object?>(feature.Properties, StringComparer.OrdinalIgnoreCase)
        {
            [publicIdField.Name] = expectedFeatureId
        };
        return feature with { Properties = properties };
    }

    private static PreparedBatchValidationResult PrepareDeleteOperation(
        BatchOperationModel operation,
        BatchPreparationState state,
        IReadOnlyDictionary<string, OgcFeatureIdentifierResolver.ResolvedFeature> resolvedFeatures)
    {
        if (string.IsNullOrWhiteSpace(operation.FeatureId))
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                "Feature ID is required for delete operation.",
                400));
        }

        if (!resolvedFeatures.TryGetValue(operation.FeatureId, out var resolvedFeature))
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                $"Feature '{operation.FeatureId}' not found.",
                404));
        }

        var objectId = resolvedFeature.ObjectId;

        if (state.DeletedObjectIds.Contains(objectId))
        {
            return PreparedBatchValidationResult.Failure(CreateBatchFailure(
                operation.Id,
                $"Feature '{operation.FeatureId}' not found.",
                404));
        }

        return PreparedBatchValidationResult.Success(new PreparedBatchOperation(
            OperationKind: BatchOperationKind.Delete,
            Operation: operation,
            Feature: null,
            ObjectId: objectId)
        {
            StoredFeature = resolvedFeature.Feature
        });
    }

    [RequiresPublishedLayerScope]
    private async Task<PreparedBatchPlan> PrepareBatchOperationsAsync(
        HttpContext context,
        int layerId,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service? service,
        MetadataV2Layer publication,
        MetadataV2Object resource,
        BatchRequest batchRequest,
        CrsDefinition inputCrs,
        CancellationToken cancellationToken)
    {
        var preparedOperations = ImmutableArray.CreateBuilder<PreparedBatchOperation>(batchRequest.Operations.Count);
        var validationResults = new BatchOperationResult?[batchRequest.Operations.Count];
        var validationState = new BatchPreparationState();
        var processedCount = batchRequest.Operations.Count;
        var validationFailed = false;

        // Resolve every update/delete target up front with at most two provider round
        // trips instead of one feature lookup per operation. Ids that do not
        // resolve are absent from the map and fail only their own operation below,
        // preserving per-operation error semantics.
        var resolvedFeatures = await ResolveBatchOperationTargetsAsync(
            snapshot,
            publication,
            resource,
            batchRequest,
            cancellationToken).ConfigureAwait(false);

        for (var index = 0; index < batchRequest.Operations.Count; index++)
        {
            var operation = batchRequest.Operations[index];
            if (validationFailed)
            {
                validationResults[index] = CreateRolledBackBatchFailure(operation.Id);
                continue;
            }

            var prepared = await PrepareBatchOperationAsync(
                layerId,
                resource,
                operation,
                validationState,
                inputCrs,
                resolvedFeatures,
                cancellationToken).ConfigureAwait(false);

            if (!prepared.IsValid)
            {
                validationFailed = true;
                validationResults[index] = prepared.ErrorResult!;

                foreach (var priorOperation in preparedOperations)
                {
                    validationResults[priorOperation.Index] = CreateRolledBackBatchFailure(priorOperation.Operation.Id);
                }

                if (batchRequest.FailFast)
                {
                    processedCount = index + 1;
                    break;
                }

                continue;
            }

            var preparedOperation = prepared.Operation! with { Index = index };

            // Collaborative-editing lease enforcement. Evaluated here, after the
            // operation resolved to a concrete OBJECTID and before anything is written, so
            // a locked target fails validation and the whole batch — which always runs with
            // RollbackOnFailure — leaves every stored row untouched.
            var lockConflict = preparedOperation.OperationKind == BatchOperationKind.Create
                ? null
                : await OgcFeatureLockGuard.DescribeConflictAsync(
                    context,
                    service,
                    publication,
                    layerId,
                    preparedOperation.ObjectId ?? 0,
                    preparedOperation.OperationKind == BatchOperationKind.Delete ? "delete" : "update",
                    cancellationToken).ConfigureAwait(false);
            if (lockConflict is not null)
            {
                validationFailed = true;
                validationResults[index] = CreateBatchFailure(operation.Id, lockConflict, 423);

                foreach (var priorOperation in preparedOperations)
                {
                    validationResults[priorOperation.Index] = CreateRolledBackBatchFailure(priorOperation.Operation.Id);
                }

                if (batchRequest.FailFast)
                {
                    processedCount = index + 1;
                    break;
                }

                continue;
            }

            preparedOperations.Add(preparedOperation);
            ApplyPreparationState(validationState, preparedOperation);
        }

        if (validationFailed)
        {
            var results = validationResults
                .Take(processedCount)
                .Select(static result => result ?? throw new InvalidOperationException("Validation result was missing."))
                .ToList();
            return new PreparedBatchPlan(default, preparedOperations.ToImmutable(), results);
        }

        var editBatch = new FeatureEditBatch
        {
            RollbackOnFailure = true,
            Operations = preparedOperations
                .Select(static operation => operation.OperationKind switch
                {
                    BatchOperationKind.Create => FeatureEditOperation.Create(
                        operation.Feature ?? throw new InvalidOperationException("Prepared create operation was missing a feature.")),
                    BatchOperationKind.Update => FeatureEditOperation.Update(
                        operation.Feature ?? throw new InvalidOperationException("Prepared update operation was missing a feature.")),
                    BatchOperationKind.Delete => FeatureEditOperation.Delete(
                        operation.ObjectId ?? throw new InvalidOperationException("Prepared delete operation was missing an object ID.")),
                    _ => throw new InvalidOperationException($"Unsupported batch operation kind {operation.OperationKind}.")
                })
                .ToImmutableArray(),
            Creates = preparedOperations
                .Where(static operation => operation.OperationKind == BatchOperationKind.Create)
                .Select(static operation => operation.Feature ?? throw new InvalidOperationException("Prepared create operation was missing a feature."))
                .ToImmutableArray(),
            Updates = preparedOperations
                .Where(static operation => operation.OperationKind == BatchOperationKind.Update)
                .Select(static operation => operation.Feature ?? throw new InvalidOperationException("Prepared update operation was missing a feature."))
                .ToImmutableArray(),
            Deletes = preparedOperations
                .Where(static operation => operation.OperationKind == BatchOperationKind.Delete)
                .Select(static operation => operation.ObjectId!.Value)
                .ToImmutableArray()
        };

        return new PreparedBatchPlan(editBatch, preparedOperations.ToImmutable(), null);
    }

    [RequiresPublishedLayerScope]
    private async Task<List<BatchOperationResult>> MapBatchEditResultsAsync(
        int operationCount,
        int layerId,
        MetadataV2Object resource,
        CrsDefinition inputCrs,
        ImmutableArray<PreparedBatchOperation> preparedOperations,
        FeatureEditResult editResult,
        CancellationToken cancellationToken)
    {
        // Reload every successfully created row with one batched ObjectIds query
        // (projected to the response CRS when it differs from storage) instead of a
        // per-create read round trip. A row missing from the reload falls back
        // to the payload-derived id for that operation only.
        var createdObjectIds = new List<long>();
        var createScanIndex = 0;
        foreach (var operation in preparedOperations)
        {
            if (operation.OperationKind != BatchOperationKind.Create)
            {
                continue;
            }

            var createResult = GetEditResult(editResult.CreateResults, createScanIndex++);
            if (createResult.IsSuccess && createResult.ObjectId.HasValue)
            {
                createdObjectIds.Add(createResult.ObjectId.Value);
            }
        }

        IReadOnlyDictionary<long, Feature> createdFeatures = createdObjectIds.Count > 0
            ? await CommittedEditReadback.ReadOrFallbackAsync(
                () => OgcFeaturesResponseHelpers.LoadFeaturesForResponseAsync(
                    _featureReader,
                    layerId,
                    resource,
                    createdObjectIds,
                    inputCrs,
                    cancellationToken),
                ImmutableDictionary<long, Feature>.Empty).ConfigureAwait(false)
            : ImmutableDictionary<long, Feature>.Empty;

        var results = new BatchOperationResult[operationCount];
        var createIndex = 0;
        var updateIndex = 0;
        var deleteIndex = 0;

        foreach (var operation in preparedOperations)
        {
            results[operation.Index] = operation.OperationKind switch
            {
                BatchOperationKind.Create => MapCreateEditResult(
                    operation.Operation,
                    resource,
                    GetEditResult(editResult.CreateResults, createIndex++),
                    createdFeatures),
                BatchOperationKind.Update => MapUpdateEditResult(
                    operation.Operation,
                    operation.ObjectId,
                    GetEditResult(editResult.UpdateResults, updateIndex++)),
                BatchOperationKind.Delete => MapDeleteEditResult(
                    operation.Operation,
                    operation.ObjectId,
                    GetEditResult(editResult.DeleteResults, deleteIndex++)),
                _ => throw new InvalidOperationException($"Unsupported batch operation kind {operation.OperationKind}.")
            };
        }

        return results.ToList();
    }

    private static Dictionary<string, IReadOnlyList<string>>? BuildBatchPerOperationRequestIds(
        string traceIdentifier,
        ImmutableArray<PreparedBatchOperation> preparedOperations,
        List<BatchOperationModel> requestOperations)
    {
        if (preparedOperations.IsDefaultOrEmpty)
        {
            return null;
        }

        var creates = new List<string>();
        var updates = new List<string>();
        var deletes = new List<string>();

        foreach (var preparedOperation in preparedOperations)
        {
            var operationId = preparedOperation.Index >= 0 && preparedOperation.Index < requestOperations.Count
                ? requestOperations[preparedOperation.Index].Id
                : null;
            var rowRequestId = $"{traceIdentifier}:{operationId ?? "batch"}";

            switch (preparedOperation.OperationKind)
            {
                case BatchOperationKind.Create:
                    creates.Add(rowRequestId);
                    break;
                case BatchOperationKind.Update:
                    updates.Add(rowRequestId);
                    break;
                case BatchOperationKind.Delete:
                    deletes.Add(rowRequestId);
                    break;
            }
        }

        if (creates.Count == 0 && updates.Count == 0 && deletes.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (creates.Count > 0)
        {
            result["create"] = creates;
        }
        if (updates.Count > 0)
        {
            result["update"] = updates;
        }
        if (deletes.Count > 0)
        {
            result["delete"] = deletes;
        }
        return result;
    }

    internal static Dictionary<string, IReadOnlyList<bool>>? BuildBatchPerOperationGeometryChanged(
        ImmutableArray<PreparedBatchOperation> preparedOperations)
    {
        if (preparedOperations.IsDefaultOrEmpty)
        {
            return null;
        }

        var creates = new List<bool>();
        var updates = new List<bool>();
        var deletes = new List<bool>();

        foreach (var preparedOperation in preparedOperations)
        {
            switch (preparedOperation.OperationKind)
            {
                case BatchOperationKind.Create:
                    creates.Add(preparedOperation.Feature?.Geometry is { Length: > 0 });
                    break;
                case BatchOperationKind.Update:
                    updates.Add(preparedOperation.Feature?.Geometry is { Length: > 0 }
                        || preparedOperation.ExistingHadGeometry);
                    break;
                case BatchOperationKind.Delete:
                    deletes.Add(false);
                    break;
            }
        }

        if (creates.Count == 0 && updates.Count == 0 && deletes.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, IReadOnlyList<bool>>(StringComparer.Ordinal);
        if (creates.Count > 0)
        {
            result["create"] = creates;
        }
        if (updates.Count > 0)
        {
            result["update"] = updates;
        }
        if (deletes.Count > 0)
        {
            result["delete"] = deletes;
        }
        return result;
    }

    private static long?[] MapBatchObjectIdsByOperationIndex(
        int operationCount,
        ImmutableArray<PreparedBatchOperation> preparedOperations,
        FeatureEditResult editResult)
    {
        var objectIds = new long?[operationCount];
        var createIndex = 0;
        var updateIndex = 0;
        var deleteIndex = 0;

        foreach (var operation in preparedOperations)
        {
            switch (operation.OperationKind)
            {
                case BatchOperationKind.Create:
                    objectIds[operation.Index] = GetEditResult(editResult.CreateResults, createIndex++).ObjectId;
                    break;
                case BatchOperationKind.Update:
                    var updateResult = GetEditResult(editResult.UpdateResults, updateIndex++);
                    objectIds[operation.Index] = operation.ObjectId ?? updateResult.ObjectId;
                    break;
                case BatchOperationKind.Delete:
                    var deleteResult = GetEditResult(editResult.DeleteResults, deleteIndex++);
                    objectIds[operation.Index] = operation.ObjectId ?? deleteResult.ObjectId;
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported batch operation kind {operation.OperationKind}.");
            }
        }

        return objectIds;
    }

    private static EditOperationResult GetEditResult(ImmutableArray<EditOperationResult> results, int index)
        => index < results.Length
            ? results[index]
            : EditOperationResult.Failure("Operation result was missing.", errorCode: 500);

    private static BatchOperationResult MapCreateEditResult(
        BatchOperationModel operation,
        MetadataV2Object resource,
        EditOperationResult editResult,
        IReadOnlyDictionary<long, Feature> createdFeatures)
    {
        if (editResult.IsSuccess && editResult.ObjectId.HasValue)
        {
            var featureId = createdFeatures.TryGetValue(editResult.ObjectId.Value, out var responseFeature)
                ? OgcFeatureIdentifierResolver.FormatPublicId(responseFeature, resource)
                : OgcFeatureIdentifierResolver.FormatPayloadId(operation.Feature?.Id)
                  ?? OgcFeatureIdentifierResolver.FormatPayloadPublicId(operation.Feature?.Properties, resource)
                  ?? editResult.ObjectId.Value.ToString(CultureInfo.InvariantCulture);

            return new BatchOperationResult
            {
                OperationId = operation.Id,
                IsSuccess = true,
                FeatureId = featureId,
                StatusCode = 201
            };
        }

        return CreateBatchFailure(operation.Id, editResult.ErrorMessage ?? "Create operation failed.", DetermineBatchFailureStatus(editResult));
    }

    private static BatchOperationResult MapUpdateEditResult(
        BatchOperationModel operation,
        long? objectId,
        EditOperationResult editResult)
    {
        if (editResult.IsSuccess)
        {
            return new BatchOperationResult
            {
                OperationId = operation.Id,
                IsSuccess = true,
                FeatureId = !string.IsNullOrWhiteSpace(operation.FeatureId)
                    ? operation.FeatureId
                    : (editResult.ObjectId ?? objectId ?? 0).ToString(CultureInfo.InvariantCulture),
                StatusCode = 200
            };
        }

        return CreateBatchFailure(operation.Id, editResult.ErrorMessage ?? "Update operation failed.", DetermineBatchFailureStatus(editResult));
    }

    private static BatchOperationResult MapDeleteEditResult(
        BatchOperationModel operation,
        long? objectId,
        EditOperationResult editResult)
    {
        if (editResult.IsSuccess)
        {
            return new BatchOperationResult
            {
                OperationId = operation.Id,
                IsSuccess = true,
                FeatureId = !string.IsNullOrWhiteSpace(operation.FeatureId)
                    ? operation.FeatureId
                    : (objectId ?? editResult.ObjectId ?? 0).ToString(CultureInfo.InvariantCulture),
                StatusCode = 204
            };
        }

        return CreateBatchFailure(operation.Id, editResult.ErrorMessage ?? "Delete operation failed.", DetermineBatchFailureStatus(editResult));
    }

    private static int DetermineBatchFailureStatus(EditOperationResult editResult)
        => OgcFeatureEditFailureMapper.DetermineStatus(editResult);

    private static BatchOperationResult CreateBatchFailure(string? operationId, string message, int statusCode)
        => new()
        {
            OperationId = operationId,
            IsSuccess = false,
            ErrorMessage = message,
            StatusCode = statusCode
        };

    // Every batch runs with rollback on failure, so a batch with any failed operation saved nothing
    // and must not answer 2xx: clients treat 2xx as "synced" and would drop the queued edits.
    private static int DetermineRolledBackBatchStatus(IReadOnlyCollection<BatchOperationResult> results)
    {
        var failureStatuses = results
            .Where(static result => !result.IsSuccess && result.StatusCode != StatusCodes.Status424FailedDependency)
            .Select(static result => result.StatusCode)
            .ToArray();

        if (failureStatuses.Any(static status => status >= StatusCodes.Status500InternalServerError))
        {
            return StatusCodes.Status500InternalServerError;
        }

        if (failureStatuses.Contains(StatusCodes.Status403Forbidden))
        {
            return StatusCodes.Status403Forbidden;
        }

        return failureStatuses.Any(static status => status is StatusCodes.Status404NotFound
                or StatusCodes.Status409Conflict
                or StatusCodes.Status412PreconditionFailed
                or StatusCodes.Status423Locked)
            ? StatusCodes.Status409Conflict
            : StatusCodes.Status422UnprocessableEntity;
    }

    private static BatchOperationResult CreateRolledBackBatchFailure(string? operationId)
        => CreateBatchFailure(operationId, "Operation rolled back.", 424);

    private static void ApplyPreparationState(BatchPreparationState state, PreparedBatchOperation operation)
    {
        if (operation.OperationKind == BatchOperationKind.Delete && operation.ObjectId.HasValue)
        {
            state.DeletedObjectIds.Add(operation.ObjectId.Value);
        }
    }

    private static async Task<(BatchRequest? Request, IResult? ErrorResult, string? Error)> ReadBatchRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            if (context.Request.ContentLength == 0)
            {
                return (null, null, "Request body is required.");
            }

            var bodyRead = await RequestBodySizeGuard.ReadUtf8TextAsync(
                context,
                RequestBodySizeGuard.ResolveMaxBodyBytes(context),
                cancellationToken).ConfigureAwait(false);
            if (bodyRead.TooLarge)
            {
                return (null, bodyRead.ErrorResult, null);
            }

            var request = JsonSerializer.Deserialize(
                bodyRead.Body ?? string.Empty,
                OgcJsonContext.Default.BatchRequest);
            if (request == null)
            {
                return (null, null, "Invalid batch request payload.");
            }

            if (request.Operations == null)
            {
                return (null, null, "Batch request operations are required.");
            }

            for (var i = 0; i < request.Operations.Count; i++)
            {
                if (request.Operations[i] == null)
                {
                    return (null, null, $"Batch operation at index {i} is required.");
                }
            }

            return (request, null, null);
        }
        catch (JsonException)
        {
            return (null, null, "Invalid JSON payload.");
        }
    }

    private static async Task<(PatchRequest? Request, IResult? ErrorResult, string? Error)> ReadPatchRequestAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            if (context.Request.ContentLength == 0)
            {
                return (null, null, "Request body is required.");
            }

            var bodyRead = await RequestBodySizeGuard.ReadUtf8TextAsync(
                context,
                RequestBodySizeGuard.ResolveMaxBodyBytes(context),
                cancellationToken).ConfigureAwait(false);
            if (bodyRead.TooLarge)
            {
                return (null, bodyRead.ErrorResult, null);
            }

            using var document = JsonDocument.Parse(bodyRead.Body ?? string.Empty);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null, "Patch payload must be a JSON object.");
            }

            var root = document.RootElement;
            if (root.TryGetProperty("type", out var typeProperty) &&
                (typeProperty.ValueKind != JsonValueKind.String ||
                 !string.Equals(typeProperty.GetString(), "Feature", StringComparison.OrdinalIgnoreCase)))
            {
                return (null, null, "GeoJSON 'type' must be 'Feature' when provided.");
            }

            string? payloadId = null;
            if (root.TryGetProperty("id", out var idProperty))
            {
                payloadId = idProperty.ValueKind switch
                {
                    JsonValueKind.Number when idProperty.TryGetInt64(out var parsedId) =>
                        parsedId.ToString(CultureInfo.InvariantCulture),
                    JsonValueKind.String => idProperty.GetString(),
                    _ => null
                };

                if (string.IsNullOrWhiteSpace(payloadId))
                {
                    return (null, null, "GeoJSON 'id' must be a string or integer when provided.");
                }
            }

            Dictionary<string, object?>? properties = null;
            var hasProperties = root.TryGetProperty("properties", out var propertiesProperty);
            if (hasProperties)
            {
                if (propertiesProperty.ValueKind == JsonValueKind.Null)
                {
                    properties = null;
                }
                else if (propertiesProperty.ValueKind == JsonValueKind.Object)
                {
                    properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var property in propertiesProperty.EnumerateObject())
                    {
                        properties[property.Name] = JsonElementConverter.ConvertToObject(property.Value);
                    }
                }
                else
                {
                    return (null, null, "GeoJSON 'properties' must be an object or null when provided.");
                }
            }

            SimpleGeoJsonGeometry? geometry = null;
            var hasGeometry = root.TryGetProperty("geometry", out var geometryProperty);
            if (hasGeometry)
            {
                if (geometryProperty.ValueKind == JsonValueKind.Null)
                {
                    geometry = null;
                }
                else if (geometryProperty.ValueKind == JsonValueKind.Object)
                {
                    try
                    {
                        geometry = JsonSerializer.Deserialize(
                            geometryProperty.GetRawText(),
                            OgcJsonContext.Default.SimpleGeoJsonGeometry);
                    }
                    catch (JsonException)
                    {
                        return (null, null, "Invalid GeoJSON geometry payload.");
                    }

                    if (geometry == null || string.IsNullOrWhiteSpace(geometry.Type))
                    {
                        return (null, null, "GeoJSON geometry must include a 'type' value.");
                    }
                }
                else
                {
                    return (null, null, "GeoJSON 'geometry' must be an object or null when provided.");
                }
            }

            return (new PatchRequest(payloadId, hasGeometry, geometry, hasProperties, properties), null, null);
        }
        catch (JsonException)
        {
            return (null, null, "Invalid JSON payload.");
        }
    }

    private static object? MergePropertyValueWithExisting(
        ImmutableDictionary<string, object?> existingAttributes,
        Dictionary<string, MetadataV2Field> fieldsByName,
        string propertyName,
        object? patchValue)
    {
        if (patchValue is null || !TryAsJsonObject(patchValue, out var patchObject))
        {
            return patchValue;
        }

        var canonicalName = fieldsByName.TryGetValue(propertyName, out var field) && field is not null
            ? field.Name
            : propertyName;

        object? existingValue = null;
        if (!existingAttributes.TryGetValue(canonicalName, out existingValue) &&
            !existingAttributes.TryGetValue(propertyName, out existingValue))
        {
            foreach (var (key, candidate) in existingAttributes)
            {
                if (string.Equals(key, canonicalName, StringComparison.OrdinalIgnoreCase))
                {
                    existingValue = candidate;
                    break;
                }
            }
        }

        var merged = ApplyJsonMergePatch(existingValue, patchObject);
        // Validation keeps the digits of a JSON field only when it gets JSON.
        return field?.Type == MetadataV2FieldType.Json
            ? OgcPatchPayloadHelpers.ToJsonElement(merged)
            : merged;
    }

    private static Dictionary<string, object?> ApplyJsonMergePatch(
        object? target,
        IReadOnlyDictionary<string, object?> patch)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (TryAsJsonObject(target, out var targetObject))
        {
            foreach (var (key, value) in targetObject)
            {
                result[key] = value;
            }
        }

        foreach (var (key, patchValue) in patch)
        {
            if (patchValue is null or JsonElement { ValueKind: JsonValueKind.Null })
            {
                result.Remove(key);
            }
            else if (TryAsJsonObject(patchValue, out var nestedPatch))
            {
                result.TryGetValue(key, out var existingNested);
                result[key] = ApplyJsonMergePatch(existingNested, nestedPatch);
            }
            else
            {
                result[key] = patchValue;
            }
        }

        return result;
    }

    private static bool TryAsJsonObject(
        object? value,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReadOnlyDictionary<string, object?>? jsonObject)
    {
        switch (value)
        {
            case IReadOnlyDictionary<string, object?> readOnlyDict:
                jsonObject = readOnlyDict;
                return true;
            case IDictionary<string, object?> dict:
                jsonObject = dict.ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.Ordinal);
                return true;
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                jsonObject = element.EnumerateObject()
                    .ToDictionary(static member => member.Name, static member => OgcPatchPayloadHelpers.ReadMember(member.Value), StringComparer.Ordinal);
                return true;
            default:
                jsonObject = null;
                return false;
        }
    }

    private static bool TryReadLong(JsonElement value, out long result)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out result))
        {
            return true;
        }

        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
        {
            return true;
        }

        result = 0;
        return false;
    }

    private static bool TryGetBatchEventOperation(
        BatchOperationModel operation,
        BatchOperationResult result,
        PreparedBatchOperation? preparedOperation,
        long? operationObjectId,
        out string eventOperation,
        out long objectId)
    {
        eventOperation = "update";
        objectId = 0;

        if (!result.IsSuccess)
        {
            return false;
        }

        var normalized = operation.Type.Trim().ToUpperInvariant();
        switch (normalized)
        {
            case "CREATE":
                if (operationObjectId.HasValue)
                {
                    objectId = operationObjectId.Value;
                    eventOperation = "create";
                    return true;
                }

                if (!long.TryParse(result.FeatureId, NumberStyles.Integer, CultureInfo.InvariantCulture, out objectId))
                {
                    return false;
                }

                eventOperation = "create";
                return true;
            case "UPDATE":
                if (preparedOperation?.ObjectId is not long updateObjectId)
                {
                    return false;
                }

                objectId = updateObjectId;
                eventOperation = "update";
                return true;
            case "DELETE":
                if (preparedOperation?.ObjectId is not long deleteObjectId)
                {
                    return false;
                }

                objectId = deleteObjectId;
                eventOperation = "delete";
                return true;
            default:
                return false;
        }
    }

    internal enum BatchOperationKind
    {
        Create,
        Update,
        Delete
    }

    internal sealed record PreparedBatchOperation(
        BatchOperationKind OperationKind,
        BatchOperationModel Operation,
        Feature? Feature,
        long? ObjectId)
    {
        public int Index { get; init; }

        // True when the existing row resolved during prepare carried a non-null
        // geometry; used to mark batch Update (Replace-mode) operations as a
        // geometry change when the request body lacks geometry but the operation
        // would still clear an existing non-null value. Defaults to false for
        // Create operations (no existing row) and is irrelevant for Delete (the
        // outbox payload always defaults to GeometryChanged=false on deletes).
        public bool ExistingHadGeometry { get; init; }

        // The row a delete resolved during prepare, so a delete hook can judge it.
        public Feature? StoredFeature { get; init; }
    }

    private sealed record PreparedBatchValidationResult(
        PreparedBatchOperation? Operation,
        BatchOperationResult? ErrorResult)
    {
        public bool IsValid => Operation != null;

        public static PreparedBatchValidationResult Success(PreparedBatchOperation operation)
            => new(operation, null);

        public static PreparedBatchValidationResult Failure(BatchOperationResult errorResult)
            => new(null, errorResult);
    }

    private sealed record PreparedBatchPlan(
        FeatureEditBatch EditBatch,
        ImmutableArray<PreparedBatchOperation> PreparedOperations,
        List<BatchOperationResult>? ShortCircuitResults);

    private sealed class BatchPreparationState
    {
        public HashSet<long> DeletedObjectIds { get; } = [];
    }

    private sealed record PatchRequest(
        string? FeatureId,
        bool HasGeometry,
        SimpleGeoJsonGeometry? Geometry,
        bool HasProperties,
        Dictionary<string, object?>? Properties);

    private GeoJsonFeature ToOgcFeature(
        Feature feature,
        MetadataV2Object resource,
        AxisOrder axisOrder,
        ImmutableArray<Link>? links = null)
        => OgcGeoJsonFeatureBuilder.Create(
            feature,
            resource,
            axisOrder,
            _geometryServices,
            links: links);

    private static partial class Log
    {
        [LoggerMessage(EventId = 5220, Level = LogLevel.Error, Message = "OGC batch transaction failed for collection {CollectionId}")]
        public static partial void BatchTransactionFailed(ILogger logger, string collectionId, Exception exception);

        [LoggerMessage(EventId = 5221, Level = LogLevel.Error, Message = "OGC batch operation failed for collection {CollectionId}, operation {OperationId}")]
        public static partial void BatchOperationFailed(ILogger logger, string collectionId, string operationId, Exception exception);

        [LoggerMessage(EventId = 5222, Level = LogLevel.Error, Message = "OGC replace feature failed for collection {CollectionId}")]
        public static partial void ReplaceFeatureFailed(ILogger logger, string collectionId, Exception exception);

        [LoggerMessage(EventId = 5223, Level = LogLevel.Error, Message = "OGC patch feature failed for collection {CollectionId}")]
        public static partial void PatchFeatureFailed(ILogger logger, string collectionId, Exception exception);

        [LoggerMessage(EventId = 5224, Level = LogLevel.Warning, Message = "OGC replace feature conflict for collection {CollectionId}, feature {FeatureId}")]
        public static partial void ReplaceFeatureConflict(ILogger logger, string collectionId, string featureId);

        [LoggerMessage(EventId = 5225, Level = LogLevel.Warning, Message = "OGC replace feature not found for collection {CollectionId}, feature {FeatureId}")]
        public static partial void ReplaceFeatureNotFound(ILogger logger, string collectionId, string featureId);

        [LoggerMessage(EventId = 5226, Level = LogLevel.Warning, Message = "OGC replace feature invalid payload for collection {CollectionId}, feature {FeatureId}: {Reason}")]
        public static partial void ReplaceFeatureInvalidPayload(ILogger logger, string collectionId, string featureId, string reason);

        [LoggerMessage(EventId = 5227, Level = LogLevel.Warning, Message = "OGC patch feature conflict for collection {CollectionId}, feature {FeatureId}")]
        public static partial void PatchFeatureConflict(ILogger logger, string collectionId, string featureId);

        [LoggerMessage(EventId = 5228, Level = LogLevel.Warning, Message = "OGC patch feature not found for collection {CollectionId}, feature {FeatureId}")]
        public static partial void PatchFeatureNotFound(ILogger logger, string collectionId, string featureId);

        [LoggerMessage(EventId = 5229, Level = LogLevel.Warning, Message = "OGC patch feature invalid payload for collection {CollectionId}, feature {FeatureId}: {Reason}")]
        public static partial void PatchFeatureInvalidPayload(ILogger logger, string collectionId, string featureId, string reason);

        [LoggerMessage(EventId = 5233, Level = LogLevel.Warning, Message = "Feature-change publish failed after OGC mutation succeeded for layer {LayerId}, object {ObjectId}.")]
        public static partial void FeatureChangePublishFailed(ILogger logger, int layerId, long objectId, Exception exception);

        [LoggerMessage(EventId = 5234, Level = LogLevel.Error, Message = "OGC batch transaction failed for collection {CollectionId} with status {StatusCode}")]
        public static partial void BatchTransactionFailedStatus(ILogger logger, string collectionId, int statusCode);
    }
}
