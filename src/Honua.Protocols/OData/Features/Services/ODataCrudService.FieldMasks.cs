// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataCrudService
{
    private async Task<MetadataV2Object?> ResolveCallerSchemaAsync(
        MetadataV2Object resource,
        CancellationToken cancellationToken)
        => _httpContextAccessor?.HttpContext is { RequestServices: { } services } httpContext
            && services.GetService<IFieldMaskSource>() is not null
            ? await CallerVisibleSchema.HideMaskedFieldsAsync(httpContext, resource, cancellationToken).ConfigureAwait(false)
            : null;

    private static string? FindMaskedAttributeRejection(
        MetadataV2Object resource,
        MetadataV2Object? callerSchema,
        IReadOnlyDictionary<string, object?> submitted)
    {
        if (callerSchema is null || submitted.Count == 0)
        {
            return null;
        }

        var schemaHidden = resource.HiddenSchemaFieldNames();
        foreach (var key in submitted.Keys)
        {
            if (callerSchema.IsHiddenSchemaField(key) && !schemaHidden.Contains(key))
            {
                return $"Unknown field '{key}'.";
            }
        }

        return null;
    }

    private sealed record CreatedReadbackContext
    {
        public required ODataCreateRequest Request { get; init; }
        public required MetadataV2Object ReadbackResource { get; init; }
        public required int Srid { get; init; }
        public required long CreatedId { get; init; }
    }

    [RequiresPublishedLayerScope]
    private async Task<ODataCrudResult<Dictionary<string, object?>>> BuildCreateResponseAsync(
        CreatedReadbackContext readback,
        CancellationToken cancellationToken)
    {
        var request = readback.Request;
        var layerId = request.LayerId;
        var createdId = readback.CreatedId;
        var reloaded = await CommittedEditReadback.ReadOrFallbackAsync(
            () => request.Reader.GetAsync(request.StorageLayerId, createdId, cancellationToken), null, _logger).ConfigureAwait(false);

        var locationHeader = $"{request.BaseUrl}/odata/Features(LayerId={layerId},ObjectId={createdId})";
        if (reloaded is not { } createdFeature)
        {
            return ODataCrudResult<Dictionary<string, object?>>.Created(
                CommittedWriteAcknowledgement(layerId, createdId), locationHeader: locationHeader);
        }

        if (request.ReadbackMode == ODataReadbackMode.AcknowledgementOnly)
        {
            return ODataCrudResult<Dictionary<string, object?>>.Created(
                CommittedWriteAcknowledgement(layerId, createdId),
                etag: null,
                locationHeader: locationHeader,
                mutationFeature: createdFeature);
        }

        return await BuildFullCreateResponseAsync(readback, (createdFeature, locationHeader), cancellationToken).ConfigureAwait(false);
    }

    private async Task<ODataCrudResult<Dictionary<string, object?>>> BuildFullCreateResponseAsync(
        CreatedReadbackContext readback,
        (Feature Feature, string LocationHeader) created,
        CancellationToken cancellationToken)
    {
        var axisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(_crsRegistry, readback.Srid, cancellationToken);
        var responseGeometry = ODataGeometryConverter.ConvertWkbToGeometry(
            _geometryService, created.Feature.Geometry, readback.Srid, axisOrder);
        var serializedAttributes = ODataAttributeSerializer.Serialize(created.Feature.Attributes);
        var hiddenFields = readback.ReadbackResource.HiddenSchemaFieldNames();
        var payloadRequest = CreatePayloadRequest(
            readback.Request.LayerId, created.Feature, (responseGeometry, serializedAttributes, hiddenFields));
        var response = ODataUtilityService.BuildFeaturePayload(payloadRequest);
        var etag = FeatureVersionToken.Compute(created.Feature, readback.ReadbackResource);
        return ODataCrudResult<Dictionary<string, object?>>.Created(response, etag, created.LocationHeader, created.Feature);
    }
}
