// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal readonly record struct WfsCapabilitiesRequest(
    IReadOnlySet<string>? RequestedSections,
    string BaseUrl,
    string? UpdateSequence);

internal sealed partial class Wfs20Handler
{
    private enum FeatureTypeAccessMode
    {
        Enforce,
        Bypass
    }

    private readonly record struct PublishedFeatureTypeQuery(
        MetadataV2GraphSnapshot Snapshot,
        FeatureTypeAccessMode AccessMode);

    private async Task<ImmutableArray<WfsFeatureTypeDescriptor>> GetPublishedFeatureTypesAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var snapshot = await _metadataV2GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return await GetPublishedFeatureTypesFromSnapshotAsync(
                context,
                new PublishedFeatureTypeQuery(snapshot, FeatureTypeAccessMode.Enforce),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ImmutableArray<WfsFeatureTypeDescriptor>> GetAllPublishedFeatureTypesAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var snapshot = await _metadataV2GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return await GetPublishedFeatureTypesFromSnapshotAsync(
                context,
                new PublishedFeatureTypeQuery(snapshot, FeatureTypeAccessMode.Bypass),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IResult> HandleGetCapabilitiesResultAsync(
        HttpContext context,
        WfsCapabilitiesRequest request)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "wfs20.get_capabilities", ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Wfs20);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.GetCapabilities);
        Wfs20Log.GetCapabilitiesRequested(_logger);

        try
        {
            var result = await ResolveCachedCapabilitiesResultAsync(context, request)
                .ConfigureAwait(false);
            Wfs20Log.GetCapabilitiesReturned(_logger);
            return result;
        }
        catch (Exception ex)
        {
            activity?.SetTag(HonuaTelemetry.Tags.Error, "true");
            activity?.SetTag(HonuaTelemetry.Tags.ErrorMessage, ex.Message);
            throw;
        }
    }

    private async Task<IResult> ResolveCachedCapabilitiesResultAsync(
        HttpContext context,
        WfsCapabilitiesRequest request)
    {
        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var snapshot = await _metadataV2GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var currentUpdateSequence = Wfs20Utilities.FormatUpdateSequence(snapshot.Revision);
        if (ValidateUpdateSequence(context, request.UpdateSequence, currentUpdateSequence) is { } updateSequenceError)
        {
            return updateSequenceError;
        }

        var featureTypes = await WithoutRefusedTypesAsync(context, SelectAdvertisedFeatureTypes(
            await GetPublishedFeatureTypesFromSnapshotAsync(
                context,
                new PublishedFeatureTypeQuery(snapshot, FeatureTypeAccessMode.Enforce),
                cancellationToken).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        var cacheKey = BuildWfsCapabilitiesCacheKey(
            new WfsCapabilitiesCacheRequest
            {
                SnapshotEtag = $"{currentUpdateSequence}:{snapshot.Etag}",
                BaseUrl = request.BaseUrl,
                SectionsMask = ComputeWfsSectionsMask(request.RequestedSections)
            },
            featureTypes);
        return await CapabilitiesDocumentCacheHelper.GetOrBuildAsync(context, cacheKey, async () =>
        {
            var model = await BuildCapabilitiesModelAsync(context, new WfsCapabilitiesBuildInput
            {
                Snapshot = snapshot,
                RequestedSections = request.RequestedSections,
                BaseUrl = request.BaseUrl,
                FeatureTypes = featureTypes
            }, cancellationToken).ConfigureAwait(false);
            return Wfs20DispatcherEndpoint.BuildCapabilitiesResult(model);
        }).ConfigureAwait(false);
    }

    private static IResult? ValidateUpdateSequence(
        HttpContext context,
        string? requestedUpdateSequence,
        string currentUpdateSequence)
    {
        var comparison = Wfs20Utilities.CompareUpdateSequence(requestedUpdateSequence, currentUpdateSequence);
        if (comparison == 0)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "CurrentUpdateSequence",
                $"UPDATESEQUENCE '{requestedUpdateSequence}' is current.",
                "updateSequence");
        }

        if (comparison > 0)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidUpdateSequence",
                $"UPDATESEQUENCE '{requestedUpdateSequence}' is newer than the current capabilities document.",
                "updateSequence");
        }

        return null;
    }

    private static int ComputeWfsSectionsMask(IReadOnlySet<string>? requestedSections)
    {
        var mask = 0;
        if (ShouldIncludeCapabilitiesSection(requestedSections, "ServiceIdentification")) mask |= 1 << 0;
        if (ShouldIncludeCapabilitiesSection(requestedSections, "ServiceProvider")) mask |= 1 << 1;
        if (ShouldIncludeCapabilitiesSection(requestedSections, "OperationsMetadata")) mask |= 1 << 2;
        if (ShouldIncludeCapabilitiesSection(requestedSections, "FeatureTypeList")) mask |= 1 << 3;
        if (ShouldIncludeCapabilitiesSection(requestedSections, "Filter_Capabilities")) mask |= 1 << 4;
        return mask;
    }

    private static string BuildWfsCapabilitiesCacheKey(
        WfsCapabilitiesCacheRequest request,
        ImmutableArray<WfsFeatureTypeDescriptor> featureTypes)
    {
        var sb = PooledTextBuilder.Rent();
        try
        {
            sb.Append("wfs|").Append(request.SnapshotEtag).Append('|').Append(request.BaseUrl)
                .Append('|').Append(request.SectionsMask);
            foreach (var ft in featureTypes)
            {
                sb.Append('|').Append(ft.StorageLayerId)
                    .Append(':').Append(ft.QualifiedName)
                    .Append(':').Append(ft.NamespaceUri);
            }

            return MetadataDocumentByteCache.HashKey(sb);
        }
        finally
        {
            PooledTextBuilder.Return(sb);
        }
    }
}
