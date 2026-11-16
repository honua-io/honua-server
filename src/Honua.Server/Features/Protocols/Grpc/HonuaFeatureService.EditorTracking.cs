// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed partial class HonuaFeatureService
{
    private static FeatureEditBatch OmitClientTrackingFields(MetadataV2Object resource, FeatureEditBatch batch)
        => MapTrackingFeatures(batch, feature => feature with
        {
            Attributes = EditorTrackingFields.OmitClientValues(resource, feature.Attributes)
                .ToImmutableDictionary(StringComparer.OrdinalIgnoreCase)
        });

    private static FeatureEditBatch StampEditorTracking(
        MetadataV2Object resource,
        FeatureEditBatch batch,
        EditorTrackingStamp stamp)
    {
        return batch with
        {
            Creates = batch.Creates.Select(StampInsert).ToImmutableArray(),
            Updates = batch.Updates.Select(StampUpdate).ToImmutableArray()
        };

        Feature StampInsert(Feature feature)
        {
            var attributes = feature.Attributes.ToBuilder();
            EditorTrackingFields.StampInsert(resource, attributes, stamp);
            return feature with { Attributes = attributes.ToImmutable() };
        }

        Feature StampUpdate(Feature feature)
        {
            var attributes = feature.Attributes.ToBuilder();
            EditorTrackingFields.StampUpdate(resource, attributes, stamp);
            return feature with { Attributes = attributes.ToImmutable() };
        }
    }

    private static FeatureEditBatch MapTrackingFeatures(FeatureEditBatch batch, Func<Feature, Feature> map)
        => batch with
        {
            Creates = batch.Creates.Select(map).ToImmutableArray(),
            Updates = batch.Updates.Select(map).ToImmutableArray()
        };

    private static object FormatTrackingTimestamp(MetadataV2FieldType? type, DateTimeOffset utcNow)
        => type switch
        {
            MetadataV2FieldType.Date => utcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            MetadataV2FieldType.Time => utcNow.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
            MetadataV2FieldType.String or MetadataV2FieldType.TimestampOffset => utcNow.ToString("O", CultureInfo.InvariantCulture),
            _ => utcNow.ToUnixTimeMilliseconds()
        };
}
