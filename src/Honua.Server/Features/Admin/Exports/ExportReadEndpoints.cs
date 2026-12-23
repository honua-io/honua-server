// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Exports;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Infrastructure.FileStorage;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin.Exports;

internal static class ExportReadEndpoints
{
    internal static IEndpointRouteBuilder MapExportReadEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/exports/{exportId}")
            .WithTags("Exports").CacheOutput(policy => policy.NoCache());
        group.MapMethods("/current.json", ["GET", "HEAD"], CurrentAsync)
            .WithName("GetCurrentExportVersion")
            .WithSummary("Resolve an Export to its current Version's collection document");
        group.MapMethods("/{version}/{fileName}", ["GET", "HEAD"], VersionAsync)
            .WithName("GetExportVersionFile")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithSummary("Read an authorized Export collection document or file with byte ranges");
        return endpoints;
    }

    private static async Task<IResult> CurrentAsync(
        string exportId, HttpContext context, [FromServices] ExportReader reader, CancellationToken cancellationToken)
    {
        var unauthorized = RequireAuthentication(context);
        if (unauthorized is not null)
        {
            return unauthorized;
        }
        var target = await reader.ResolveCurrentAsync(exportId, cancellationToken).ConfigureAwait(false);
        using var layerScope = LayerDefinitionFilterScope.Push(target?.Source.Publication);
        var error = await RequireAccessAsync(context, target, cancellationToken).ConfigureAwait(false) ??
            await ImmutableArchiveReadPolicy.RequireReadScopeAsync(context, target!.Archive, cancellationToken).ConfigureAwait(false);
        return error ?? Results.Redirect(
            $"{context.Request.PathBase}/api/v1/exports/{exportId}/{target!.Descriptor.Version}/{ExportCollectionDocument.FileName}",
            permanent: false, preserveMethod: true);
    }

    private static async Task<IResult> VersionAsync(
        string exportId, string version, string fileName, HttpContext context,
        [FromServices] ExportReader reader, [FromServices] ArtifactByteReader byteReader, CancellationToken cancellationToken)
    {
        var unauthorized = RequireAuthentication(context);
        if (unauthorized is not null)
        {
            return unauthorized;
        }
        var current = await reader.ResolveCurrentAsync(exportId, cancellationToken).ConfigureAwait(false);
        var error = await RequireAccessAsync(context, current, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }
        var target = await reader.ResolvePinnedAsync(current!, version, cancellationToken).ConfigureAwait(false);
        if (target is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Export '{exportId}' has no Version '{version}'.");
        }

        if (!ExportReader.IsAllowedFile(target.Descriptor, fileName))
        {
            return StandardErrorHelpers.CreateNotFound(context, MissingFile(exportId, version, fileName));
        }
        // Each version carries the read scope it was captured with.
        using var layerScope = LayerDefinitionFilterScope.Push(target.Source.Publication);
        var scopeRefusal = await ImmutableArchiveReadPolicy.RequireReadScopeAsync(
            context, target.Archive, cancellationToken).ConfigureAwait(false);
        if (scopeRefusal is not null)
        {
            return scopeRefusal;
        }
        var metadata = await reader.GetFileAsync(target, fileName, cancellationToken).ConfigureAwait(false);
        return metadata is null ? StandardErrorHelpers.CreateNotFound(context, MissingFile(exportId, version, fileName)) :
            await ArtifactHttpResponse.ServeAsync(context, metadata, byteReader, cancellationToken).ConfigureAwait(false);
    }

    private static IResult? RequireAuthentication(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (context.User.Identity?.IsAuthenticated == true)
        {
            return null;
        }
        AccessPolicyHelpers.AppendAuthenticationChallenge(context);
        return StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage);
    }

    private static string MissingFile(string exportId, string version, string fileName)
        => $"Version '{version}' of Export '{exportId}' has no file '{fileName}'.";

    // An unpublished Export and one the caller cannot see answer alike, so the answer does not reveal which.
    private static async Task<IResult?> RequireAccessAsync(
        HttpContext context, ExportReadTarget? target, CancellationToken cancellationToken)
    {
        if (target is null || !TenantScopeHelpers.IsPublicationVisible(
            context, target.Source.Publication, target.Source.Resource, target.Source.Service))
        {
            var exportId = context.GetRouteValue("exportId");
            return StandardErrorHelpers.CreateNotFound(context, $"Export '{exportId}' was not found or is not published.");
        }
        return await AccessPolicyHelpers.RequireResourceAccessAsync(
            context, target.Source.Resource, AuthorizationOperation.Export, target.Source.Service, cancellationToken).ConfigureAwait(false);
    }
}
