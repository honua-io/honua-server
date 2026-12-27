// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling;
using Honua.Server.Features.Styling.Sld;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Admin;

internal static class AdminSldStyleEndpoints
{
    private const int MaxSldBytes = 1_048_576; // 1 MiB cap; aligns with SldParser.

    public static void MapAdminSldStyleEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/metadata/layers")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Metadata", "Styles", "Migration")
            .RequireAdminAuthorization();

        var importSld = AdminHttpOperationRouteBinding.ForApi("admin.layer.style.import-sld", "/metadata/layers", "/{storageLayerId:int}/style/import-sld");
        _ = group.MapMethods(importSld.RoutePattern, importSld.Methods, HandleImportSld)
            .WithAdminOperation(importSld.Definition)
            .WithSummary("Import an SLD/SE document and convert it to a MapLibre style.")
            .Accepts<string>("application/xml", "text/xml")
            .Produces<ApiResponse<SldImportResponse>>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces<ApiResponse<SldImportFailureResponse>>(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        var exportSld = AdminHttpOperationRouteBinding.ForApi("admin.layer.style.export-sld", "/metadata/layers", "/{storageLayerId:int}/style/export-sld");
        _ = group.MapMethods(exportSld.RoutePattern, exportSld.Methods, HandleExportSld)
            .WithAdminOperation(exportSld.Definition)
            .WithSummary("Export the stored MapLibre style as an SLD 1.0 document.")
            .Produces<string>(StatusCodes.Status200OK, "application/xml")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .Produces<ApiResponse<SldImportFailureResponse>>(StatusCodes.Status422UnprocessableEntity);
    }

    private static async Task<IResult> HandleImportSld(
        int storageLayerId,
        HttpContext context,
        [FromServices] ILayerStyleService styleService,
        [FromServices] OutputCacheInvalidationService cacheInvalidator,
        [FromServices] ILogger<SldImportLogCategory> logger,
        CancellationToken cancellationToken)
    {
        if (storageLayerId < 0)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                $"Layer id '{storageLayerId}' is invalid.");
        }

        var layerValidation = await LayerValidationHelpers.ValidateStorageLayerWithAccessV2Async(
            context, storageLayerId, AuthorizationOperation.Admin).ConfigureAwait(false);
        if (!layerValidation.IsValid || layerValidation.Resource is null)
        {
            return layerValidation.ErrorResult!;
        }

        var sldXml = await BoundedRequestBodyReader.ReadTextAsync(context.Request, MaxSldBytes, cancellationToken).ConfigureAwait(false);
        if (sldXml is null)
        {
            return BoundedRequestBodyReader.PayloadTooLarge(context, "SLD payload", MaxSldBytes);
        }

        if (string.IsNullOrWhiteSpace(sldXml))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "SLD request body must not be empty.");
        }

        SldDocument parsed;
        try
        {
            parsed = SldParser.Parse(sldXml);
        }
        catch (SldParseException ex)
        {
            SldStyleLog.ParseFailed(logger, storageLayerId, ex.Message);
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                ex.Message);
        }
        catch (XmlException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                "SLD document is not well-formed XML.");
        }

        var conversion = SldToMapLibreConverter.Convert(parsed);

        if (conversion.HasErrors || conversion.Layers.Length == 0)
        {
            var diagnostics = conversion.Layers.Length == 0 && !conversion.HasErrors
                ? AppendError(conversion.Diagnostics,
                    "MapLibreLayers",
                    "SLD document contained no convertible symbolizers.")
                : conversion.Diagnostics;

            var failure = new SldImportFailureResponse
            {
                DetectedVersion = conversion.DetectedVersion.ToString(),
                Diagnostics = diagnostics
            };

            SldStyleLog.ImportRejected(logger, storageLayerId, diagnostics.Length);
            return Results.Json(
                ApiResponse<SldImportFailureResponse>.Failure("SLD import failed; see diagnostics.", failure),
                SldStyleJsonContext.Default.ApiResponseSldImportFailureResponse,
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var styleElement = BuildMapLibreStyleElement(layerValidation.Resource, storageLayerId, conversion.Layers);

        var update = await styleService.UpdateStyleAsync(
                layerValidation.Resource,
                storageLayerId,
                styleElement,
                drawingInfo: null,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (update.Status == LayerStyleUpdateStatus.Invalid)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                update.ErrorMessage ?? "Converted SLD style failed MapLibre validation.");
        }

        if (update.Status == LayerStyleUpdateStatus.PreconditionFailed)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status412PreconditionFailed,
                update.ErrorMessage ?? "The layer's saved drawing settings changed while the style was being saved. Reload the layer and try again.");
        }

        if (update.Status == LayerStyleUpdateStatus.NotFound || update.Style == null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                $"Style for layer {storageLayerId} not found.");
        }

        await cacheInvalidator.InvalidateStorageLayerAsync(storageLayerId, cancellationToken).ConfigureAwait(false);

        SldConversionDiagnostic[] importDiagnostics = [.. conversion.Diagnostics, .. DrawingInfoWarnings(update)];
        var response = new SldImportResponse
        {
            DetectedVersion = conversion.DetectedVersion.ToString(),
            LayerCount = conversion.Layers.Length,
            MapLibreStyle = update.Style.MapLibreStyle,
            Diagnostics = importDiagnostics
        };

        SldStyleLog.ImportSucceeded(
            logger,
            storageLayerId,
            conversion.DetectedVersion.ToString(),
            conversion.Layers.Length,
            importDiagnostics.Length);

        return Results.Json(
            ApiResponse<SldImportResponse>.CreateSuccess(response),
            SldStyleJsonContext.Default.ApiResponseSldImportResponse);
    }

    private static IEnumerable<SldConversionDiagnostic> DrawingInfoWarnings(LayerStyleUpdateResult update)
        => (update.UnsupportedSymbolizers ?? []).Select(downgrade => new SldConversionDiagnostic
        {
            Severity = SldDiagnosticSeverity.Warning,
            Construct = downgrade.Code,
            Message = downgrade.Guidance
        });

    private static async Task<IResult> HandleExportSld(
        int storageLayerId,
        HttpContext context,
        [FromServices] ILayerStyleService styleService,
        [FromServices] ILogger<SldImportLogCategory> logger,
        CancellationToken cancellationToken)
    {
        if (storageLayerId < 0)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status400BadRequest,
                $"Layer id '{storageLayerId}' is invalid.");
        }

        var layerValidation = await LayerValidationHelpers.ValidateStorageLayerWithAccessV2Async(
            context, storageLayerId, AuthorizationOperation.Query).ConfigureAwait(false);
        if (!layerValidation.IsValid || layerValidation.Resource is null)
        {
            return layerValidation.ErrorResult!;
        }

        var snapshot = await styleService.GetStyleAsync(layerValidation.Resource, storageLayerId, cancellationToken).ConfigureAwait(false);
        if (snapshot == null || !snapshot.MapLibreStyle.HasValue || snapshot.MapLibreStyle.Value.ValueKind != JsonValueKind.Object)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                context,
                StatusCodes.Status404NotFound,
                $"Style for layer {storageLayerId} not found.");
        }

        if (!snapshot.MapLibreStyle.Value.TryGetProperty("layers", out var layersElement)
            || layersElement.ValueKind != JsonValueKind.Array)
        {
            return ExportFailure(
                "Stored MapLibre style is missing a layers array.",
                "MapLibreLayers",
                "Stored MapLibre style is missing a layers array.");
        }

        MapLibreStyleLayer[] layers;
        try
        {
            layers = JsonSerializer.Deserialize(
                layersElement.GetRawText(),
                MapLibreStyleJsonContext.Default.MapLibreStyleLayerArray) ?? Array.Empty<MapLibreStyleLayer>();
        }
        catch (JsonException)
        {
            return ExportFailure(
                "Stored style cannot be exported to SLD; see diagnostics.",
                "MapLibreLayers",
                "Stored MapLibre style cannot be deserialized for export.");
        }

        var layerName = string.IsNullOrWhiteSpace(layerValidation.Resource.Metadata.Name)
            ? $"layer-{storageLayerId}"
            : layerValidation.Resource.Metadata.Name;
        var export = MapLibreToSldConverter.Export(layers, layerName);

        if (export.Diagnostics.Any(d => d.Severity == SldDiagnosticSeverity.Error))
        {
            return ExportFailure(
                "Stored style cannot be exported to SLD; see diagnostics.",
                export.Diagnostics);
        }

        var diagnosticCount = export.Diagnostics.Length;
        context.Response.Headers["X-Sld-Diagnostic-Count"] = diagnosticCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (diagnosticCount > 0)
        {
            context.Response.Headers["X-Sld-Diagnostics"] = FormatDiagnosticHeader(export.Diagnostics);
        }

        SldStyleLog.ExportSucceeded(logger, storageLayerId, layers.Length, diagnosticCount);

        return Results.Content(export.SldXml, "application/xml", Encoding.UTF8);
    }

    internal static string FormatDiagnosticHeader(SldConversionDiagnostic[] diagnostics)
    {
        var entries = diagnostics.Select(static diagnostic => JsonSerializer.Serialize(
            diagnostic, SldStyleJsonContext.Default.SldConversionDiagnostic)).ToArray();
        var shown = DiagnosticHeaderLimit.CountThatFits(entries, separatorLength: 1);
        if (shown == 0 && diagnostics.Length > 0)
        {
            return $"[{SerializeTruncatedDiagnostic(diagnostics[0])}]";
        }

        return $"[{string.Join(',', entries.Take(shown))}]";
    }

    private static string SerializeTruncatedDiagnostic(SldConversionDiagnostic diagnostic)
    {
        const int maxFieldLength = 256;
        var summary = new SldConversionDiagnostic
        {
            Severity = diagnostic.Severity,
            Construct = TruncateHeaderField(diagnostic.Construct, maxFieldLength),
            RuleName = diagnostic.RuleName is null ? null : TruncateHeaderField(diagnostic.RuleName, maxFieldLength),
            Message = TruncateHeaderField(diagnostic.Message, maxFieldLength)
        };
        var json = JsonSerializer.Serialize(summary, SldStyleJsonContext.Default.SldConversionDiagnostic);
        if (json.Length <= DiagnosticHeaderLimit.MaxEntriesLength - 2)
        {
            return json;
        }

        return JsonSerializer.Serialize(
            new SldConversionDiagnostic
            {
                Severity = diagnostic.Severity,
                Construct = TruncateHeaderField(diagnostic.Construct, 64),
                Message = "Diagnostic message truncated to fit response header."
            },
            SldStyleJsonContext.Default.SldConversionDiagnostic);
    }

    private static string TruncateHeaderField(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        var cut = maxLength - 3;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return string.Concat(value.AsSpan(0, cut), "...");
    }

    private static IResult ExportFailure(string message, string construct, string diagnosticMessage)
        => ExportFailure(message,
            [new SldConversionDiagnostic
            {
                Severity = SldDiagnosticSeverity.Error,
                Construct = construct,
                Message = diagnosticMessage
            }]);

    private static IResult ExportFailure(string message, SldConversionDiagnostic[] diagnostics)
    {
        var failure = new SldImportFailureResponse
        {
            Diagnostics = diagnostics
        };

        return Results.Json(
            ApiResponse<SldImportFailureResponse>.Failure(message, failure),
            SldStyleJsonContext.Default.ApiResponseSldImportFailureResponse,
            statusCode: StatusCodes.Status422UnprocessableEntity);
    }

    private static SldConversionDiagnostic[] AppendError(
        SldConversionDiagnostic[] existing,
        string construct,
        string message)
    {
        var combined = new SldConversionDiagnostic[existing.Length + 1];
        Array.Copy(existing, combined, existing.Length);
        combined[^1] = new SldConversionDiagnostic
        {
            Severity = SldDiagnosticSeverity.Error,
            Construct = construct,
            Message = message
        };
        return combined;
    }

    internal static JsonElement BuildMapLibreStyleElement(
        MetadataV2Object resource,
        int storageLayerId,
        MapLibreStyleLayer[] convertedLayers)
    {
        var styleLayer = StyleLayerDescriptor.FromResource(resource, storageLayerId);
        var defaultElement = JsonSerializer.SerializeToElement(
            StyleDefaults.BuildDefaultMapLibreStyle(styleLayer),
            StyleJsonContext.Default.DictionaryStringObject);
        var document = JsonObject.Create(defaultElement) ?? new JsonObject();
        var sourceId = StyleDefaults.GetSourceId(styleLayer);
        var layerArray = new JsonArray();

        foreach (var converted in convertedLayers)
        {
            layerArray.Add((JsonNode)BuildConvertedLayerNode(converted, sourceId));
        }

        document["layers"] = layerArray;
        return ToJsonElement(document);
    }

    private static JsonObject BuildConvertedLayerNode(MapLibreStyleLayer converted, string sourceId)
    {
        var serialized = JsonSerializer.SerializeToElement(
            converted,
            MapLibreStyleJsonContext.Default.MapLibreStyleLayer);
        var layerObject = JsonObject.Create(serialized) ?? new JsonObject();
        layerObject["source"] = sourceId;
        layerObject["source-layer"] = StyleDefaults.SourceLayerName;
        return layerObject;
    }

    private static JsonElement ToJsonElement(JsonNode node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            node.WriteTo(writer);
        }

        using var parsed = JsonDocument.Parse(buffer.WrittenMemory);
        return parsed.RootElement.Clone();
    }
}

internal sealed class SldImportLogCategory;

internal static partial class SldStyleLog
{
    [LoggerMessage(8100, LogLevel.Debug, "SLD parse failed for layer {StorageLayerId}: {Reason}")]
    public static partial void ParseFailed(ILogger logger, int storageLayerId, string reason);

    [LoggerMessage(8101, LogLevel.Information, "SLD import succeeded for layer {StorageLayerId} (version={SldVersion}, layers={LayerCount}, diagnostics={DiagnosticCount})")]
    public static partial void ImportSucceeded(ILogger logger, int storageLayerId, string sldVersion, int layerCount, int diagnosticCount);

    [LoggerMessage(8102, LogLevel.Information, "SLD import rejected for layer {StorageLayerId} with {DiagnosticCount} diagnostics")]
    public static partial void ImportRejected(ILogger logger, int storageLayerId, int diagnosticCount);

    [LoggerMessage(8103, LogLevel.Information, "SLD export produced for layer {StorageLayerId} (layers={LayerCount}, diagnostics={DiagnosticCount})")]
    public static partial void ExportSucceeded(ILogger logger, int storageLayerId, int layerCount, int diagnosticCount);
}
