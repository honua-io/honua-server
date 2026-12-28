// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.GeoServices.GPServer;

internal static partial class GPServerEndpoints
{
    private static readonly object RequiredProtocolItemKey = new();

    internal static string? SetRequiredProtocol(HttpContext context, string? protocol)
    {
        var previous = context.Items.TryGetValue(RequiredProtocolItemKey, out var value)
            ? value as string
            : null;
        if (string.IsNullOrWhiteSpace(protocol))
        {
            context.Items.Remove(RequiredProtocolItemKey);
        }
        else
        {
            context.Items[RequiredProtocolItemKey] = protocol;
        }

        return previous;
    }

    internal static string ResolveRequiredProtocol(HttpContext context)
        => context.Items.TryGetValue(RequiredProtocolItemKey, out var value)
           && value is string protocol
           && !string.IsNullOrWhiteSpace(protocol)
            ? protocol
            : ProtocolName;

    internal static async Task<ServiceResourceValidationHelpers.ServiceValidationV2Result> ValidateServiceAsync(
        HttpContext context,
        string serviceId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var requiredProtocol = ResolveRequiredProtocol(context);
        if (string.Equals(requiredProtocol, "NAServer", StringComparison.OrdinalIgnoreCase)
            && IsRoutingUtilityService(serviceId)
            && !await HasRoutingCatalogServiceAsync(context, cancellationToken).ConfigureAwait(false))
        {
            return new ServiceResourceValidationHelpers.ServiceValidationV2Result(true, null, null);
        }

        var resourceValidator = context.RequestServices.GetRequiredService<IResourceValidator>();
        return await ServiceResourceValidationHelpers.ValidateServiceV2Async(
            resourceValidator,
            serviceId,
            requiredProtocol,
            context,
            id => GPServerLog.ServiceNotFound(logger, id),
            requireServiceAccess: true,
            cancellationToken).ConfigureAwait(false);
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
            var (parameters, readError) = await GPServerParameterTranslation
                .TryReadRequestParametersAsync(context, cancellationToken)
                .ConfigureAwait(false);
            if (readError is not null)
            {
                return readError;
            }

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
