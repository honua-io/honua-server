// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional;

internal static partial class MultidimensionalCoverageEndpoints
{
    private static void MapPublicMultidimensionalCoverageEndpoints(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/datacubes")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Datacubes", "Multidimensional Coverages");

        // Public and read-authorized layers are enforced inline via LayerIndexPublicationAuthorizer.AuthorizeQueryAsync.
        group.MapGet("/{layerId:int}/scan", HandleGetPublicScanDocument)
            .AllowAnonymous()
            .WithDisplayName("Get Multidim Coverage Scan Document")
            .WithSummary("Get the read-authorized multidimensional scan document and derived serving links without storage locations")
            .CacheOutput(policy => policy.NoCache());
    }

    private static async Task<IResult> HandleGetPublicScanDocument(
        HttpContext context,
        [FromServices] IMultidimensionalCoverageStore store,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "private, no-store";

        var layerId = Convert.ToInt32(context.Request.RouteValues["layerId"], CultureInfo.InvariantCulture);
        var denied = await AuthorizeLayerReadAsync(context, layerId, cancellationToken).ConfigureAwait(false);
        if (denied is not null)
        {
            return denied;
        }

        var (coverageIdValid, requestedCoverageId) = ParseOptionalCoverageId(context);
        if (!coverageIdValid)
        {
            return CreateMultidimProblem(
                context,
                StatusCodes.Status400BadRequest,
                MultidimensionalCoverageProblemCodes.InvalidRequest);
        }

        var registrations = await store.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var selected = SelectPublicRegistration(registrations, requestedCoverageId);
        if (selected is null)
        {
            return CreateMultidimProblem(
                context,
                StatusCodes.Status404NotFound,
                MultidimensionalCoverageProblemCodes.CoverageNotFound);
        }

        return await RenderPublicScanResponseAsync(context, selected, cancellationToken).ConfigureAwait(false);
    }

    private static Task<IResult?> AuthorizeLayerReadAsync(
        HttpContext context,
        int layerId,
        CancellationToken cancellationToken)
    {
        var graphProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var authorizer = context.RequestServices.GetRequiredService<ILayerAccessAuthorizer>();
        return LayerIndexPublicationAuthorizer.AuthorizeQueryAsync(
            context,
            new LayerIndexAuthContext(graphProvider, authorizer, layerId),
            cancellationToken);
    }

    private static (bool IsValid, long? CoverageId) ParseOptionalCoverageId(HttpContext context)
    {
        if (!context.Request.Query.TryGetValue("coverageId", out var rawValues))
        {
            return (true, null);
        }

        var raw = rawValues.ToString().Trim();
        if (raw.Length == 0)
        {
            return (true, null);
        }

        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? (true, parsed)
            : (false, null);
    }

    private static MultidimensionalCoverageRegistration? SelectPublicRegistration(
        MultidimensionalCoverageRegistration[] registrations,
        long? requestedCoverageId)
    {
        if (registrations.Length == 0)
        {
            return null;
        }

        if (requestedCoverageId.HasValue)
        {
            return registrations.FirstOrDefault(r => r.Id == requestedCoverageId.Value);
        }

        return registrations
            .Where(static r => r.Metadata is { Variables.Count: > 0 })
            .OrderBy(static r => r.Id)
            .FirstOrDefault()
            ?? registrations
                .Where(static r => r.Metadata?.LastScanProblem is not null)
                .OrderBy(static r => r.Id)
                .FirstOrDefault()
            ?? registrations.OrderBy(static r => r.Id).FirstOrDefault();
    }

    private static async Task<IResult> RenderPublicScanResponseAsync(
        HttpContext context,
        MultidimensionalCoverageRegistration registration,
        CancellationToken cancellationToken)
    {
        if (registration.Metadata is null)
        {
            return CreateMultidimProblem(
                context,
                StatusCodes.Status409Conflict,
                MultidimensionalCoverageProblemCodes.NotScanned);
        }

        if (registration.Metadata.Variables.Count == 0 && registration.Metadata.LastScanProblem is { } failure)
        {
            var statusCode = MapProblemStatusCode(failure.Code);
            return ProblemDetailsHelpers.CreateProblem(
                context,
                MultidimensionalCoverageProblemCodes.ProblemTypeUri,
                statusCode,
                failure.Title,
                failure.Detail,
                failure.Code);
        }

        var derivedLinks = await ResolveDerivedLinksAsync(context, registration, cancellationToken).ConfigureAwait(false);
        var document = MultidimensionalScanDocumentBuilder.BuildPublicDocument(registration, derivedLinks);
        if (document is null)
        {
            return CreateMultidimProblem(
                context,
                StatusCodes.Status409Conflict,
                MultidimensionalCoverageProblemCodes.NotScanned);
        }

        return Results.Json(document, MultidimensionalCoverageJsonContext.Default.MultidimensionalScanDocument);
    }

    private static IResult CreateMultidimProblem(HttpContext context, int statusCode, string code)
        => ProblemDetailsHelpers.CreateProblem(
            context,
            MultidimensionalCoverageProblemCodes.ProblemTypeUri,
            statusCode,
            MultidimensionalCoverageProblemCodes.DescribeTitle(code),
            MultidimensionalCoverageProblemCodes.DescribeSafeDetail(code),
            code);

    private static int MapProblemStatusCode(string code) => code switch
    {
        MultidimensionalCoverageProblemCodes.ScanTimeout => StatusCodes.Status504GatewayTimeout,
        MultidimensionalCoverageProblemCodes.ScanUnavailable => StatusCodes.Status503ServiceUnavailable,
        MultidimensionalCoverageProblemCodes.ScanFailed => StatusCodes.Status502BadGateway,
        _ => StatusCodes.Status422UnprocessableEntity,
    };
}
