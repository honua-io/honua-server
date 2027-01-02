// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const string InvalidRendererJsonMessage = "classificationDef must be valid JSON.";

    private readonly record struct GenerateRendererRequest(
        IReadOnlyDictionary<string, StringValues> Values,
        int? LayerIdOverride,
        string RequiredProtocol);

    private static Task<IResult> HandleGenerateRenderer(HttpContext context)
        => HandleGenerateRendererCoreAsync(context, FeatureServerProtocolName);

    private static async Task<IResult> HandleGenerateRendererCoreAsync(
        HttpContext context,
        string requiredProtocol)
    {
        // GSR API for Python POSTs generateRenderer; accept the form/body payload
        // in addition to the query string so the POST companion behaves like the
        // sibling query operations (which all support GET+POST).
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var values = ToCaseInsensitiveDictionary(context.Request.Query);
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            var (bodyValues, readError) = await GeoServicesRequestValueHelpers.TryReadOptionalRequestValuesAsync(
                context.Request,
                cancellationToken);
            if (bodyValues == null)
            {
                if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
                {
                    return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
                }

                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid query parameters",
                    [readError ?? "Invalid request body."]);
            }

            foreach (var pair in bodyValues)
            {
                values[pair.Key] = pair.Value;
            }
        }

        return await HandleGenerateRendererCoreAsync(
            context,
            new GenerateRendererRequest(values, LayerIdOverride: null, requiredProtocol)).ConfigureAwait(false);
    }

    private static async Task<IResult> HandleGenerateRendererCoreAsync(
        HttpContext context,
        GenerateRendererRequest request)
    {
        var values = request.Values;
        var layerIdOverride = request.LayerIdOverride;
        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(values, queryValidator, AllowedQueryParameters.GenerateRenderer, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var serviceError = RouteValidationHelpers.ValidateServiceId(context, out var serviceId);
        if (serviceError is not null)
        {
            return serviceError;
        }

        int layerId;
        if (layerIdOverride.HasValue)
        {
            layerId = layerIdOverride.Value;
        }
        else
        {
            var layerError = RouteValidationHelpers.ValidateLayerId(context, out layerId);
            if (layerError is not null)
            {
                return layerError;
            }
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
            resourceValidator,
            serviceId,
            layerId,
            context,
            logger: null,
            request.RequiredProtocol,
            cancellationToken);
        if (!validationResult.IsValid)
        {
            return validationResult.ErrorResult!;
        }

        var service = validationResult.Service!;
        var resource = validationResult.Resource!;
        var accessError = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, resource, AuthorizationOperation.Query, service, cancellationToken).ConfigureAwait(false);
        if (accessError != null)
        {
            return accessError;
        }

        var classificationDef = GetValueString(values, "classificationDef");
        JsonDocument? classificationDocument = null;
        if (!string.IsNullOrWhiteSpace(classificationDef)
            && !TryParseJsonDocument(classificationDef, out classificationDocument, out var jsonError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid classificationDef",
                [jsonError ?? InvalidRendererJsonMessage]);
        }

        using var _classificationDocument = classificationDocument;

        var geometryType = resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None;
        // V2 canonical sources may carry geometry on Spatial OR via a
        // Geometry/Geography schema field (the typed Spatial section is
        // optional; pre-typed test fixtures still surface geometry only
        // through the schema). Treat either as "layer supports renderers".
        var hasGeometry = geometryType != MetadataV2GeometryType.None
            || resource.SchemaFields.Any(f => f.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography);
        if (!hasGeometry)
        {
            return StandardErrorHelpers.CreateBadRequest(context, "Layer does not support renderers");
        }

        // When a classificationDef is provided, generate the corresponding
        // classified renderer (classBreaksDef / uniqueValueDef) by reusing the
        // shared FeatureServer query/statistics pipeline.
        if (classificationDocument is not null)
        {
            var classifiedHandler = context.RequestServices.GetRequiredService<FeatureServerQueryHandler>();
            return await classifiedHandler.HandleGenerateClassifiedRendererAsync(
                serviceId,
                layerId,
                new FeatureServerQueryHandler.RendererClassification(
                    classificationDocument.RootElement,
                    GetValueString(values, "where"))
                {
                    RequiredProtocol = request.RequiredProtocol,
                },
                geometryType,
                context,
                cancellationToken);
        }

        var renderer = new Dictionary<string, object?>
        {
            ["type"] = "simple",
            ["symbol"] = GeoServicesLayerDrawingInfo.BuildDefaultSymbol(geometryType)
        };

        return Results.Json(renderer, FeatureServerJsonContext.Default.DictionaryStringObject, contentType: "application/json");
    }

    private static bool TryParseJsonDocument(string payload, out JsonDocument? document, out string? error)
    {
        error = null;
        document = null;

        try
        {
            document = JsonDocument.Parse(payload);
            return true;
        }
        catch (JsonException)
        {
            error = InvalidRendererJsonMessage;
            return false;
        }
    }
}
