// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Text;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private Dictionary<string, object?> FeatureToBody(
        Feature feature,
        ODataBatchLayerContext layer,
        AxisOrder axisOrder,
        string baseUrl,
        out string etag)
    {
        var geometry = ODataGeometryConverter.ConvertWkbToGeometry(
            _geometryService,
            feature.Geometry,
            layer.Srid,
            axisOrder);
        var readbackResource = layer.CallerSchema ?? layer.Resource;
        var hiddenFields = readbackResource.HiddenSchemaFieldNames();
        var payload = ODataUtilityService.BuildFeaturePayload(new ODataUtilityService.ODataFeaturePayloadRequest
        {
            LayerId = layer.PublicLayerId,
            Feature = feature,
            Geometry = geometry,
            HiddenFields = hiddenFields,
            PropertyTypes = ODataDynamicPropertyTypes.From(readbackResource)
        });
        etag = FeatureVersionToken.Compute(feature, readbackResource);
        payload["@odata.etag"] = etag;
        payload["@odata.context"] = ODataUtilityService.BuildContextUrl(baseUrl, "Features", isSingle: true);
        return payload;
    }

    // A JSON batch carries text as a string and any other media type as base64url (OData JSON 4.01 section 19).
    internal static ODataBatchResponse InlineRawBodies(ODataBatchResponse response)
        => new() { Responses = Array.ConvertAll(response.Responses, InlineRawBody) };

    private static ODataBatchResponseItem InlineRawBody(ODataBatchResponseItem item)
    {
        if (item.RawBody is not { } payload)
        {
            return item;
        }

        var isText = GetHeaderValue(item.Headers, ContentTypeHeader)?.StartsWith("text/", StringComparison.OrdinalIgnoreCase) == true;
        return item with { Body = isText ? Encoding.UTF8.GetString(payload) : Base64Url.EncodeToString(payload) };
    }

    private static ODataBatchResponseItem CreateSuccessResponse(
        string id,
        int status,
        object? body,
        Dictionary<string, string>? headers = null,
        Feature? mutationFeature = null,
        int? storageLayerId = null)
    {
        return new ODataBatchResponseItem
        {
            Id = id,
            Status = status,
            Headers = headers,
            Body = body,
            MutationFeature = mutationFeature,
            StorageLayerId = storageLayerId
        };
    }

    private static ODataBatchResponseItem CreateErrorResponse(string id, int status, string code, string message)
    {
        return new ODataBatchResponseItem
        {
            Id = id,
            Status = status,
            Body = new ODataError
            {
                Error = new ErrorDetails
                {
                    Code = code,
                    Message = message
                }
            }
        };
    }
}
