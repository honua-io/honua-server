// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features.Services;

public sealed class OgcFeatureIdentifierResolverReadTests
{
    [UnitTest]
    public void GetPublicId_MappedFeatureAttributes_AvoidsPerRowEnumeration()
    {
        // Match the attribute comparer used by the storage-mapped Postgres reader.
        var attributes = ImmutableDictionary.Create<string, object?>(StringComparer.OrdinalIgnoreCase)
            .Add("category", "test");
        var row = Feature.Create(1, null, attributes);
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "CATEGORY", Type = MetadataV2FieldType.String, SemanticRoles = ["id.primary"] }]
        };
        var ordinal = row with { Attributes = row.Attributes.WithComparers(StringComparer.Ordinal) };
        OgcFeatureIdentifierResolver.GetPublicId(row, resource).Should().Be("test");
        OgcFeatureIdentifierResolver.GetPublicId(ordinal, resource).Should().Be("test");

        long Measure(Feature feature)
        {
            var start = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
            {
                GC.KeepAlive(OgcFeatureIdentifierResolver.GetPublicId(feature, resource));
            }
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        _ = Measure(ordinal);
        _ = Measure(row);
        Measure(row).Should().BeLessThan(Measure(ordinal));
    }

    [UnitTest]
    public void GetPublicId_CollidingOrdinalKeys_PreservesFirstEnumeratedMatch()
    {
        // Ordinal maps can contain both spellings. Keep the first matching entry.
        var collision = ImmutableDictionary.Create<string, object?>(StringComparer.Ordinal)
            .Add("category", "low").Add("CATEGORY", "high");
        var first = collision.First();
        var other = first.Key == "category" ? "CATEGORY" : "category";
        var alternate = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = other, Type = MetadataV2FieldType.String, SemanticRoles = ["id.primary"] }]
        };
        OgcFeatureIdentifierResolver.GetPublicId(1, collision, alternate).Should().Be(first.Value);
    }
}
