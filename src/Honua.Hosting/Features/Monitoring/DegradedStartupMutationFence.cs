// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class DegradedStartupMutationFenceMiddleware(
    RequestDelegate next, ILogger<DegradedStartupMutationFenceMiddleware> logger)
{
    private const string UnreadableOperation = "\u0000";

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var degraded = context.RequestServices.GetService<DegradedStartupContext>();
        if (degraded is { IsAwaitingDatabase: true }
            && IsMutating(context.Request.Method)
            && !IsHealthProbe(context.Request.Path)
            && !await IsReadOnlyPostAsync(context).ConfigureAwait(false))
        {
            var reasonCode = degraded.ReasonCode ?? ReadinessReasonCodes.DatabaseStartupDegraded;
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers[ReadinessReasonCodes.HeaderName] = reasonCode;
            var requestPath = LogValueRedactor.SanitizeForLog(context.Request.Path.Value);
            LogWriteRefused(logger, context.Request.Method, requestPath, reasonCode);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    // The refusal comes before the request log, so this is the only line about the request.
    [LoggerMessage(
        EventId = 9712,
        Level = LogLevel.Information,
        Message = "HTTP {RequestMethod} {RequestPath} responded 503: writes wait for the database ({ReasonCode})")]
    private static partial void LogWriteRefused(ILogger logger, string requestMethod, string requestPath, string reasonCode);

    private static bool IsMutating(string method)
        => HttpMethods.IsPost(method)
            || HttpMethods.IsPut(method)
            || HttpMethods.IsPatch(method)
            || HttpMethods.IsDelete(method);

    private static bool IsHealthProbe(PathString path)
        => path.StartsWithSegments("/healthz", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> IsReadOnlyPostAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            return false;
        }

        if (IsGeocodeServer(context.Request.Path))
        {
            return true;
        }

        if (!ProtocolRequestClassifier.IsWfs(context.Request.Path))
        {
            return false;
        }

        return await IsWfsReadAsync(context).ConfigureAwait(false);
    }

    private static bool IsGeocodeServer(PathString path)
    {
        var segments = path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments is null)
        {
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.Equals("GeocodeServer", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> IsWfsReadAsync(HttpContext context)
    {
        var queryOperation = QueryOperation(context.Request);
        if (queryOperation is not null && !IsWfsReadOperation(queryOperation))
        {
            return false;
        }

        var bodyOperation = await ReadBodyOperationAsync(context.Request).ConfigureAwait(false);
        if (bodyOperation is not null)
        {
            return IsWfsReadOperation(bodyOperation);
        }

        return queryOperation is not null && IsWfsReadOperation(queryOperation);
    }

    private static bool IsWfsReadOperation(string operation)
        => operation.Equals("GetCapabilities", StringComparison.OrdinalIgnoreCase)
            || operation.Equals("DescribeFeatureType", StringComparison.OrdinalIgnoreCase)
            || operation.Equals("GetFeature", StringComparison.OrdinalIgnoreCase)
            || operation.Equals("GetPropertyValue", StringComparison.OrdinalIgnoreCase)
            || operation.Equals("ListStoredQueries", StringComparison.OrdinalIgnoreCase)
            || operation.Equals("DescribeStoredQueries", StringComparison.OrdinalIgnoreCase);

    private static string? QueryOperation(HttpRequest request)
        => SelectOperation(request.Query["request"]);

    // Reads through the same parser as the WFS handler, so both see the same operation.
    private static async Task<string?> ReadFormOperationAsync(HttpRequest request)
    {
        try
        {
            var form = await request.ReadFormAsync(request.HttpContext.RequestAborted).ConfigureAwait(false);
            return SelectOperation(form["request"]);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException and not BadHttpRequestException)
        {
            return UnreadableOperation;
        }
    }

    private static string? SelectOperation(StringValues values)
    {
        string? read = null;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var trimmed = value.Trim();
            if (!IsWfsReadOperation(trimmed))
            {
                return trimmed;
            }

            read ??= trimmed;
        }

        return read;
    }

    private static async Task<string?> ReadBodyOperationAsync(HttpRequest request)
    {
        if (request.ContentLength == 0)
        {
            return null;
        }

        request.EnableBuffering();
        if (!request.Body.CanSeek)
        {
            return UnreadableOperation;
        }

        if (request.HasFormContentType)
        {
            return await ReadFormOperationAsync(request).ConfigureAwait(false);
        }

        var buffer = new byte[4096];
        try
        {
            var totalRead = await ReadPrefixBytesAsync(request, buffer).ConfigureAwait(false);
            if (totalRead == 0)
            {
                return null;
            }

            var text = RemoteXmlDocumentParser.TryDecodePrefixForInspection(
                buffer.AsSpan(0, totalRead), request.ContentType);
            if (text is null)
            {
                return UnreadableOperation;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return totalRead == buffer.Length ? UnreadableOperation : null;
            }

            return ReadXmlRootLocalName(text);
        }
        finally
        {
            if (request.Body.CanSeek)
            {
                request.Body.Position = 0;
            }
        }
    }

    private static async Task<int> ReadPrefixBytesAsync(HttpRequest request, byte[] buffer)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var chunk = await request.Body.ReadAsync(
                buffer.AsMemory(totalRead, buffer.Length - totalRead),
                request.HttpContext.RequestAborted).ConfigureAwait(false);
            if (chunk == 0)
            {
                break;
            }

            totalRead += chunk;
        }

        return totalRead;
    }

    private static string ReadXmlRootLocalName(string text)
    {
        var i = 0;
        while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == '\uFEFF'))
        {
            i++;
        }

        while (i < text.Length && text[i] == '<')
        {
            if (i + 1 < text.Length && text[i + 1] == '?')
            {
                var end = text.IndexOf("?>", i, StringComparison.Ordinal);
                if (end < 0)
                {
                    return UnreadableOperation;
                }

                i = end + 2;
            }
            else if (i + 3 < text.Length && text[i + 1] == '!' && text[i + 2] == '-' && text[i + 3] == '-')
            {
                var end = text.IndexOf("-->", i, StringComparison.Ordinal);
                if (end < 0)
                {
                    return UnreadableOperation;
                }

                i = end + 3;
            }
            else if (i + 1 < text.Length && text[i + 1] == '!')
            {
                return UnreadableOperation;
            }
            else
            {
                i++;
                while (i < text.Length && char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                var start = i;
                while (i < text.Length && text[i] is not (' ' or '\t' or '\r' or '\n' or '/' or '>'))
                {
                    i++;
                }

                if (start == i)
                {
                    return UnreadableOperation;
                }

                var name = text[start..i];
                var colon = name.LastIndexOf(':');
                return colon >= 0 ? name[(colon + 1)..] : name;
            }

            while (i < text.Length && char.IsWhiteSpace(text[i]))
            {
                i++;
            }
        }

        return UnreadableOperation;
    }
}

internal static class DegradedStartupMutationFenceExtensions
{
    // The write fence is registered as soon as the method is visible so a mutation never reaches a handler.
    public static IApplicationBuilder UseDegradedStartupMutationFence(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<DegradedStartupMutationFenceMiddleware>();
    }
}
