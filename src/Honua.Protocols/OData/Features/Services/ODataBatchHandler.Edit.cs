// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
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
        var conversion = await _editParameterAdapter.ConvertAsync(request, resource, cancellationToken);
        if (!conversion.IsSuccess || conversion.EditRequest == null || conversion.Transaction == null)
        {
            return (null, conversion.ErrorMessage ?? "Invalid OData edit request.");
        }

        var validation = _editProcessor.ValidateEdit(conversion.EditRequest.Value, resource);
        if (!validation.IsValid)
        {
            return (null, validation.ErrorMessage ?? "Invalid OData edit request.");
        }

        var transactionValidation = _editProcessor.ValidateTransaction(conversion.Transaction.Value, resource);
        if (!transactionValidation.IsValid)
        {
            return (null, transactionValidation.ErrorMessage ?? "Invalid OData edit request.");
        }

        var optimizedRequest = _editProcessor.OptimizeEdit(conversion.EditRequest.Value, resource);
        var editBatch = _editProcessor.ToFeatureEditBatch(optimizedRequest, resource) with
        {
            RollbackOnFailure = rollbackOnFailure
        };

        return (editBatch, null);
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
            feature, objectId, GetHeaderValue(request.Headers, "If-Match"), GetHeaderValue(request.Headers, "If-None-Match"));
        return edit with
        {
            Payload = edit.Payload with
            {
                GeometrySpecified = TryGetGeometrySpecified(request.Body)
            }
        };
    }

    private static async Task<string?> DescribeMissingReplaceFieldsAsync(
        HttpContext context, MetadataV2Object resource, Dictionary<string, object?> body)
    {
        var callerSchema = await CallerVisibleSchema.HideMaskedFieldsAsync(context, resource, context.RequestAborted).ConfigureAwait(false);
        return ODataFeaturePayloadParser.TryParse(body, out var payload, out _)
            ? EditProcessor.DescribeReplaceAttributeRejection(callerSchema, payload.Attributes)
            : null;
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

    private readonly record struct BatchFeatureBodyInput(
        Dictionary<string, object?> Body,
        ODataBatchLayerContext Layer)
    {
        public long? ObjectId { get; init; }
        public Feature? Existing { get; init; }
        public ODataNumberEncoding NumberEncoding { get; init; }
    }

    private static ODataNumberEncoding ResolveRequestNumberEncoding(Dictionary<string, string>? headers)
    {
        if (headers is null)
        {
            return ODataNumberEncoding.Standard;
        }

        foreach (var header in headers)
        {
            if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                return ODataProtocolHeaders.IsIeee754CompatibleMediaType(header.Value)
                    ? ODataNumberEncoding.Ieee754Compatible
                    : ODataNumberEncoding.Standard;
            }
        }

        return ODataNumberEncoding.Standard;
    }

    private Task<Feature> CreateFeatureFromRequestAsync(
        ODataBatchRequestItem request,
        ODataBatchLayerContext layer,
        CancellationToken cancellationToken)
        => CreateFeatureFromBodyAsync(
            new BatchFeatureBodyInput(request.Body!, layer) { NumberEncoding = ResolveRequestNumberEncoding(request.Headers) },
            cancellationToken);

    private Task<Feature> UpdateFeatureFromRequestAsync(
        ODataBatchRequestItem request,
        (ODataBatchLayerContext Layer, long ObjectId, Feature? Existing) target,
        CancellationToken cancellationToken)
        => CreateFeatureFromBodyAsync(
            new BatchFeatureBodyInput(request.Body!, target.Layer)
            {
                ObjectId = target.ObjectId,
                Existing = target.Existing,
                NumberEncoding = ResolveRequestNumberEncoding(request.Headers)
            },
            cancellationToken);

    private async Task<Feature> CreateFeatureFromBodyAsync(
        BatchFeatureBodyInput input,
        CancellationToken cancellationToken = default)
    {
        var (body, layer) = input;
        var objectId = input.ObjectId;
        var existing = input.Existing;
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
            var crsResolution = await ODataCrsUtilities.TryResolveGeometryCrsAsync(
                _crsRegistry,
                payload.Geometry,
                layer.Srid,
                cancellationToken);
            if (!crsResolution.IsValid)
            {
                throw new ArgumentException(crsResolution.ErrorMessage ?? "Unsupported geometry CRS.");
            }

            var conversion = ODataGeometryConverter.ConvertGeometryToWkb(
                _geometryService,
                payload.Geometry,
                layer.Srid,
                crsResolution.Definition);

            if (!conversion.IsSuccess)
            {
                throw new ArgumentException(conversion.ErrorMessage ?? "Invalid geometry.");
            }

            geometry = conversion.Wkb;

            var geometryValidation = await _mutationValidator.ValidateGeometryAsync(layer.Resource, geometry, cancellationToken);
            if (!geometryValidation.IsValid)
            {
                throw new ArgumentException($"Invalid geometry: {geometryValidation.ErrorMessage}");
            }

            geometry = geometryValidation.Geometry;
        }
        else if (payload.GeometrySpecified)
        {
            geometry = null;
        }

        // Send only validated submitted attributes; PATCH sets PreserveOmittedMaskedAttributes
        // so untouched stored values (including numbers outside Int64/double) stay verbatim.
        var attributes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        var exactAttributes = ODataExactNumbers.Read(payload.Attributes, layer.Resource, input.NumberEncoding);
        EnsureNoMaskedAttributesSubmitted(layer, exactAttributes);
        var submittedAttributes = existing.HasValue
            ? UpdateEchoes.Omit(layer.Resource, exactAttributes, existing.Value.Attributes)
            : exactAttributes;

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

    private static void EnsureNoMaskedAttributesSubmitted(
        ODataBatchLayerContext layer,
        IReadOnlyDictionary<string, object?> submittedAttributes)
    {
        if (layer.CallerSchema is not { } callerSchema || submittedAttributes.Count == 0)
        {
            return;
        }

        var schemaHidden = layer.Resource.HiddenSchemaFieldNames();
        foreach (var key in submittedAttributes.Keys)
        {
            if (callerSchema.IsHiddenSchemaField(key) && !schemaHidden.Contains(key))
            {
                throw new ArgumentException($"Unknown field '{key}'.");
            }
        }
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

    private string? DescribeFailedPrecondition(ODataBatchRequestItem request, ODataBatchLayerContext layer, Feature feature)
        => ConditionsOf(request) is { IsEmpty: false } conditions
            ? conditions.DescribeFailure(_etagService, FeatureVersionToken.Compute(feature, layer.CallerSchema ?? layer.Resource))
            : null;

    private static ODataEditConditions ConditionsOf(ODataBatchRequestItem request)
    {
        var beforeV401 = ODataProtocolHeaders.IsPayloadBeforeV401(
            GetHeaderValue(request.Headers, ODataProtocolHeaders.ODataVersionHeader),
            GetHeaderValue(request.Headers, ODataProtocolHeaders.ODataMaxVersionHeader));
        return new ODataEditConditions(
            GetHeaderValue(request.Headers, "If-Match"),
            GetHeaderValue(request.Headers, "If-None-Match"),
            beforeV401 ? null : ODataFeaturePayloadParser.ReadETag(request.Body));
    }

    private static Dictionary<string, string>? WithInheritedVersions(
        Dictionary<string, string>? partHeaders, IHeaderDictionary batchHeaders)
    {
        string[] versionHeaders = [ODataProtocolHeaders.ODataVersionHeader, ODataProtocolHeaders.ODataMaxVersionHeader];
        var inherited = versionHeaders
            .Where(name => batchHeaders.ContainsKey(name) && GetHeaderValue(partHeaders, name) is null)
            .ToDictionary(static name => name, name => batchHeaders[name].ToString(), StringComparer.OrdinalIgnoreCase);
        if (inherited.Count == 0)
        {
            return partHeaders;
        }

        foreach (var (name, value) in partHeaders ?? [])
        {
            inherited[name] = value;
        }

        return inherited;
    }

    private static void RegisterPrecondition(
        Dictionary<int, List<FeatureEditPrecondition>> preconditionsByLayer,
        int layerId,
        long objectId,
        ODataEditConditions conditions,
        Feature existing,
        bool requireSnapshot = false)
    {
        if (!requireSnapshot && conditions.IsEmpty)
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
