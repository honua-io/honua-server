// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataBatchHandler
{
    private async Task<ODataBatchResponseItem> ProcessSingleRequestAsync(
        HttpContext context,
        ODataBatchRequestItem request,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            var parsed = ParseUrl(NormalizeRequestUrlForParsing(request.Url));
            var batchContext = CreateBatchRequestContext(context, request, cancellationToken);
            var query = batchContext.Request.Query;
            var queryHandler = batchContext.RequestServices.GetRequiredService<ODataQueryHandler>();
            var streamingHandler = batchContext.RequestServices.GetRequiredService<ODataStreamingQueryHandler>();
            var crudHandler = batchContext.RequestServices.GetRequiredService<ODataCrudHandler>();

            IResult result = parsed.Kind switch
            {
                ODataResourceKind.Layers when request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) =>
                    await queryHandler.HandleGetLayersAsync(
                        batchContext,
                        GetQueryValue(query, "$filter"),
                        GetQueryValue(query, "$select"),
                        GetQueryValue(query, "$orderby"),
                        GetQueryValue(query, "$top"),
                        GetQueryValue(query, "$skip"),
                        GetQueryValue(query, "$skiptoken"),
                        GetQueryValue(query, "$count"),
                        GetQueryValue(query, "$format"),
                        cancellationToken),

                ODataResourceKind.Layer when request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) && parsed.LayerId.HasValue =>
                    await queryHandler.HandleGetLayerAsync(
                        batchContext,
                        parsed.LayerId.Value,
                        GetQueryValue(query, "$select"),
                        GetQueryValue(query, "$format"),
                        cancellationToken),

                ODataResourceKind.Features when request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) =>
                    await streamingHandler.HandleGetFeaturesAsync(
                        batchContext,
                        parsed.LayerId,
                        GetQueryValue(query, "$filter"),
                        GetQueryValue(query, "$select"),
                        GetQueryValue(query, "$orderby"),
                        GetQueryValue(query, "$top"),
                        GetQueryValue(query, "$skip"),
                        GetQueryValue(query, "$skiptoken"),
                        GetQueryValue(query, "$count"),
                        GetQueryValue(query, "$expand"),
                        GetQueryValue(query, "$compute"),
                        GetQueryValue(query, "$search"),
                        GetQueryValue(query, "$apply"),
                        GetQueryValue(query, "$deltatoken"),
                        GetQueryValue(query, "$format"),
                        GetQueryValue(query, "bbox"),
                        cancellationToken),

                ODataResourceKind.Features when request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) =>
                    await crudHandler.HandleCreateFeatureAsync(
                        batchContext,
                        parsed.LayerId,
                        CreateFeatureRequest(request.Body),
                        cancellationToken),

                ODataResourceKind.Feature when request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                    parsed.LayerId.HasValue &&
                    parsed.ObjectId.HasValue =>
                    await ExecuteFeatureGetAsync(
                        crudHandler,
                        batchContext,
                        parsed,
                        query,
                        cancellationToken),

                ODataResourceKind.Feature when request.Method.Equals("PATCH", StringComparison.OrdinalIgnoreCase) &&
                    parsed.LayerId.HasValue &&
                    parsed.ObjectId.HasValue &&
                    parsed.Tail == ODataPathTailKind.None =>
                    await crudHandler.HandleUpdateFeatureAsync(
                        batchContext,
                        parsed.LayerId.Value,
                        parsed.ObjectId.Value,
                        CreateFeatureRequest(request.Body),
                        cancellationToken),

                ODataResourceKind.Feature when request.Method.Equals("PUT", StringComparison.OrdinalIgnoreCase) &&
                    parsed.LayerId.HasValue &&
                    parsed.ObjectId.HasValue &&
                    parsed.Tail == ODataPathTailKind.None =>
                    await crudHandler.HandleReplaceFeatureAsync(
                        batchContext,
                        parsed.LayerId.Value,
                        parsed.ObjectId.Value,
                        CreateFeatureRequest(request.Body),
                        cancellationToken),

                ODataResourceKind.Feature when request.Method.Equals("DELETE", StringComparison.OrdinalIgnoreCase) &&
                    parsed.LayerId.HasValue &&
                    parsed.ObjectId.HasValue &&
                    parsed.Tail == ODataPathTailKind.None =>
                    await crudHandler.HandleDeleteFeatureAsync(
                        batchContext,
                        parsed.LayerId.Value,
                        parsed.ObjectId.Value,
                        cancellationToken),

                _ => CreateUnsupportedBatchRequestResult(batchContext, request, parsed)
            };

            return await CreateBatchResponseItemAsync(request.Id, batchContext, result);
        }
        catch (ArgumentException ex)
        {
            Log.BatchRequestParseFailed(_logger, request.Id, ex);
            return CreateErrorResponse(request.Id, 400, "InvalidRequest", "Invalid request parameters.");
        }
        catch (Honua.Core.Exceptions.ResourceAccessDeniedException ex)
        {
            Log.BatchSingleRequestFailed(_logger, request.Id, ex);
            var mapped = ExceptionMapper.Map(ex);
            return CreateErrorResponse(request.Id, mapped.StatusCode, "Forbidden", mapped.Detail);
        }
        // Intentional broad catch: a single batch sub-request must not abort the whole batch;
        // already logged (Log.BatchSingleRequestFailed) and mapped to a per-request error.
        catch (Exception ex) when (IsHandledBatchException(ex, cancellationToken))
        {
            Log.BatchSingleRequestFailed(_logger, request.Id, ex);
            if (ExceptionMapper.IsLayerSourceRefusal(ex))
            {
                return CreateLayerSourceRefusalResponse(request.Id, ex);
            }

            // Use safe error message to avoid leaking internal details
            return CreateErrorResponse(request.Id, 500, "InternalError", "An error occurred while processing the request.");
        }
    }

    private static ODataBatchResponseItem CreateLayerSourceRefusalResponse(string requestId, Exception refusal)
    {
        var mapped = ExceptionMapper.Map(refusal);
        var code = mapped.StatusCode switch
        {
            StatusCodes.Status400BadRequest => "InvalidRequest",
            StatusCodes.Status503ServiceUnavailable => "ServiceUnavailable",
            _ => "BadGateway",
        };
        return CreateErrorResponse(requestId, mapped.StatusCode, code, mapped.Detail);
    }

    private static bool IsHandledBatchException(Exception ex, CancellationToken cancellationToken)
        => ex is not OutOfMemoryException
            && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private static string NormalizeRequestUrlForParsing(string url)
        => NormalizeBatchTargetUrl(url);

    private static string NormalizeBatchTargetUrl(string url)
    {
        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            return trimmed.TrimStart('/');
        }

        var path = absoluteUri.PathAndQuery;
        var servicePathStart = path.IndexOf("/odata/", StringComparison.OrdinalIgnoreCase);
        return path[Math.Max(servicePathStart, 0)..].TrimStart('/');
    }

    private static bool TryNormalizeClientBatchTargetUrl(
        string url,
        out string normalizedUrl,
        out string? errorMessage)
    {
        var trimmed = url.Trim();
        normalizedUrl = trimmed.TrimStart('/');
        errorMessage = null;

        // On Unix, Uri treats an OData root-relative path as an absolute file URI.
        // Accept one leading slash, while still rejecting network-path references.
        var isRootRelative = trimmed.StartsWith('/')
            && !trimmed.StartsWith("//", StringComparison.Ordinal)
            && !trimmed.Contains('\\');
        if (!isRootRelative && Uri.TryCreate(trimmed, UriKind.Absolute, out _))
        {
            normalizedUrl = string.Empty;
            errorMessage = AbsoluteBatchRequestUrlMessage;
            return false;
        }

        return true;
    }

    private static IResult CreateUnsupportedBatchRequestResult(
        HttpContext context,
        ODataBatchRequestItem request,
        ODataParsedPath parsed)
    {
        if (parsed.Tail != ODataPathTailKind.None &&
            !request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            return ODataUtilityService.CreateODataError(
                context,
                "MethodNotAllowed",
                "Only GET is supported for $ref and $value requests.",
                StatusCodes.Status405MethodNotAllowed);
        }

        return ODataUtilityService.CreateODataError(
            context,
            "MethodNotAllowed",
            $"Method {request.Method} is not supported for '{request.Url}'.",
            StatusCodes.Status405MethodNotAllowed);
    }

    private static async Task<IResult> ExecuteFeatureGetAsync(
        ODataCrudHandler crudHandler,
        HttpContext context,
        ODataParsedPath parsed,
        IQueryCollection query,
        CancellationToken cancellationToken)
    {
        return parsed.Tail switch
        {
            ODataPathTailKind.None => await crudHandler.HandleGetSingleFeatureAsync(
                context,
                parsed.LayerId!.Value,
                parsed.ObjectId!.Value,
                GetQueryValue(query, "$select"),
                GetQueryValue(query, "$format"),
                cancellationToken),
            ODataPathTailKind.Ref => await crudHandler.HandleGetFeatureReferenceAsync(
                context,
                parsed.LayerId!.Value,
                parsed.ObjectId!.Value,
                cancellationToken),
            ODataPathTailKind.Value => await crudHandler.HandleGetFeatureValueAsync(
                context,
                parsed.LayerId!.Value,
                parsed.ObjectId!.Value,
                GetQueryValue(query, "$format"),
                cancellationToken),
            _ => ODataUtilityService.CreateODataError(
                context,
                "InvalidRequest",
                $"Unsupported path segment '{parsed.Tail}'.")
        };
    }

    // Only forward request-scoped OData/content headers to synthetic batch sub-requests so
    // callers cannot spoof Host, Forwarded, X-Forwarded-*, Cookie, Authorization, or internal headers.
    private static readonly HashSet<string> AllowedBatchSubRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept",
        "Accept-Language",
        "Content-Type",
        "If-Match",
        "If-None-Match",
        "OData-Isolation",
        "OData-MaxVersion",
        "OData-Version",
        "Prefer",
    };

    private static DefaultHttpContext CreateBatchRequestContext(
        HttpContext parent,
        ODataBatchRequestItem request,
        CancellationToken cancellationToken)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = parent.RequestServices,
            User = parent.User,
            TraceIdentifier = $"{parent.TraceIdentifier}:{request.Id}"
        };

        foreach (var item in parent.Items)
        {
            context.Items[item.Key] = item.Value;
        }

        ODataBatchContext.SuppressMutationSideEffects(context);

        context.Request.Method = request.Method.ToUpperInvariant();
        context.Request.Scheme = parent.Request.Scheme;
        context.Request.Host = parent.Request.Host;
        context.Request.PathBase = parent.Request.PathBase;
        context.Request.Protocol = parent.Request.Protocol;
        context.RequestAborted = cancellationToken;
        context.Response.Body = new MemoryStream();

        var normalizedUrl = NormalizeBatchTargetUrl(request.Url);
        var prefixedPath = normalizedUrl.StartsWith("odata/", StringComparison.OrdinalIgnoreCase)
            ? $"/{normalizedUrl}"
            : $"/odata/{normalizedUrl}";
        var separator = prefixedPath.IndexOf('?', StringComparison.Ordinal);
        var path = separator >= 0 ? prefixedPath[..separator] : prefixedPath;
        var queryString = separator >= 0 ? prefixedPath[separator..] : string.Empty;

        context.Request.Path = path;
        context.Request.QueryString = string.IsNullOrEmpty(queryString)
            ? QueryString.Empty
            : new QueryString(queryString);

        if (request.Headers != null)
        {
            foreach (var header in request.Headers)
            {
                if (AllowedBatchSubRequestHeaders.Contains(header.Key))
                {
                    context.Request.Headers[header.Key] = header.Value;
                }
            }
        }

        return context;
    }

    private static async Task<ODataBatchResponseItem> CreateBatchResponseItemAsync(
        string requestId,
        HttpContext context,
        IResult result)
    {
        await result.ExecuteAsync(context);

        var headers = context.Response.Headers
            .Where(static header =>
                !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("OData-Version", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(static header => header.Key, static header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase);

        var (body, rawBody, rawContentType) = await ExtractBatchResponseBodyAsync(context, headers);

        return new ODataBatchResponseItem
        {
            Id = requestId,
            Status = context.Response.StatusCode,
            Headers = headers.Count == 0 ? null : headers,
            Body = body,
            StorageLayerId = ODataBatchContext.GetMutatedStorageLayerId(context),
            RawBody = rawBody,
            RawContentType = rawContentType
        };
    }

    private static async Task<(object? Body, byte[]? RawBody, string? RawContentType)> ExtractBatchResponseBodyAsync(
        HttpContext context,
        Dictionary<string, string> headers)
    {
        if (context.Response.Body is not MemoryStream memoryStream || memoryStream.Length == 0)
        {
            return (null, null, null);
        }

        var contentType = context.Response.ContentType;
        if (IsJsonResponseContentType(contentType))
        {
            memoryStream.Position = 0;
            using var reader = new StreamReader(memoryStream, leaveOpen: true);
            var payload = await reader.ReadToEndAsync();
            return string.IsNullOrWhiteSpace(payload)
                ? (null, null, null)
                : (ReadJsonPayload(payload), null, null);
        }

        var rawBytes = memoryStream.ToArray();
        var effectiveContentType = string.IsNullOrWhiteSpace(contentType)
            ? "application/octet-stream"
            : contentType;
        headers["Content-Type"] = effectiveContentType;

        if (IsTextResponseContentType(effectiveContentType))
        {
            var textPayload = System.Text.Encoding.UTF8.GetString(rawBytes);
            return (string.IsNullOrWhiteSpace(textPayload) ? null : textPayload, rawBytes, effectiveContentType);
        }

        return (Convert.ToBase64String(rawBytes), rawBytes, effectiveContentType);
    }

    private static bool IsJsonResponseContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var mediaType = contentType.Split(';', 2)[0].Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
               mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTextResponseContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var mediaType = contentType.Split(';', 2)[0].Trim();
        return mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
               mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
               mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonElement ReadJsonPayload(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.Clone();
    }

    private static string? GetQueryValue(IQueryCollection query, string key)
        => ODataRequestValidation.GetQueryValue(query, key);

    private static ODataFeatureRequest CreateFeatureRequest(Dictionary<string, object?>? body)
    {
        if (body == null)
        {
            return new ODataFeatureRequest();
        }

        var element = JsonSerializer.SerializeToElement(body, ODataJsonContext.Default.DictionaryStringObject);
        return JsonSerializer.Deserialize(element, ODataJsonContext.Default.ODataFeatureRequest) ?? new ODataFeatureRequest();
    }

    private static async Task<(ODataBatchLayerContext? Layer, ODataBatchResponseItem? Error)> ResolveBatchLayerContextAsync(
        HttpContext context,
        string requestId,
        int layerId,
        string method,
        CancellationToken cancellationToken)
    {
        var scope = IsMutationMethod(method) ? AccessScope.Write : AccessScope.Read;
        var validation = await LayerValidationHelpers.ValidateLayerWithAccessV2Async(
            context,
            layerId,
            LayerValidationHelpers.ValidationProtocol.OData,
            scope,
            ODataProtocol,
            cancellationToken).ConfigureAwait(false);
        if (!validation.IsValid || validation.Resource is null)
        {
            return (null, CreateErrorResponseFromResult(
                requestId,
                validation.ErrorResult,
                StatusCodes.Status404NotFound,
                "ResourceNotFound",
                $"Layer {layerId} not found."));
        }

        if (scope == AccessScope.Write)
        {
            var operation = MapMethodToOperation(method);
            var accessError = await RequireBatchWriteAccessAsync(
                context, (validation, operation), cancellationToken).ConfigureAwait(false);
            if (accessError != null)
            {
                return (null, CreateErrorResponseFromResult(
                    requestId,
                    accessError,
                    StatusCodes.Status403Forbidden,
                    "Forbidden",
                    "Access to one or more requested layers is forbidden."));
            }

            // Declared publication capabilities bound $batch writes the same way they bound
            // single-entity OData writes: 405, because no caller may edit this way.
            var undeclared = LayerValidationHelpers.FindUndeclaredEditCapability(
                validation.Service,
                validation.Publication,
                operation);
            if (undeclared is not null)
            {
                return (null, CreateErrorResponse(
                    requestId,
                    StatusCodes.Status405MethodNotAllowed,
                    "MethodNotAllowed",
                    LayerValidationHelpers.DescribeUndeclaredEditCapability(undeclared)));
            }
        }

        var storageLayerId = ODataV2Lookups.ResolveStorageLayerId(
            validation.Snapshot!,
            validation.Publication,
            validation.Resource);
        if (!storageLayerId.HasValue)
        {
            return (null, CreateErrorResponse(
                requestId,
                StatusCodes.Status404NotFound,
                "ResourceNotFound",
                $"Layer {layerId} not found."));
        }

        if (scope == AccessScope.Write)
        {
            var resolver = context.RequestServices.GetService<ODataFeatureProviderResolver>();
            if (resolver is null)
            {
                return (null, CreateErrorResponse(
                    requestId,
                    StatusCodes.Status500InternalServerError,
                    "InternalServerError",
                    "Feature provider routing is not configured."));
            }

            var support = await resolver.CheckWriteSupportAsync(
                validation.Snapshot!,
                validation.Service,
                validation.Resource,
                validation.Publication,
                storageLayerId.Value,
                cancellationToken).ConfigureAwait(false);
            if (!support.Supported)
            {
                return (null, CreateErrorResponse(
                    requestId,
                    StatusCodes.Status501NotImplemented,
                    "ProviderWriteNotSupported",
                    support.ErrorMessage!));
            }
        }

        var reader = await context.RequestServices.GetRequiredService<ODataFeatureProviderResolver>().ResolveReaderAsync(
            validation.Snapshot!, validation.Service, validation.Resource, validation.Publication,
            storageLayerId.Value, FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
        var callerSchema = await CallerVisibleSchema.HideMaskedFieldsAsync(
            context, validation.Resource, cancellationToken).ConfigureAwait(false);
        var srid = validation.Resource.ReadSrid() ?? 4326;
        return (new ODataBatchLayerContext
        {
            PublicLayerId = layerId,
            StorageLayerId = storageLayerId.Value,
            Srid = srid,
            Publication = validation.Publication,
            Resource = validation.Resource,
            Service = validation.Service,
            Reader = reader,
            CallerSchema = callerSchema
        }, null);
    }

    private static async Task<IResult?> RequireBatchWriteAccessAsync(
        HttpContext context,
        (LayerValidationHelpers.MetadataV2ValidationResult Validation, AuthorizationOperation Operation) write,
        CancellationToken cancellationToken)
    {
        var (validation, operation) = write;
        var accessError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context, validation.Resource!, validation.Service, operation, cancellationToken).ConfigureAwait(false);
        return accessError ?? await LayerValidationHelpers.EnforceCanonicalServiceWriteAccessAsync(
            context, (validation, operation), cancellationToken).ConfigureAwait(false);
    }

    private static ODataBatchResponseItem CreateErrorResponseFromResult(
        string requestId,
        IResult? result,
        int fallbackStatus,
        string fallbackCode,
        string fallbackMessage)
    {
        var statusCode = result is IStatusCodeHttpResult statusCodeResult && statusCodeResult.StatusCode.HasValue
            ? statusCodeResult.StatusCode.Value
            : fallbackStatus;

        return CreateErrorResponse(
            requestId,
            statusCode,
            statusCode switch
            {
                StatusCodes.Status400BadRequest => "InvalidRequest",
                StatusCodes.Status401Unauthorized => "Unauthorized",
                StatusCodes.Status403Forbidden => "Forbidden",
                StatusCodes.Status404NotFound => "ResourceNotFound",
                StatusCodes.Status412PreconditionFailed => "PreconditionFailed",
                _ => fallbackCode
            },
            statusCode switch
            {
                StatusCodes.Status401Unauthorized => "Authentication is required to access one or more requested layers.",
                StatusCodes.Status403Forbidden => "Access to one or more requested layers is forbidden.",
                _ => fallbackMessage
            });
    }

    private static bool IsMutationMethod(string? method)
    {
        return method != null &&
               (method.Equals("POST", StringComparison.OrdinalIgnoreCase) ||
                method.Equals("PATCH", StringComparison.OrdinalIgnoreCase) ||
                method.Equals("DELETE", StringComparison.OrdinalIgnoreCase) ||
                method.Equals("PUT", StringComparison.OrdinalIgnoreCase));
    }

    // Maps an OData $batch sub-request HTTP method to its canonical authorization operation
    // (BH3-001/BH3-014): POST=Insert, PATCH/PUT=Update, DELETE=Delete. PUT (replace) modifies
    // an existing feature and therefore authorizes as Update. Only mutation methods reach here.
    private static AuthorizationOperation MapMethodToOperation(string? method)
    {
        if (method != null && method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            return AuthorizationOperation.Insert;
        }

        if (method != null && method.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return AuthorizationOperation.Delete;
        }

        // PATCH and PUT both modify an existing feature.
        return AuthorizationOperation.Update;
    }

    private static ODataParsedPath ParseUrl(string url)
    {
        if (!ODataPathParser.TryParse(url, out var parsed, out var errorMessage))
        {
            throw new ArgumentException(errorMessage ?? "Invalid OData URL.");
        }

        return parsed;
    }
}
