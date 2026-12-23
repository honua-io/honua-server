// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private async Task<(FeatureEditBatch? Batch, string? ErrorMessage)> BuildValidatedEditBatchAsync(
        MetadataV2Object resource,
        ODataEditRequest request,
        bool rollbackOnFailure,
        CancellationToken cancellationToken)
    {
        var edit = await _editBatchBuilder.BuildAsync(request, resource, cancellationToken);
        return edit.Batch is { } batch
            ? (batch with { RollbackOnFailure = rollbackOnFailure }, null)
            : (null, edit.ErrorMessage);
    }

    private static ODataEditRequest CreateEditRequestFromFeature(
        ODataOperation operation,
        Feature feature,
        long? objectId = null,
        string? ifMatch = null,
        string? ifNoneMatch = null)
        => new()
        {
            Operation = operation,
            ObjectId = objectId,
            IfMatch = ifMatch,
            IfNoneMatch = ifNoneMatch,
            GeometryWkb = feature.Geometry,
            Payload = new ParsedFeaturePayload
            {
                Attributes = new Dictionary<string, object?>(feature.Attributes, StringComparer.OrdinalIgnoreCase)
            }
        };

    private static ODataEditRequest CreateMutationEditRequest(
        ODataBatchRequestItem request, Feature feature, long objectId)
    {
        var edit = CreateEditRequestFromFeature(
            request.Method.Equals("PATCH", StringComparison.OrdinalIgnoreCase) ? ODataOperation.Patch : ODataOperation.Update,
            feature, objectId, request.Headers?.GetValueOrDefault("If-Match"), request.Headers?.GetValueOrDefault("If-None-Match"));
        return edit with
        {
            Payload = edit.Payload with
            {
                GeometrySpecified = TryGetGeometrySpecified(request.Body)
            }
        };
    }

    private static bool TryGetGeometrySpecified(Dictionary<string, object?>? body)
    {
        if (body is null || body.Count == 0)
        {
            return false;
        }

        return ODataFeaturePayloadParser.TryParse(body, out var payload, out _)
            && payload.GeometrySpecified;
    }

    private async Task<Feature> CreateFeatureFromBodyAsync(
        Dictionary<string, object?> body,
        ODataBatchLayerContext layer,
        long? objectId = null,
        Feature? existing = null,
        CancellationToken cancellationToken = default)
    {
        if (!ODataFeaturePayloadParser.TryParse(body, out var payload, out var payloadError))
        {
            throw new ArgumentException(payloadError ?? "Invalid request body.");
        }

        if (payload.LayerId.HasValue && payload.LayerId.Value != layer.PublicLayerId)
        {
            throw new ArgumentException("LayerId in payload does not match request URL.");
        }

        byte[]? geometry = existing.HasValue ? existing.Value.Geometry : null;
        if (payload.GeometrySpecified && payload.Geometry != null)
        {
            var reading = await _geometryReader.ReadAsync(payload.Geometry, (layer.Resource, layer.Srid), cancellationToken);
            if (!reading.IsValid)
            {
                throw new ArgumentException(reading.ErrorMessage);
            }

            geometry = reading.Geometry;
        }
        else if (payload.GeometrySpecified)
        {
            geometry = null;
        }

        var attributes = existing.HasValue
            ? new Dictionary<string, object?>(existing.Value.Attributes, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        var submittedAttributes = existing.HasValue
            ? UpdateEchoes.Omit(layer.Resource, payload.Attributes, existing.Value.Attributes)
            : payload.Attributes;
        if (submittedAttributes.Count > 0)
        {
            var attributesResult = existing.HasValue || objectId.HasValue
                ? _mutationValidator.ValidateUpdate(layer.Resource,
                    new AttributeUpdate(submittedAttributes, existing?.Attributes ?? ImmutableDictionary<string, object?>.Empty), ValidationExtensions.AttributeValidationMode.Strict)
                : _mutationValidator.ValidateAttributes(layer.Resource, submittedAttributes, ValidationExtensions.AttributeValidationMode.Strict);
            if (!attributesResult.IsValid)
            {
                throw new ArgumentException(attributesResult.ErrorMessage ?? "Invalid attributes.");
            }

            foreach (var kvp in attributesResult.Value!)
            {
                attributes[kvp.Key] = kvp.Value;
            }
        }

        return Feature.Create(
            objectId ?? 0,
            geometry,
            attributes.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));
    }

    private async ValueTask<AxisOrder> ResolveAxisOrderAsync(ODataBatchLayerContext layer, CancellationToken cancellationToken)
    {
        if (_axisOrderCache.TryGetValue(layer.PublicLayerId, out var axisOrder))
        {
            return axisOrder;
        }

        axisOrder = await ODataCrsUtilities.ResolveAxisOrderAsync(
            _crsRegistry,
            layer.Srid,
            cancellationToken);
        _axisOrderCache[layer.PublicLayerId] = axisOrder;
        return axisOrder;
    }

    private string? DescribePreconditionFailure(ODataBatchLayerContext layer, Feature feature, Dictionary<string, string>? headers)
    {
        var preconditions = new ODataPreconditions(GetHeaderValue(headers, "If-Match"), GetHeaderValue(headers, "If-None-Match"));
        return preconditions.IsEmpty
            ? null
            : preconditions.DescribeFailure(_etagService, FeatureVersionToken.Compute(feature, layer.Resource));
    }

    private static void RegisterPrecondition(
        Dictionary<int, List<FeatureEditPrecondition>> preconditionsByLayer,
        int layerId,
        long objectId,
        Dictionary<string, string>? headers,
        Feature existing,
        bool requireSnapshot = false)
    {
        var ifMatch = GetHeaderValue(headers, "If-Match");
        var ifNoneMatch = GetHeaderValue(headers, "If-None-Match");
        if (!requireSnapshot && string.IsNullOrWhiteSpace(ifMatch) && string.IsNullOrWhiteSpace(ifNoneMatch))
        {
            return;
        }

        if (!preconditionsByLayer.TryGetValue(layerId, out var list))
        {
            list = new List<FeatureEditPrecondition>();
            preconditionsByLayer[layerId] = list;
        }

        list.Add(new FeatureEditPrecondition
        {
            ObjectId = objectId,
            ExpectedStateToken = FeatureStateToken.FromReadSnapshot(existing)
        });
    }

    private static string? GetHeaderValue(Dictionary<string, string>? headers, string name)
    {
        if (headers == null)
        {
            return null;
        }

        return headers.FirstOrDefault(kvp => kvp.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    }
}
