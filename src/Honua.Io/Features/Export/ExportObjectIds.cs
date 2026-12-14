// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Io.Export;

// A store returns a declared integer primary key as the feature id, leaving its attribute out. The export
// writers read attributes by field name, so the key is written back under its field before they see the row.
internal static class ExportObjectIds
{
    public static string? ResolveExportedFieldName(MetadataV2Object resource, IEnumerable<ExportField> fields)
        => resource.FindDeclaredIntegerPrimaryIdField()?.Name is { } name
           && fields.Any(field => field.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ? name
            : null;

    public static IAsyncEnumerable<Feature> Fill(IAsyncEnumerable<Feature> features, string? objectIdFieldName)
        => objectIdFieldName is null ? features : FillCore(features, objectIdFieldName);

    private static async IAsyncEnumerable<Feature> FillCore(
        IAsyncEnumerable<Feature> features,
        string objectIdFieldName,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var feature in features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return feature.Attributes.TryGetValue(objectIdFieldName, out var value) && value is not null and not DBNull
                ? feature
                : feature with { Attributes = feature.Attributes.SetItem(objectIdFieldName, feature.Id) };
        }
    }
}
