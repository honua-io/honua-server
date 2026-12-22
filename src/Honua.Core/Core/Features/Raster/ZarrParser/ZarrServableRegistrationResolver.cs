// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.ZarrParser;

internal readonly record struct ZarrServableRegistrationResolution(
    ZarrRegistration? Registration,
    ICloudRangeReader? RangeReader,
    bool HasScannedRegistration)
{
    public bool IsSuccess => Registration?.Metadata is not null && RangeReader is not null;
}

public static class ZarrServableRegistrationResolver
{
    public static ZarrRegistration[] OrderServable(IEnumerable<ZarrRegistration> registrations)
        => registrations
            .Where(static candidate => candidate.Metadata is not null)
            .OrderBy(static candidate => candidate.Id)
            .ToArray();

    internal static async Task<ZarrServableRegistrationResolution> ResolveAsync(
        IZarrStore store,
        IReadOnlyList<ICloudRangeReader> rangeReaders,
        int layerId,
        CancellationToken cancellationToken)
    {
        var registrations = await store.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        var servable = OrderServable(registrations);
        foreach (var candidate in servable)
        {
            var reader = rangeReaders.FirstOrDefault(rangeReader => rangeReader.Provider == candidate.Provider);
            if (reader is not null)
            {
                return new ZarrServableRegistrationResolution(candidate, reader, true);
            }
        }

        return new ZarrServableRegistrationResolution(null, null, servable.Length > 0);
    }
}
