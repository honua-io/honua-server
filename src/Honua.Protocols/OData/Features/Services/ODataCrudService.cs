// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed class ODataCrudLog;

internal sealed record ODataCrudDependencies(
    IResourceValidator ResourceValidator,
    IFeatureReader FeatureReader,
    IFeatureWriter FeatureWriter,
    IGeometryService GeometryService,
    ICrsRegistry CrsRegistry,
    IETagService ETagService,
    FeatureMutationValidator MutationValidator,
    IEditParameterAdapter<ODataEditRequest> EditParameterAdapter,
    IEditProcessor EditProcessor,
    IHttpContextAccessor? HttpContextAccessor = null);

internal sealed partial class ODataCrudService
{
    private readonly IResourceValidator _resourceValidator;
    private readonly IFeatureReader _featureReader;
    private readonly IFeatureWriter _featureWriter;
    private readonly IGeometryService _geometryService;
    private readonly ICrsRegistry _crsRegistry;
    private readonly IETagService _etagService;
    private readonly FeatureMutationValidator _mutationValidator;
    private readonly IEditParameterAdapter<ODataEditRequest> _editParameterAdapter;
    private readonly IEditProcessor _editProcessor;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly ILogger<ODataCrudLog> _logger;

    public ODataCrudService(
        ODataCrudDependencies dependencies,
        ILogger<ODataCrudLog> logger)
    {
        ArgumentNullException.ThrowIfNull(dependencies);

        _resourceValidator = dependencies.ResourceValidator ?? throw new ArgumentNullException(nameof(dependencies), "ResourceValidator is required.");
        _featureReader = dependencies.FeatureReader ?? throw new ArgumentNullException(nameof(dependencies), "FeatureReader is required.");
        _featureWriter = dependencies.FeatureWriter ?? throw new ArgumentNullException(nameof(dependencies), "FeatureWriter is required.");
        _geometryService = dependencies.GeometryService ?? throw new ArgumentNullException(nameof(dependencies), "GeometryService is required.");
        _crsRegistry = dependencies.CrsRegistry ?? throw new ArgumentNullException(nameof(dependencies), "CrsRegistry is required.");
        _etagService = dependencies.ETagService ?? throw new ArgumentNullException(nameof(dependencies), "ETagService is required.");
        _mutationValidator = dependencies.MutationValidator ?? throw new ArgumentNullException(nameof(dependencies), "MutationValidator is required.");
        _editParameterAdapter = dependencies.EditParameterAdapter ?? throw new ArgumentNullException(nameof(dependencies), "EditParameterAdapter is required.");
        _editProcessor = dependencies.EditProcessor ?? throw new ArgumentNullException(nameof(dependencies), "EditProcessor is required.");
        _httpContextAccessor = dependencies.HttpContextAccessor;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task<ODataCrudResult<Dictionary<string, object?>>> GetFeatureAsync(
        int layerId,
        long objectId,
        string baseUrl,
        CancellationToken cancellationToken = default)
        => GetFeatureAsync(layerId, objectId, baseUrl, _featureReader, layerId, cancellationToken);

    public Task<ODataCrudResult<Dictionary<string, object?>>> GetFeatureAsync(
        int layerId,
        long objectId,
        string baseUrl,
        IFeatureReader reader,
        int storageLayerId,
        CancellationToken cancellationToken = default)
        => GetFeatureAsync(layerId, objectId, baseUrl, reader, storageLayerId, null, cancellationToken);

    public async Task<ODataCrudResult<Dictionary<string, object?>>> GetFeatureAsync(
        int layerId,
        long objectId,
        string baseUrl,
        IFeatureReader reader,
        int storageLayerId,
        MetadataV2Object? resolvedResource,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // HTTP callers already resolved and authorized the OData publication. Keep
            // that exact resource: a generic integer lookup can select a raster sidecar
            // sharing this layer index and lose the feature schema and access decision.
            var layerResult = resolvedResource is not null
                ? ResourceValidationResult.Success(resolvedResource)
                : await _resourceValidator.ValidateLayerV2Async(layerId, cancellationToken).ConfigureAwait(false);
            if (!layerResult.IsValid)
            {
                return CreateLayerErrorResult<Dictionary<string, object?>>(layerResult, layerId);
            }

            // Get the feature
            var feature = await reader.GetAsync(storageLayerId, objectId, cancellationToken);
            if (feature == null)
            {
                return ODataCrudResult<Dictionary<string, object?>>.NotFound($"Feature {objectId} not found in layer {layerId}");
            }

            // Feature is guaranteed to be non-null after the null check
            var featureValue = feature.Value;
            var resource = layerResult.Resource!;
            var srid = resource.ReadSrid() ?? 4326;
            var axisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(
                _crsRegistry,
                srid,
                cancellationToken);
            var geometry = ODataGeometryConverter.ConvertWkbToGeometry(
                _geometryService,
                featureValue.Geometry,
                srid,
                axisOrder);
            var attributes = ODataAttributeSerializer.Serialize(featureValue.Attributes);
            var hiddenFields = resource.HiddenSchemaFieldNames();
            var payloadRequest = CreatePayloadRequest(layerId, featureValue, (geometry, attributes, hiddenFields));
            var response = ODataUtilityService.BuildFeaturePayload(payloadRequest);
            var etag = ComputeFeatureEtag(payloadRequest);

            return ODataCrudResult<Dictionary<string, object?>>.Success(response, etag);
        }
        // Intentional broad catch: request-handling boundary; already logged
        // (Log.GetFeatureFailed) and mapped to an OData-format error result.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.GetFeatureFailed(_logger, layerId, objectId, ex);
            return MapRequestFailure<Dictionary<string, object?>>(ex, "An error occurred processing the OData request");
        }
    }

    public async Task<ODataCrudResult<Dictionary<string, object?>>> CreateFeatureAsync(
        ODataCreateRequest request, CancellationToken cancellationToken = default)
    {
        var (layerId, payload, baseUrl, storageLayerId, resolvedResource, reader) = request;
        try
        {
            // HTTP callers already resolved and authorized the OData publication. Keep
            // that exact resource: a generic integer lookup can select a raster sidecar
            // sharing this layer index and lose the feature schema and access decision.
            var layerResult = resolvedResource is not null
                ? ResourceValidationResult.Success(resolvedResource)
                : await _resourceValidator.ValidateLayerV2Async(layerId, cancellationToken).ConfigureAwait(false);
            if (!layerResult.IsValid)
            {
                return CreateLayerErrorResult<Dictionary<string, object?>>(layerResult, layerId);
            }

            var resource = layerResult.Resource!;
            var srid = resource.ReadSrid() ?? 4326;

            // Parse and validate geometry if provided
            var geometryResult = await ProcessGeometryAsync(resource, payload.Geometry, srid, cancellationToken);
            if (!geometryResult.IsValid)
            {
                return ODataCrudResult<Dictionary<string, object?>>.BadRequest(geometryResult.ErrorMessage!);
            }

            var attributesResult = resource.ValidateAttributesV2(
                payload.Attributes,
                ValidationExtensions.AttributeValidationMode.Strict);
            if (!attributesResult.IsValid)
            {
                return ODataCrudResult<Dictionary<string, object?>>.BadRequest(attributesResult.ErrorMessage ?? "Invalid attributes.");
            }

            var validatedAttributes = attributesResult.Value!;

            var editResult = await ExecuteEditAsync(
                new ODataMutationTarget(storageLayerId, resource, reader) { PublicLayerId = layerId },
                new ODataEditRequest
                {
                    Operation = ODataOperation.Create,
                    GeometryWkb = geometryResult.Geometry,
                    Payload = new ParsedFeaturePayload
                    {
                        Geometry = payload.Geometry,
                        GeometrySpecified = payload.GeometrySpecified,
                        Attributes = new Dictionary<string, object?>(validatedAttributes, StringComparer.OrdinalIgnoreCase)
                    }
                },
                cancellationToken);
            if (!editResult.IsSuccess)
            {
                return FromEditFailure<Dictionary<string, object?>>(editResult, "Invalid request data.");
            }

            var createdId = editResult.Result?.CreateResults.FirstOrDefault(result => result.IsSuccess).ObjectId;
            if (!createdId.HasValue)
            {
                return FirstFailedRow(editResult.Result?.CreateResults) is { } failedCreate
                    ? FromFailedRow<Dictionary<string, object?>>(failedCreate, "An error occurred creating the feature")
                    : ODataCrudResult<Dictionary<string, object?>>.Error("An error occurred creating the feature");
            }

            Feature? reloaded = null;
            var readbackUnavailable = false;
            try
            {
                reloaded = await reader.GetAsync(storageLayerId, createdId.Value, cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ResourceAccessDeniedException)
            {
                readbackUnavailable = true;
            }

            // The insert already committed. A missing, cancelled or denied readback still
            // acknowledges the writer result instead of turning the create into a 500.
            // Defaults, triggers, and canonicalization can change the stored row, so
            // that acknowledgement is the new identity only: no representation and no
            // ETag built from the submitted create.
            var locationHeader = $"{baseUrl}/odata/Features(LayerId={layerId},ObjectId={createdId.Value})";
            var observedReadback = reloaded.HasValue && !readbackUnavailable;
            if (!observedReadback)
            {
                var acknowledgement = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["ObjectId"] = createdId.Value,
                    ["LayerId"] = layerId,
                };
                return ODataCrudResult<Dictionary<string, object?>>.Created(acknowledgement, locationHeader: locationHeader);
            }

            var createdFeature = reloaded!.Value;
            var axisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(
                _crsRegistry,
                srid,
                cancellationToken);
            var responseGeometry = ODataGeometryConverter.ConvertWkbToGeometry(
                _geometryService,
                createdFeature.Geometry,
                srid,
                axisOrder);
            var serializedAttributes = ODataAttributeSerializer.Serialize(createdFeature.Attributes);
            var hiddenFields = resource.HiddenSchemaFieldNames();
            var payloadRequest = CreatePayloadRequest(layerId, createdFeature, (responseGeometry, serializedAttributes, hiddenFields));
            var response = ODataUtilityService.BuildFeaturePayload(payloadRequest);
            var etag = ComputeFeatureEtag(payloadRequest);
            return ODataCrudResult<Dictionary<string, object?>>.Created(response, etag, locationHeader, createdFeature);
        }
        catch (ResourceConflictException ex)
        {
            Log.CreateFeatureFailed(_logger, layerId, ex);
            return ODataCrudResult<Dictionary<string, object?>>.Conflict("A conflicting feature already exists.");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or NotSupportedException)
        {
            Log.CreateFeatureFailed(_logger, layerId, ex);
            return ODataCrudResult<Dictionary<string, object?>>.BadRequest("Invalid request data.");
        }
        // Intentional broad catch: request-handling boundary; already logged
        // (Log.CreateFeatureFailed) and mapped to an OData-format error result.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.CreateFeatureFailed(_logger, layerId, ex);
            return MapRequestFailure<Dictionary<string, object?>>(ex, "An error occurred creating the feature");
        }
    }

    public async Task<ODataCrudResult<Dictionary<string, object?>>> UpdateFeatureAsync(
        ODataUpdateRequest request, CancellationToken cancellationToken = default)
    {
        var (layerId, objectId, payload, baseUrl, ifMatch, ifNoneMatch, storageLayerId,
            replace, resolvedResource, reader) = request;
        try
        {
            // HTTP callers already resolved and authorized the OData publication. Keep
            // that exact resource: a generic integer lookup can select a raster sidecar
            // sharing this layer index and lose the feature schema and access decision.
            var layerResult = resolvedResource is not null
                ? ResourceValidationResult.Success(resolvedResource)
                : await _resourceValidator.ValidateLayerV2Async(layerId, cancellationToken).ConfigureAwait(false);
            if (!layerResult.IsValid)
            {
                return CreateLayerErrorResult<Dictionary<string, object?>>(layerResult, layerId);
            }

            var resource = layerResult.Resource!;
            var srid = resource.ReadSrid() ?? 4326;

            // Get existing feature to merge with update
            var existingFeature = await reader.GetAsync(storageLayerId, objectId, cancellationToken);
            if (existingFeature == null)
            {
                return ODataCrudResult<Dictionary<string, object?>>.NotFound($"Feature {objectId} not found in layer {layerId}");
            }

            // Feature is guaranteed to be non-null after the null check
            var existingFeatureValue = existingFeature.Value;

            var axisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(
                _crsRegistry,
                srid,
                cancellationToken);
            var currentGeometry = ODataGeometryConverter.ConvertWkbToGeometry(
                _geometryService,
                existingFeatureValue.Geometry,
                srid,
                axisOrder);
            var hiddenFields = resource.HiddenSchemaFieldNames();
            var currentAttributes = ODataAttributeSerializer.Serialize(existingFeatureValue.Attributes);
            var currentEtag = ComputeFeatureEtag(CreatePayloadRequest(layerId, existingFeatureValue, (currentGeometry, currentAttributes, hiddenFields)));

            if (!string.IsNullOrWhiteSpace(ifMatch) &&
                !_etagService.MatchesPrecondition(ifMatch, currentEtag))
            {
                return ODataCrudResult<Dictionary<string, object?>>.PreconditionFailed(
                    "ETag does not match the current resource.");
            }

            if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
                !_etagService.IsModified(ifNoneMatch, currentEtag))
            {
                return ODataCrudResult<Dictionary<string, object?>>.PreconditionFailed(
                    "Resource has not changed.");
            }

            // PATCH merges a read snapshot, so protect that snapshot inside the write
            // transaction even without If-Match. Otherwise an omitted property or
            // geometry could overwrite a concurrent edit. Unconditional PUT is a replacement.
            var expectedStateToken = !replace || !string.IsNullOrWhiteSpace(ifMatch)
                ? FeatureStateToken.FromReadSnapshot(existingFeatureValue)
                : null;

            // PATCH preserves omitted geometry; PUT replaces it with null unless supplied.
            byte[]? geometryBytes = replace ? null : existingFeatureValue.Geometry;
            if (payload.GeometrySpecified && payload.Geometry != null)
            {
                var geometryResult = await ProcessGeometryAsync(resource, payload.Geometry, srid, cancellationToken);
                if (!geometryResult.IsValid)
                {
                    return ODataCrudResult<Dictionary<string, object?>>.BadRequest(geometryResult.ErrorMessage!);
                }
                geometryBytes = geometryResult.Geometry;
            }
            else if (payload.GeometrySpecified)
            {
                geometryBytes = null;
            }

            // PATCH merges attributes; PUT replaces them with the supplied open-type payload.
            var mergedAttributes = replace
                ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, object?>(existingFeatureValue.Attributes, StringComparer.OrdinalIgnoreCase);
            var submittedAttributes = UpdateEchoes.Omit(resource, payload.Attributes, existingFeatureValue.Attributes);
            if (submittedAttributes.Count > 0)
            {
                var attributesResult = resource.ValidateAttributesV2(
                    submittedAttributes,
                    ValidationExtensions.AttributeValidationMode.Strict,
                    isUpdate: true);
                if (!attributesResult.IsValid)
                {
                    return ODataCrudResult<Dictionary<string, object?>>.BadRequest(
                        attributesResult.ErrorMessage ?? "Invalid attributes.");
                }

                foreach (var kvp in attributesResult.Value!)
                {
                    mergedAttributes[kvp.Key] = kvp.Value;
                }
            }

            var operation = replace ? ODataOperation.Update : ODataOperation.Patch;
            var editResult = await ExecuteEditAsync(
                new ODataMutationTarget(storageLayerId, resource, reader) { PublicLayerId = layerId },
                new ODataEditRequest
                {
                    Operation = operation,
                    ObjectId = objectId,
                    IfMatch = ifMatch,
                    IfNoneMatch = ifNoneMatch,
                    ExpectedStateToken = expectedStateToken,
                    GeometryWkb = geometryBytes,
                    Payload = new ParsedFeaturePayload
                    {
                        Geometry = payload.Geometry,
                        GeometrySpecified = payload.GeometrySpecified,
                        Attributes = mergedAttributes
                    }
                },
                cancellationToken);
            if (!editResult.IsSuccess)
            {
                return FromEditFailure<Dictionary<string, object?>>(editResult, "Invalid request data.");
            }

            if (editResult.Result is { } updateEditResult &&
                updateEditResult.UpdateResults.Any(static result => result.IsPreconditionFailure))
            {
                if (!string.IsNullOrWhiteSpace(ifMatch) || !string.IsNullOrWhiteSpace(ifNoneMatch))
                {
                    var current = updateEditResult.UpdateResults.First(static result => result.IsPreconditionFailure).PreconditionFailureFeature;
                    if (!current.HasValue && !string.IsNullOrWhiteSpace(ifMatch))
                    {
                        return ODataCrudResult<Dictionary<string, object?>>.PreconditionFailed("Resource no longer exists.");
                    }
                    if (current.HasValue)
                    {
                        var geometry = ODataGeometryConverter.ConvertWkbToGeometry(_geometryService, current.Value.Geometry, srid, axisOrder);
                        var attributes = ODataAttributeSerializer.Serialize(current.Value.Attributes);
                        var latestEtag = ComputeFeatureEtag(CreatePayloadRequest(layerId, current.Value, (geometry, attributes, hiddenFields)));
                        if ((!string.IsNullOrWhiteSpace(ifMatch) && !_etagService.MatchesPrecondition(ifMatch, latestEtag)) ||
                            (!string.IsNullOrWhiteSpace(ifNoneMatch) && !_etagService.IsModified(ifNoneMatch, latestEtag)))
                        {
                            return ODataCrudResult<Dictionary<string, object?>>.PreconditionFailed("The conditional request does not match the current resource.");
                        }
                    }
                }

                return ODataCrudResult<Dictionary<string, object?>>.Conflict(
                    "The feature changed during the update. Read the current resource and retry the update.");
            }

            if (FirstFailedRow(editResult.Result?.UpdateResults) is { } failedUpdate)
            {
                return FromFailedRow<Dictionary<string, object?>>(failedUpdate, "An error occurred updating the feature");
            }

            var result = await reader.GetAsync(storageLayerId, objectId, cancellationToken);
            if (!result.HasValue)
            {
                return ODataCrudResult<Dictionary<string, object?>>.NotFound($"Feature {objectId} not found in layer {layerId}");
            }

            var responseGeometry = ODataGeometryConverter.ConvertWkbToGeometry(
                _geometryService,
                result.Value.Geometry,
                srid,
                axisOrder);
            var serializedAttributes = ODataAttributeSerializer.Serialize(result.Value.Attributes);
            var payloadRequest = CreatePayloadRequest(layerId, result.Value, (responseGeometry, serializedAttributes, hiddenFields));
            var response = ODataUtilityService.BuildFeaturePayload(payloadRequest);
            var etag = ComputeFeatureEtag(payloadRequest);

            return ODataCrudResult<Dictionary<string, object?>>.Success(response, etag, result.Value);
        }
        catch (ResourceNotFoundException ex)
        {
            Log.UpdateFeatureNotFound(_logger, layerId, objectId, ex);
            return ODataCrudResult<Dictionary<string, object?>>.NotFound($"Feature {objectId} not found in layer {layerId}");
        }
        catch (ResourceConflictException ex)
        {
            Log.UpdateFeatureFailed(_logger, layerId, objectId, ex);
            return ODataCrudResult<Dictionary<string, object?>>.Conflict("The update conflicted with existing data.");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException or NotSupportedException)
        {
            Log.UpdateFeatureFailed(_logger, layerId, objectId, ex);
            return ODataCrudResult<Dictionary<string, object?>>.BadRequest("Invalid request data.");
        }
        // Intentional broad catch: request-handling boundary; already logged
        // (Log.UpdateFeatureFailed) and mapped to an OData-format error result.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.UpdateFeatureFailed(_logger, layerId, objectId, ex);
            return MapRequestFailure<Dictionary<string, object?>>(ex, "An error occurred updating the feature");
        }
    }

    public async Task<ODataCrudResult<object>> DeleteFeatureAsync(
        ODataDeleteRequest request, CancellationToken cancellationToken = default)
    {
        var (layerId, objectId, ifMatch, ifNoneMatch, storageLayerId, resolvedResource, reader) = request;
        try
        {
            // HTTP callers already resolved and authorized the OData publication. Keep
            // that exact resource: a generic integer lookup can select a raster sidecar
            // sharing this layer index and lose the feature schema and access decision.
            var layerResult = resolvedResource is not null
                ? ResourceValidationResult.Success(resolvedResource)
                : await _resourceValidator.ValidateLayerV2Async(layerId, cancellationToken).ConfigureAwait(false);
            if (!layerResult.IsValid)
            {
                return CreateLayerErrorResult<object>(layerResult, layerId);
            }

            var resource = layerResult.Resource!;
            var srid = resource.ReadSrid() ?? 4326;

            var existingFeature = await reader.GetAsync(storageLayerId, objectId, cancellationToken);
            if (!existingFeature.HasValue)
            {
                return ODataCrudResult<object>.NotFound($"Feature {objectId} not found in layer {layerId}");
            }

            var axisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(
                _crsRegistry,
                srid,
                cancellationToken);
            var currentGeometry = ODataGeometryConverter.ConvertWkbToGeometry(
                _geometryService,
                existingFeature.Value.Geometry,
                srid,
                axisOrder);
            var currentAttributes = ODataAttributeSerializer.Serialize(existingFeature.Value.Attributes);
            var currentEtag = ComputeFeatureEtag(CreatePayloadRequest(
                layerId, existingFeature.Value, (currentGeometry, currentAttributes, resource.HiddenSchemaFieldNames())));

            if (!string.IsNullOrWhiteSpace(ifMatch) &&
                !_etagService.MatchesPrecondition(ifMatch, currentEtag))
            {
                return ODataCrudResult<object>.PreconditionFailed("ETag does not match the current resource.");
            }

            if (!string.IsNullOrWhiteSpace(ifNoneMatch) &&
                !_etagService.IsModified(ifNoneMatch, currentEtag))
            {
                return ODataCrudResult<object>.PreconditionFailed("Resource has not changed.");
            }

            // Re-validate the If-Match snapshot atomically inside the writer's
            // transaction (closes the check-then-delete TOCTOU window).
            var expectedStateToken = string.IsNullOrWhiteSpace(ifMatch)
                ? null
                : FeatureStateToken.FromReadSnapshot(existingFeature.Value);

            var editResult = await ExecuteEditAsync(
                new ODataMutationTarget(storageLayerId, resource, reader)
                {
                    PublicLayerId = layerId,
                    StoredFeature = existingFeature.Value,
                },
                new ODataEditRequest
                {
                    Operation = ODataOperation.Delete,
                    ObjectId = objectId,
                    IfMatch = ifMatch,
                    IfNoneMatch = ifNoneMatch,
                    ExpectedStateToken = expectedStateToken,
                    Payload = new ParsedFeaturePayload()
                },
                cancellationToken);
            if (!editResult.IsSuccess)
            {
                return FromEditFailure<object>(editResult, "Invalid request data.");
            }

            if (editResult.Result?.DeleteResults.Any(static result => result.IsPreconditionFailure) == true)
            {
                return ODataCrudResult<object>.PreconditionFailed("ETag does not match the current resource.");
            }

            var deleted = editResult.Result?.DeleteResults.Any(result => result.IsSuccess) == true;
            if (!deleted)
            {
                return FirstFailedRow(editResult.Result?.DeleteResults) is { } failedDelete
                    ? FromFailedRow<object>(failedDelete, "An error occurred deleting the feature")
                    : ODataCrudResult<object>.NotFound($"Feature {objectId} not found in layer {layerId}");
            }

            return ODataCrudResult<object>.NoContent(existingFeature.Value);
        }
        // Intentional broad catch: request-handling boundary; already logged
        // (Log.DeleteFeatureFailed) and mapped to an OData-format error result.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.DeleteFeatureFailed(_logger, layerId, objectId, ex);
            return MapRequestFailure<object>(ex, "An error occurred deleting the feature");
        }
    }

    private static ODataCrudResult<T> MapRequestFailure<T>(Exception exception, string fallback)
    {
        if (exception is ResourceAccessDeniedException)
        {
            return ODataCrudResult<T>.Forbidden("The operation is not permitted for this resource.");
        }

        if (ExceptionMapper.IsLayerSourceRefusal(exception))
        {
            var mapped = ExceptionMapper.Map(exception);
            return ODataCrudResult<T>.Failed(mapped.StatusCode, mapped.Detail);
        }

        return ODataCrudResult<T>.Error(fallback);
    }

    private static ODataCrudResult<T> CreateLayerErrorResult<T>(
        ResourceValidationResult<MetadataV2Object> result,
        int layerId)
    {
        var message = result.ErrorMessage ?? $"Layer {layerId} not found";
        return result.ErrorCode == ResourceValidationError.InvalidIdentifier
            ? ODataCrudResult<T>.BadRequest(message)
            : ODataCrudResult<T>.NotFound(message);
    }

    private async Task<GeometryProcessingResult> ProcessGeometryAsync(
        MetadataV2Object resource,
        ODataSpatialGeometry? geometry,
        int defaultSrid,
        CancellationToken cancellationToken)
    {
        var crsResolution = await ODataCrsUtilities.TryResolveGeometryCrsAsync(
            _crsRegistry,
            geometry,
            defaultSrid,
            cancellationToken);
        if (!crsResolution.IsValid)
        {
            return GeometryProcessingResult.Invalid(crsResolution.ErrorMessage ?? "Unsupported geometry CRS.");
        }

        var conversion = ODataGeometryConverter.ConvertGeometryToWkb(
            _geometryService,
            geometry,
            defaultSrid,
            crsResolution.Definition);
        if (!conversion.IsSuccess)
        {
            return GeometryProcessingResult.Invalid(conversion.ErrorMessage ?? "Invalid geometry.");
        }

        if (conversion.Wkb == null)
        {
            return GeometryProcessingResult.Valid(null);
        }

        var geometryValidation = await _mutationValidator.ValidateGeometryAsync(resource, conversion.Wkb, cancellationToken);
        if (!geometryValidation.IsValid)
        {
            return GeometryProcessingResult.Invalid($"Invalid geometry: {geometryValidation.ErrorMessage}");
        }

        return GeometryProcessingResult.Valid(geometryValidation.Geometry);
    }

    private async Task<UnifiedEditResult> ExecuteEditAsync(
        ODataMutationTarget target, ODataEditRequest request, CancellationToken cancellationToken)
    {
        var (storageLayerId, resource, reader) = target;
        ArgumentNullException.ThrowIfNull(resource);

        var conversion = await _editParameterAdapter.ConvertAsync(request, resource, cancellationToken)
            .ConfigureAwait(false);
        if (!conversion.IsSuccess || conversion.EditRequest == null || conversion.Transaction == null)
        {
            return UnifiedEditResult.Failure(conversion.ErrorMessage ?? "Invalid OData edit request.");
        }

        var validation = _editProcessor.ValidateEdit(conversion.EditRequest.Value, resource);
        if (!validation.IsValid)
        {
            return UnifiedEditResult.Failure(validation.ErrorMessage ?? "Invalid OData edit request.");
        }

        var transactionValidation = _editProcessor.ValidateTransaction(conversion.Transaction.Value, resource);
        if (!transactionValidation.IsValid)
        {
            return UnifiedEditResult.Failure(transactionValidation.ErrorMessage ?? "Invalid OData edit request.");
        }

        var optimizedRequest = _editProcessor.OptimizeEdit(conversion.EditRequest.Value, resource);
        var editBatch = _editProcessor.ToFeatureEditBatch(optimizedRequest, resource);
        var gate = await ODataFeatureEditGate.PrepareAsync(
            new ODataFeatureEditGate.Target(storageLayerId, resource, reader)
            {
                PublicLayerId = target.PublicLayerId,
                HttpContext = _httpContextAccessor?.HttpContext,
                StoredRows = target.StoredFeature is { } stored
                    ? new Dictionary<long, Feature> { [stored.Id] = stored }
                    : null,
            },
            editBatch,
            cancellationToken).ConfigureAwait(false);
        if (!gate.IsAllowed)
        {
            return UnifiedEditResult.Failure(
                gate.ErrorMessage,
                gate.ErrorStatusCode);
        }

        editBatch = gate.Batch;
        // Storage handle is still int-keyed at the IFeatureWriter boundary.
        var editResult = await _featureWriter.ApplyEditsAsync(storageLayerId, editBatch, cancellationToken)
            .ConfigureAwait(false);
        if (!editResult.WasRolledBack)
        {
            await ODataFeatureEditGate.RunAfterAsync(gate, editResult).ConfigureAwait(false);
        }

        return UnifiedEditResult.Success(
            editResult,
            optimizedRequest,
            conversion.Transaction.Value,
            _editParameterAdapter.ProtocolName,
            conversion.Metadata);
    }

    // UnifiedEditResult.IsSuccess means the edit reached the writer; each row says whether it was applied.
    private static EditOperationResult? FirstFailedRow(ImmutableArray<EditOperationResult>? rows)
    {
        foreach (var row in rows is { IsDefault: false } present ? present : [])
        {
            if (!row.IsSuccess)
            {
                return row;
            }
        }

        return null;
    }

    private static ODataCrudResult<T> FromFailedRow<T>(EditOperationResult row, string serverFailureMessage)
    {
        var status = EditOperationFailureStatus.Of(row);
        return EditOperationFailureStatus.IsServerFailure(status)
            ? ODataCrudResult<T>.Error(serverFailureMessage)
            : ODataCrudResult<T>.Failed(status, row.ErrorMessage ?? serverFailureMessage);
    }

    private static ODataCrudResult<T> FromEditFailure<T>(UnifiedEditResult editResult, string fallback)
    {
        var message = editResult.ErrorMessage ?? fallback;
        return editResult.ErrorStatusCode == StatusCodes.Status403Forbidden
            ? ODataCrudResult<T>.Forbidden(message)
            : ODataCrudResult<T>.BadRequest(message);
    }

    private static ODataUtilityService.ODataFeaturePayloadRequest CreatePayloadRequest(
        int layerId,
        Feature feature,
        (ODataSpatialGeometry? Geometry, IReadOnlyDictionary<string, object?> Attributes, IReadOnlySet<string>? HiddenFields) data)
        => new() { LayerId = layerId, Feature = feature, Geometry = data.Geometry, Attributes = data.Attributes, HiddenFields = data.HiddenFields };

    private string ComputeFeatureEtag(ODataUtilityService.ODataFeaturePayloadRequest request)
    {
        var payload = ODataUtilityService.BuildFeaturePayload(request);
        var json = ODataUtilityService.SerializeForEtag(payload);
        return _etagService.ComputeETag(json);
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 3005, Level = LogLevel.Error, Message = "OData get feature failed for layer {LayerId} and objectId {ObjectId}.")]
        public static partial void GetFeatureFailed(ILogger logger, int layerId, long objectId, Exception exception);

        [LoggerMessage(EventId = 3006, Level = LogLevel.Error, Message = "OData create feature failed for layer {LayerId}.")]
        public static partial void CreateFeatureFailed(ILogger logger, int layerId, Exception exception);

        [LoggerMessage(EventId = 3007, Level = LogLevel.Warning, Message = "OData update feature not found for layer {LayerId} and objectId {ObjectId}.")]
        public static partial void UpdateFeatureNotFound(ILogger logger, int layerId, long objectId, Exception exception);

        [LoggerMessage(EventId = 3008, Level = LogLevel.Error, Message = "OData update feature failed for layer {LayerId} and objectId {ObjectId}.")]
        public static partial void UpdateFeatureFailed(ILogger logger, int layerId, long objectId, Exception exception);

        [LoggerMessage(EventId = 3009, Level = LogLevel.Error, Message = "OData delete feature failed for layer {LayerId} and objectId {ObjectId}.")]
        public static partial void DeleteFeatureFailed(ILogger logger, int layerId, long objectId, Exception exception);
    }
}

internal sealed record ODataCrudResult<T>
{
    public bool IsSuccess { get; init; }
    public int StatusCode { get; init; }
    public T? Data { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ETag { get; init; }
    public string? LocationHeader { get; init; }
    internal Feature? MutationFeature { get; init; }

    private ODataCrudResult() { }

    public static ODataCrudResult<T> Success(T data, string? etag = null, Feature? mutationFeature = null)
        => new() { IsSuccess = true, StatusCode = 200, Data = data, ETag = etag, MutationFeature = mutationFeature };

    public static ODataCrudResult<T> Created(T data, string? etag = null, string? locationHeader = null, Feature? mutationFeature = null)
        => new()
        {
            IsSuccess = true,
            StatusCode = 201,
            Data = data,
            ETag = etag,
            LocationHeader = locationHeader,
            MutationFeature = mutationFeature
        };

    public static ODataCrudResult<T> NoContent(Feature? mutationFeature = null)
        => new() { IsSuccess = true, StatusCode = 204, MutationFeature = mutationFeature };

    public static ODataCrudResult<T> BadRequest(string message)
        => new() { IsSuccess = false, StatusCode = 400, ErrorMessage = message };

    public static ODataCrudResult<T> Forbidden(string message)
        => new() { IsSuccess = false, StatusCode = 403, ErrorMessage = message };

    public static ODataCrudResult<T> NotFound(string message)
        => new() { IsSuccess = false, StatusCode = 404, ErrorMessage = message };

    public static ODataCrudResult<T> Conflict(string message)
        => new() { IsSuccess = false, StatusCode = 409, ErrorMessage = message };

    public static ODataCrudResult<T> PreconditionFailed(string message)
        => new() { IsSuccess = false, StatusCode = 412, ErrorMessage = message };

    public static ODataCrudResult<T> Error(string message)
        => new() { IsSuccess = false, StatusCode = 500, ErrorMessage = message };

    public static ODataCrudResult<T> Failed(int statusCode, string message)
        => new() { IsSuccess = false, StatusCode = statusCode, ErrorMessage = message };
}

internal sealed record GeometryProcessingResult
{
    public bool IsValid { get; init; }
    public byte[]? Geometry { get; init; }
    public string? ErrorMessage { get; init; }

    private GeometryProcessingResult() { }

    public static GeometryProcessingResult Valid(byte[]? geometry)
        => new() { IsValid = true, Geometry = geometry };

    public static GeometryProcessingResult Invalid(string errorMessage)
        => new() { IsValid = false, ErrorMessage = errorMessage };
}
