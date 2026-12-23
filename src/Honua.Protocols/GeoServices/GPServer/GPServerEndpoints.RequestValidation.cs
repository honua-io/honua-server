// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.GeoServices.GPServer;

internal static partial class GPServerEndpoints
{
    internal static Task<ServiceResourceValidationHelpers.ServiceValidationV2Result> ValidateServiceAsync(
        HttpContext context,
        string serviceId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        return ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            ProtocolName,
            context,
            id => GPServerLog.ServiceNotFound(logger, id),
            requireServiceAccess: true,
            cancellationToken);
    }

    private static IResult? ValidateFormPostContentType(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) ||
            context.Request.ContentLength is null or 0 ||
            context.Request.HasFormContentType)
        {
            return null;
        }

        var mediaType = string.IsNullOrWhiteSpace(context.Request.ContentType)
            ? "(missing)"
            : context.Request.ContentType.Split(';', 2)[0].Trim();

        return ValidationErrorHelpers.CreateUnsupportedMediaType(context, mediaType, FormContentTypes);
    }

    private static async Task<IResult?> ValidateMetadataJsonFormatAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var contentTypeError = ValidateFormPostContentType(context);
        if (contentTypeError is not null)
        {
            return contentTypeError;
        }

        if (HttpMethods.IsPost(context.Request.Method) &&
            context.Request.ContentLength is > 0)
        {
            var parameters = await GPServerParameterTranslation.ReadRequestParametersAsync(context, cancellationToken);
            return ValidateJsonFormat(context, parameters);
        }

        return ValidateJsonFormat(context);
    }

    private static IResult? ValidateJsonFormat(
        HttpContext context,
        IReadOnlyDictionary<string, string>? parameters = null)
    {
        string? format = null;
        if (parameters?.TryGetValue("f", out var parameterFormat) == true)
        {
            format = parameterFormat;
        }
        else if (context.Request.Query.TryGetValue("f", out var queryFormat))
        {
            format = queryFormat.ToString();
        }

        if (string.IsNullOrWhiteSpace(format) ||
            format.Equals("json", StringComparison.OrdinalIgnoreCase) ||
            format.Equals("pjson", StringComparison.OrdinalIgnoreCase) ||
            format.Equals("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return SetSpanErrorAndReturn(
            StandardErrorHelpers.CreateBadRequest(
                context,
                "Unsupported output format",
                [$"Format '{format}' is not supported. Use f=json."]),
            "Unsupported GPServer output format");
    }
}
