// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Scene;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin.Scene;

internal readonly record struct SceneUploadLimit(SceneSourceKind SourceKind, long MaxFileBytes);

internal static class SceneUploadReader
{
    // Admits the job on the size the request declares, so an upload the budget cannot hold is refused
    // before its body is read. A body without a declared length reserves the route's whole ceiling.
    // Request-size enforcement has already refused a declared length above that ceiling.
    public static async Task<(IFormCollection? Form, IResult? Error)> AdmitAndReadFormAsync(
        HttpContext context,
        SceneUploadLimit limit,
        CancellationToken cancellationToken)
    {
        var budget = context.RequestServices.GetRequiredService<SceneJobBudget>();
        var (sourceKind, maxFileBytes) = limit;
        var reservedBytes = Math.Min(context.Request.ContentLength ?? maxFileBytes, maxFileBytes);
        await budget.AdmitAsync(
            new SceneJobSource(sourceKind, reservedBytes), cancellationToken).ConfigureAwait(false);

        context.Features.Set<IFormFeature>(new FormFeature(context.Request, new FormOptions
        {
            MultipartBodyLengthLimit = maxFileBytes + ImportPayloadSize.MultipartOverheadBytes,
        }));

        IFormCollection form;
        try
        {
            form = await context.Request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsBodyTooLarge(ex))
        {
            throw budget.RefuseSource(sourceKind, maxFileBytes, requested: null);
        }
        catch (Exception ex) when (ex is BadHttpRequestException or InvalidDataException or IOException)
        {
            var status = ex is BadHttpRequestException requestError
                ? requestError.StatusCode
                : StatusCodes.Status400BadRequest;
            return (null, ProblemDetailsHelpers.CreateAdminProblem(context, status,
                "The multipart form data could not be parsed. Check the boundary and upload size."));
        }

        var fileBytes = SceneIngestRequestHelpers.FindUpload(form)?.Length ?? 0;
        return fileBytes > maxFileBytes
            ? throw budget.RefuseSource(sourceKind, maxFileBytes, fileBytes)
            : (form, null);
    }

    private static bool IsBodyTooLarge(Exception exception) => exception switch
    {
        BadHttpRequestException request => request.StatusCode == StatusCodes.Status413PayloadTooLarge,
        InvalidDataException invalid => invalid.Message.Contains("length limit", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };
}
