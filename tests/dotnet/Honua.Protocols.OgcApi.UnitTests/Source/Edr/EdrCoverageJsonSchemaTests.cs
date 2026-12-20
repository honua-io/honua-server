// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.Ogc.Api.Edr.Models;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.OgcApi.UnitTests.Edr;

public sealed class EdrCoverageJsonSchemaTests
{
    [UnitTest]
    public async Task CollectionPositionAndCube_ParameterLabelsAndDescriptions_UseI18nObjects()
    {
        var (services, handler) = EdrTestHarness.CreateHandler();

        using var collection = await EdrTestHarness.ExecuteAsync(
            services,
            await handler.GetCollectionAsync(EdrTestHarness.Context(services, "/edr/collections/42"), "42", CancellationToken.None));
        AssertLocalizedParameter(collection.RootElement.GetProperty("parameter_names").GetProperty("band_1"));

        using var position = await EdrTestHarness.ExecuteAsync(
            services,
            await handler.GetPositionAsync(EdrTestHarness.Context(services, "/edr/collections/42/position", "?coords=POINT(1%202)"), "42", CancellationToken.None));
        AssertLocalizedParameter(position.RootElement.GetProperty("parameters").GetProperty("band_1"));
        AssertTemporalCalendar(position.RootElement.GetProperty("domain").GetProperty("referencing"));

        using var cube = await EdrTestHarness.ExecuteAsync(
            services,
            await handler.GetCubeAsync(EdrTestHarness.Context(services, "/edr/collections/42/cube", "?bbox=0,0,2,2&resolution-x=1"), "42", CancellationToken.None));
        AssertLocalizedParameter(cube.RootElement.GetProperty("parameters").GetProperty("band_1"));
        AssertTemporalCalendar(cube.RootElement.GetProperty("domain").GetProperty("referencing"));
    }

    [UnitTest]
    public void EdrUnitLabel_SerializedAsCoverageJson_UsesI18nObject()
    {
        var parameter = new EdrParameter
        {
            Description = ImmutableDictionary.CreateRange([KeyValuePair.Create("en", "Elevation")]),
            Unit = new EdrUnit
            {
                Label = ImmutableDictionary.CreateRange([KeyValuePair.Create("en", "metres")]),
                Symbol = "m",
            },
            ObservedProperty = new EdrObservedProperty
            {
                Label = ImmutableDictionary.CreateRange([KeyValuePair.Create("en", "height")]),
            },
        };
        var coverage = new CoverageJson
        {
            Domain = new CoverageJsonDomain
            {
                DomainType = "PointSeries",
                Axes = ImmutableDictionary<string, CoverageJsonAxis>.Empty,
                Referencing = [],
            },
            Parameters = ImmutableDictionary.CreateRange([KeyValuePair.Create("height", parameter)]),
            Ranges = ImmutableDictionary<string, CoverageJsonRange>.Empty,
        };

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(coverage, EdrJsonContext.Default.CoverageJson));
        var unitLabel = doc.RootElement.GetProperty("parameters").GetProperty("height")
            .GetProperty("unit").GetProperty("label");
        unitLabel.ValueKind.Should().Be(JsonValueKind.Object);
        unitLabel.GetProperty("en").GetString().Should().Be("metres");
    }

    private static void AssertLocalizedParameter(JsonElement parameter)
    {
        var description = parameter.GetProperty("description");
        description.ValueKind.Should().Be(JsonValueKind.Object);
        description.GetProperty("en").GetString().Should().Be("Coverage band 1");

        var label = parameter.GetProperty("observedProperty").GetProperty("label");
        label.ValueKind.Should().Be(JsonValueKind.Object);
        label.GetProperty("en").GetString().Should().Be("band_1");
    }

    private static void AssertTemporalCalendar(JsonElement referencing)
    {
        var temporal = referencing.EnumerateArray()
            .Single(item => item.GetProperty("system").GetProperty("type").GetString() == "TemporalRS");
        temporal.GetProperty("system").GetProperty("calendar").GetString().Should().Be("Gregorian");
    }
}
