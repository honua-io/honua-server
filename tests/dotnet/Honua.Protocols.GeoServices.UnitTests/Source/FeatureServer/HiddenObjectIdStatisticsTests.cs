// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// A hidden object ID reads like any other hidden field in a statistics request; counting rows still works.
public sealed class HiddenObjectIdStatisticsTests
{
    private static readonly MetadataV2Object Layer = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, Hidden = true },
            new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String }
        ]
    };

    [UnitTest]
    public void Statistics_OnHiddenObjectId_AreRefused()
    {
        const string json = """[{"statisticType":"max","onStatisticField":"objectid","outStatisticFieldName":"top"}]""";

        FeatureServerQueryHandler.TryParseStatisticsDefinitions(json, Layer, out _, out _).Should().BeFalse();
    }

    [UnitTest]
    public void GroupBy_OnHiddenObjectId_IsRefused()
    {
        FeatureServerQueryHandler.TryParseGroupByFields("objectid", Layer, out _, out _).Should().BeFalse();
    }

    [UnitTest]
    public void RowCount_WithHiddenObjectId_IsAccepted()
    {
        const string json = """[{"statisticType":"count","onStatisticField":"*","outStatisticFieldName":"rows"}]""";

        FeatureServerQueryHandler.TryParseStatisticsDefinitions(json, Layer, out _, out var error)
            .Should().BeTrue(error);
    }
}
