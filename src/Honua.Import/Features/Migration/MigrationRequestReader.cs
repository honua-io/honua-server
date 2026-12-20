// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization.Metadata;
using Honua.Infrastructure.Helpers;
using Microsoft.AspNetCore.Http;

namespace Honua.Migration;

internal static class MigrationRequestReader
{
    public static async Task<T?> ReadRequiredJsonAsync<T>(
        HttpContext context,
        JsonTypeInfo<T> jsonTypeInfo,
        Action<Exception> onDeserializationFailed) where T : class
    {
        T? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync(
                jsonTypeInfo,
                context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        // Intentionally generic: ReadFromJsonAsync can throw JsonException, NotSupportedException,
        // or IOException for malformed/unreadable request bodies; map all of them to a 400 response.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            onDeserializationFailed(ex);
            await AdminResponseWriter.WriteErrorAsync(context, "Invalid request body", StatusCodes.Status400BadRequest);
            return null;
        }

        if (request == null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, "Request body is required", StatusCodes.Status400BadRequest);
            return null;
        }

        return request;
    }
}
