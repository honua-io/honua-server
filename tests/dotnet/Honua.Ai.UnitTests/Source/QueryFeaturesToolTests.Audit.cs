// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class QueryFeaturesToolTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(0)]
    [InlineData(-1)]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_NonPositiveBboxSrid_ReturnsInvalidArgument(int bboxSrid)
    {
        var reader = Substitute.For<IFeatureReader>();
        var response = await DispatchAsync(
            reader,
            QueryFeaturesTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":0,"bbox":[-10,-10,10,10],"bboxSrid":{{bboxSrid}}}""");

        AssertInvalidArgument(response);
        reader.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_query_features")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task QueryFeatures_NonFiniteFloatAttributes_SerializesAsNull()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                TotalCount = 1,
                Items =
                [
                    new Feature
                    {
                        Id = 1,
                        Geometry = null,
                        Attributes = ImmutableDictionary<string, object?>.Empty
                            .Add("name", "Sensor")
                            .Add("nan_double", double.NaN)
                            .Add("pos_inf_double", double.PositiveInfinity)
                            .Add("neg_inf_double", double.NegativeInfinity)
                            .Add("nan_float", float.NaN)
                            .Add("valid_double", 12.5d)
                            .Add("raw_bytes", new byte[] { 1, 2, 3 })
                            .Add("obs_date", new DateOnly(2026, 12, 30))
                            .Add("obs_time", new TimeOnly(14, 30, 0))
                    }
                ]
            });

        var response = await DispatchAsync(
            reader,
            QueryFeaturesTool.ToolName,
            $$"""{"serviceId":"{{ServiceId}}","serviceLayerIndex":0,"returnGeometry":false}""");

        var structured = SuccessfulContent(response);
        var attributes = structured.GetProperty("features")[0].GetProperty("attributes");
        attributes.GetProperty("nan_double").ValueKind.Should().Be(JsonValueKind.Null);
        attributes.GetProperty("pos_inf_double").ValueKind.Should().Be(JsonValueKind.Null);
        attributes.GetProperty("neg_inf_double").ValueKind.Should().Be(JsonValueKind.Null);
        attributes.GetProperty("nan_float").ValueKind.Should().Be(JsonValueKind.Null);
        attributes.GetProperty("valid_double").GetDouble().Should().Be(12.5d);
        attributes.GetProperty("raw_bytes").GetString().Should().Be(Convert.ToBase64String([1, 2, 3]));
        attributes.GetProperty("obs_date").GetString().Should().Be("2026-12-30");
        attributes.GetProperty("obs_time").GetString().Should().Be("14:30:00.0000000");
    }
}
