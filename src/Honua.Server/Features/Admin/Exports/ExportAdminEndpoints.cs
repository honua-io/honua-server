// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.Exports;

// "Export this Layer as files": one call starts the export job; Versions, URLs and unpublish follow.
internal static class ExportAdminEndpoints
{
    public static void MapExportAdminEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/v{version:apiVersion}/admin/exports")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Exports")
            .RequireAdminAuthorization();

        var list = AdminHttpOperationRouteBinding.ForOperate("admin.exports.list", "/exports");
        group.MapMethods(list.RoutePattern, list.Methods, ListAsync)
            .WithAdminOperation(list.Definition)
            .WithSummary("List Exports");
        var get = AdminHttpOperationRouteBinding.ForOperate("admin.exports.get", "/exports");
        group.MapMethods(get.RoutePattern, get.Methods, GetAsync)
            .WithAdminOperation(get.Definition)
            .WithSummary("Get an Export with its Versions and URLs");
        var create = AdminHttpOperationRouteBinding.ForOperate("admin.exports.create", "/exports");
        group.MapMethods(create.RoutePattern, create.Methods, CreateAsync)
            .WithAdminOperation(create.Definition)
            .AddEndpointFilter(new ApprovedOperationRequesterFilter(create.Definition, ExportProposalAuthorization.MatchesPlan))
            .WithSummary("Export a Layer as files");
        var delete = AdminHttpOperationRouteBinding.ForOperate("admin.exports.delete", "/exports");
        group.MapMethods(delete.RoutePattern, delete.Methods, DeleteAsync)
            .WithAdminOperation(delete.Definition)
            .WithSummary("Unpublish an Export");
    }

    private static async Task<IResult> ListAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var catalog = context.RequestServices.GetRequiredService<ExportCatalog>();
        var page = new ExportListPage(ParseIntQuery(context, "limit"), ParseIntQuery(context, "offset"));
        var read = await BuildReadOptionsAsync(context, cancellationToken).ConfigureAwait(false);
        var items = await ExportCatalogVisibility.ListAsync(catalog, new ExportCatalogListRequest(read, page), cancellationToken)
            .ConfigureAwait(false);
        return Json(ApiResponse<ExportListResponse>.CreateSuccess(new ExportListResponse(items)), StatusCodes.Status200OK);
    }

    private static async Task<IResult> GetAsync(string exportId, HttpContext context, CancellationToken cancellationToken)
    {
        var catalog = context.RequestServices.GetRequiredService<ExportCatalog>();
        var read = await BuildReadOptionsAsync(context, cancellationToken).ConfigureAwait(false);
        var export = ExportRequestRules.IsExportId(exportId)
            ? await ExportCatalogVisibility.GetAsync(catalog, new ExportCatalogLookupRequest(exportId, read), cancellationToken)
                .ConfigureAwait(false)
            : null;
        return export is null
            ? Failure($"Export '{exportId}' was not found.", StatusCodes.Status404NotFound)
            : Json(ApiResponse<ExportResponse>.CreateSuccess(export), StatusCodes.Status200OK);
    }

    private static async Task<IResult> CreateAsync(ExportCreateRequest request, HttpContext context, CancellationToken cancellationToken)
    {
        var services = context.RequestServices;
        var snapshot = await services.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var sourcePlan = ExportCreateDefaults.ResolveSource(request, snapshot);
        if (sourcePlan.Problem is { } sourceProblem)
        {
            return Failure(sourceProblem, sourcePlan.StatusCode);
        }

        var accessError = await ExportAdminTenantAuthorization.AuthorizeCreateAsync(context, sourcePlan.Source!, cancellationToken)
            .ConfigureAwait(false);
        if (accessError is not null)
        {
            return accessError;
        }

        var tiles = services.GetRequiredService<IOptions<LimitsOptions>>().Value.Tiles;
        var resolved = ExportCreateDefaults.FinalizePlan(
            request,
            new ExportCreateTarget(snapshot, sourcePlan.Source!, new ExportZoomBounds(tiles.MinTileZoom, tiles.MaxTileZoom)));
        if (resolved.Problem is { } problem)
        {
            return Failure(problem, resolved.StatusCode);
        }

        return await ClaimAndSubmitCreateAsync(context, (request, snapshot, resolved), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IResult> ClaimAndSubmitCreateAsync(
        HttpContext context,
        (ExportCreateRequest Request, MetadataV2GraphSnapshot Snapshot, ExportCreatePlan Resolved) plan,
        CancellationToken cancellationToken)
    {
        var catalog = context.RequestServices.GetRequiredService<ExportCatalog>();
        var claim = new ExportIdClaim(catalog, plan.Request, new ExportLayerOwnership(plan.Resolved.Source!, plan.Snapshot))
        {
            IsVisible = await ExportAdminTenantAuthorization.CreateVisibilityFilterAsync(context, cancellationToken).ConfigureAwait(false),
        };
        var resolved = await ClaimExportIdAsync(claim, plan.Resolved, cancellationToken).ConfigureAwait(false);
        if (resolved.Problem is { } claimProblem)
        {
            return Failure(claimProblem, resolved.StatusCode);
        }

        var start = resolved.Start!;
        if (await catalog.HasActiveJobAsync(start.ExportId!, cancellationToken).ConfigureAwait(false))
        {
            return Failure($"An export job is already running for Export '{start.ExportId}'.", StatusCodes.Status409Conflict);
        }

        return await SubmitCreateJobAsync(context, resolved, cancellationToken).ConfigureAwait(false);
    }

    private sealed record ExportIdClaim(
        ExportCatalog Catalog,
        ExportCreateRequest Request,
        ExportLayerOwnership Ownership)
    {
        public Func<ExportVisibilitySubject, CancellationToken, ValueTask<bool>>? IsVisible { get; init; }
    }

    // An Export id belongs to the Layer its Versions were made from. A default id another Layer already holds
    // (a same-named Layer in another Service, or another Layer of the same Dataset) takes the Service-qualified slug; an explicit one is refused.
    // An id another tenant's Export holds is refused without saying which Layer holds it.
    private static async Task<ExportCreatePlan> ClaimExportIdAsync(
        ExportIdClaim claim, ExportCreatePlan resolved, CancellationToken cancellationToken)
    {
        var source = resolved.Source!;
        var exportId = resolved.Start!.ExportId!;
        if (await ExistsForAnotherTenantAsync(claim, exportId, cancellationToken).ConfigureAwait(false))
        {
            return Conflict($"Export '{exportId}' is not available.");
        }

        if (!await claim.Catalog.IsHeldByAnotherLayerAsync(exportId, claim.Ownership, cancellationToken).ConfigureAwait(false))
        {
            return resolved;
        }

        if (claim.Request.ExportId is not null)
        {
            return Conflict($"Export '{exportId}' already exports a different layer; choose another export id.");
        }

        var qualified = ExportCreateDefaults.ServiceQualifiedId(source);
        if (await ExistsForAnotherTenantAsync(claim, qualified, cancellationToken).ConfigureAwait(false))
        {
            return Conflict($"Export '{qualified}' is not available.");
        }

        return await claim.Catalog.IsHeldByAnotherLayerAsync(qualified, claim.Ownership, cancellationToken).ConfigureAwait(false)
            ? Conflict($"Export '{qualified}' already exports a different layer; choose another export id.")
            : resolved with { Start = resolved.Start with { ExportId = qualified } };
    }

    private static async Task<bool> ExistsForAnotherTenantAsync(
        ExportIdClaim claim, string exportId, CancellationToken cancellationToken)
        => claim.IsVisible is not null
            && await ExportCatalogVisibility.ExistsForAnotherTenantAsync(
                claim.Catalog,
                new ExportCatalogLookupRequest(exportId, new ExportCatalogReadOptions(string.Empty, claim.IsVisible)),
                cancellationToken).ConfigureAwait(false);

    private static ExportCreatePlan Conflict(string problem)
        => new() { Problem = problem, StatusCode = StatusCodes.Status409Conflict };

    private static async Task<Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApiResponse<ExportResponse>>> SubmitCreateJobAsync(
        HttpContext context, ExportCreatePlan resolved, CancellationToken cancellationToken)
    {
        var start = resolved.Start!;
        var submission = TileOperationSubmission.FromRequest(context, start) with
        {
            Requester = await ExportRequester.CaptureAsync(context, cancellationToken).ConfigureAwait(false)
        };
        var jobId = await context.RequestServices.GetRequiredService<ITileCacheJobService>()
            .SubmitAsync(submission, cancellationToken).ConfigureAwait(false);
        var export = new ExportResponse
        {
            Id = start.ExportId!,
            Title = resolved.Title ?? start.ExportId!,
            Status = ExportResponse.Running,
            Source = new ExportSourceRequest { Kind = "layer", ServiceId = start.ServiceId, LayerId = start.LayerId, Name = resolved.Title },
            NotPublicReason = ExportCatalog.NotPublicReason,
            JobId = jobId
        };
        context.Response.Headers.Location = $"{context.Request.PathBase}/api/v1/admin/exports/{Uri.EscapeDataString(export.Id)}";
        return Json(ApiResponse<ExportResponse>.CreateSuccess(export, "Export started; a new Version appears when the job completes."),
            StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> DeleteAsync(string exportId, HttpContext context, CancellationToken cancellationToken)
    {
        var catalog = context.RequestServices.GetRequiredService<ExportCatalog>();
        var lookup = new ExportCatalogLookupRequest(exportId, await BuildReadOptionsAsync(context, cancellationToken).ConfigureAwait(false));
        if (!ExportRequestRules.IsExportId(exportId)
            || await ExportCatalogVisibility.GetAsync(catalog, lookup, cancellationToken).ConfigureAwait(false) is null)
        {
            return Failure($"Export '{exportId}' was not found.", StatusCodes.Status404NotFound);
        }

        if (await catalog.HasActiveJobAsync(exportId, cancellationToken).ConfigureAwait(false))
        {
            return Failure($"An export job is running for Export '{exportId}'; wait for it to finish before unpublishing.",
                StatusCodes.Status409Conflict);
        }

        await catalog.UnpublishAsync(exportId, cancellationToken).ConfigureAwait(false);
        var export = await ExportCatalogVisibility.GetAsync(catalog, lookup, cancellationToken).ConfigureAwait(false);
        return Json(ApiResponse<ExportResponse>.CreateSuccess(export!, "Export unpublished; its files are no longer served."), StatusCodes.Status200OK);
    }

    private static async Task<ExportCatalogReadOptions> BuildReadOptionsAsync(
        HttpContext context, CancellationToken cancellationToken)
        => new(BaseUrl(context),
            await ExportAdminTenantAuthorization.CreateVisibilityFilterAsync(context, cancellationToken).ConfigureAwait(false));

    private static int? ParseIntQuery(HttpContext context, string name)
        => context.Request.Query.TryGetValue(name, out var raw)
            && int.TryParse(raw.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed : null;

    private static string BaseUrl(HttpContext context) => BaseUrlResolver.GetBaseUrl(context).TrimEnd('/');

    internal static Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApiResponse<object>> CreateNotFoundFailure(string message)
        => Failure(message, StatusCodes.Status404NotFound);

    private static Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApiResponse<object>> Failure(string message, int statusCode)
        => Json(ApiResponse<object>.Failure(message), statusCode);

    private static Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApiResponse<T>> Json<T>(ApiResponse<T> response, int statusCode)
        => TypedResults.Json(response, (System.Text.Json.Serialization.Metadata.JsonTypeInfo<ApiResponse<T>>)
            ExportAdminJsonContext.Default.GetTypeInfo(typeof(ApiResponse<T>))!, statusCode: statusCode);
}
