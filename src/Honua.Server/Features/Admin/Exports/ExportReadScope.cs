// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;

namespace Honua.Server.Features.Admin.Exports;

// What the requester of an Export may read of a Layer, next to all of it.
internal sealed record ExportReadScope(ArchiveBuildScope WholeLayer, ArchiveBuildScope Requester)
{
    public bool IsPartOfLayer => Requester.Rules != WholeLayer.Rules;

    public ImmutableArray<string> WithheldFields => Requester.Query?.EnforcedMaskedFields ?? [];

    // Runs inside the job scope of the requester. Without one, a Layer that has read rules cannot be exported.
    [RequiresPublishedLayerScope]
    internal static async Task<ExportReadScope> CaptureAsync(
        IServiceProvider services, (MetadataV2Object Resource, JobSecurityContext? Requester) export, CancellationToken cancellationToken)
    {
        var (resource, requester) = export;
        var wholeLayer = await ImmutableArchiveReadPolicy.CaptureBuildScopeAsync(services, resource, cancellationToken).ConfigureAwait(false);
        if (requester is not null)
        {
            return new(wholeLayer, await ImmutableArchiveReadPolicy.CaptureJobCallerScopeAsync(
                services, resource, cancellationToken).ConfigureAwait(false));
        }

        return await ImmutableArchiveReadPolicy.AnyPolicyTargetsLayerAsync(services, resource.Metadata.Name, cancellationToken).ConfigureAwait(false)
            ? throw new ExportException(ExportRequester.NoRequester)
            : new(wholeLayer, wholeLayer);
    }

    internal ImmutableDictionary<string, string> Stamp(ImmutableDictionary<string, string> metadata)
    {
        var stamped = ImmutableArchiveReadPolicy.StampReadScope(metadata, Requester.ReadScope);
        return IsPartOfLayer ? ImmutableArchiveReadPolicy.StampWholeLayerScope(stamped, WholeLayer.ReadScope) : stamped;
    }
}
