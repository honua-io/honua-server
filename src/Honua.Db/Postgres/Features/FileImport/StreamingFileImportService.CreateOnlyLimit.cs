// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private IAsyncEnumerable<IFeature> ReadGeoJsonFeatures(
        Stream source, ImportLoadMode loadMode, CancellationToken cancellationToken)
    {
        // Read past the configured limit so create-only imports reject truncated input.
        var reader = loadMode == ImportLoadMode.CreateOnly
            ? new StreamingGeoJsonReader(_limits with { MaxFeaturesPerFile = 0 })
            : _geoJsonReader;
        return reader.ReadFeaturesAsync(source, cancellationToken);
    }

    private async IAsyncEnumerable<IFeature> EnforceCreateOnlyFeatureLimit(
        IAsyncEnumerable<IFeature> features, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var count = 0L;
        await foreach (var feature in features.WithCancellation(cancellationToken))
        {
            if (_limits.MaxFeaturesPerFile > 0 && ++count > _limits.MaxFeaturesPerFile)
            {
                throw new InvalidDataException("Create-only input exceeds the maximum feature count.");
            }
            yield return feature;
        }
    }
}
