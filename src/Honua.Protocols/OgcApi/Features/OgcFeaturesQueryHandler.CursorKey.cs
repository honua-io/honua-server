// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesQueryHandler
{
    // Pages follow the declared identifier, so a cursor holds its value. Feature.Id is the storage key,
    // which is a different number when the metadata declares another column as the identifier.
    internal readonly record struct ItemsCursorKey(string FieldName)
    {
        private bool IsStorageKey { get; init; }

        public static ItemsCursorKey? For(MetadataV2Object resource, MetadataV2StorageBinding? binding)
        {
            if (resource.FindPrimaryIdField() is not { Type: MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger } idField)
            {
                return null;
            }

            var storageKey = binding is null
                ? FieldNames.ObjectId
                : binding.FindDocumentStoreKeyField(resource)?.Name ?? binding.ReadStringOption("primaryKeyColumn") ?? idField.Name;
            return new ItemsCursorKey(idField.Name)
            {
                IsStorageKey = storageKey.Equals(idField.Name, StringComparison.OrdinalIgnoreCase) ||
                    storageKey.Equals(idField.SourceColumn, StringComparison.Ordinal)
            };
        }

        public long? Of(Feature feature) => Of(feature.Id, feature.Attributes);

        public long? Of(EncodedGeoJsonFeature feature) => Of(feature.Id, feature.Attributes);

        public long? Of(GmlFeature feature) => Of(feature.Id, feature.Attributes);

        public long? Of(RawGeoJsonFeature feature) => Of(feature.Id, feature.PublicIdJson, feature.PropertiesJson);

        public long? Of(RawGeoServicesFeature feature) => Of(feature.Id, feature.PublicIdJson, feature.AttributesJson);

        private long? Of(long storageKey, IReadOnlyDictionary<string, object?> attributes)
        {
            if (IsStorageKey)
            {
                return storageKey;
            }

            var fieldName = FieldName;
            var value = attributes.FirstOrDefault(pair => pair.Key.Equals(fieldName, StringComparison.OrdinalIgnoreCase)).Value;
            return ParseIdentifier(Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        private long? Of(long storageKey, string? publicIdJson, string? propertiesJson)
        {
            if (IsStorageKey)
            {
                return storageKey;
            }

            if (ParseIdentifier(publicIdJson?.Trim('"')) is { } publicId)
            {
                return publicId;
            }

            using var properties = TryParseJsonObject(propertiesJson);
            return properties is not null && TryGetJsonPropertyIgnoreCase(properties.RootElement, FieldName, out var property)
                ? ParseIdentifier(property.Value.ToString())
                : null;
        }

        private static long? ParseIdentifier(string? value)
            => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var identifier) ? identifier : null;
    }
}
