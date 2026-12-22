// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Stac.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Stac.Services;

public sealed class StacBoundItemQueryExecutorTests
{
    private static readonly string[] StringValues = ["alpha", "beta"];
    private static readonly int[] IntValues = [1, 2];
    private static readonly long[] LongValues = [10L, 20L];
    private static readonly double[] DoubleValues = [1.5, 2.5];
    private static readonly bool[] BoolValues = [true, false];
    private static readonly short[] ShortValues = [3, 4];
    private static readonly short[][] NestedShortValues = [[5, 6], [7]];
    private static readonly object?[] ObjectValues = ["x", 9];
    private static readonly byte[] Payload = [1, 2, 3];

    [UnitTest]
    public void BuildPropertyBag_WithArraysListsAndTimeSpan_EmitsJsonArraysAndFormattedDuration()
    {
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("strings", StringValues)
            .Add("ints", IntValues)
            .Add("longs", LongValues)
            .Add("doubles", DoubleValues)
            .Add("bools", BoolValues)
            .Add("shorts", ShortValues)
            .Add("nestedShorts", NestedShortValues)
            .Add("objects", ObjectValues)
            .Add("list", new List<object?> { "y", 10 })
            .Add("duration", TimeSpan.FromMinutes(15))
            .Add("label", "station")
            .Add("bytes", Payload);
        var feature = Feature.Create(1, geometry: null, attributes);
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "items" }
        };

        var properties = StacBoundItemQueryExecutor.BuildPropertyBag(feature, resource);

        Assert.Equal("""["alpha","beta"]""", properties["strings"].GetRawText());
        Assert.Equal("[1,2]", properties["ints"].GetRawText());
        Assert.Equal("[10,20]", properties["longs"].GetRawText());
        Assert.Equal("[1.5,2.5]", properties["doubles"].GetRawText());
        Assert.Equal("[true,false]", properties["bools"].GetRawText());
        Assert.Equal("[3,4]", properties["shorts"].GetRawText());
        Assert.Equal("[[5,6],[7]]", properties["nestedShorts"].GetRawText());
        Assert.Equal("""["x",9]""", properties["objects"].GetRawText());
        Assert.Equal("""["y",10]""", properties["list"].GetRawText());
        Assert.Equal("00:15:00", properties["duration"].GetString());
        Assert.Equal("station", properties["label"].GetString());
        Assert.Equal(Convert.ToBase64String(Payload), properties["bytes"].GetString());
    }
}
