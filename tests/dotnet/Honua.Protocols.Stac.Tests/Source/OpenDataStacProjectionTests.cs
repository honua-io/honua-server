// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Console.Domain;
using Honua.Server.Features.Console.Models;
using Honua.Server.Features.Console;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Trait("Tier", "Fast")]
public sealed class OpenDataStacProjectionTests
{
    [Theory]
    [InlineData("2024-01-01T00:00:00+10:00", "2023-12-31T14:00:00Z")]
    [InlineData("2024-01-01T00:00:00-10:00", "2024-01-01T10:00:00Z")]
    public void OffsetExtent_PreservesInstantInItemAndCollection(string source, string expected)
    {
        var instant = DateTimeOffset.Parse(source, CultureInfo.InvariantCulture);
        var page = new ConsoleOpenDataPage
        {
            ItemId = "dataset",
            TemporalExtent = new ConsoleTemporalExtent { Start = instant, End = instant }
        };
        var publication = new ConsoleStacPublicationState { ItemId = page.ItemId };

        var item = ConsoleOpenDataMapper.BuildStacItem(page, publication, "https://example.test/stac");
        var collection = ConsoleOpenDataMapper.BuildStacCollection(page, publication, "https://example.test/stac");

        item.Properties["datetime"].Should().Be(expected);
        collection.Extent.Temporal.Interval.Single().Should().Equal(expected, expected);
    }

    [Fact]
    public void EmptyOptionalMetadata_SerializesRequiredStac10Members()
    {
        var page = new ConsoleOpenDataPage { ItemId = "dataset", UpdatedAt = DateTimeOffset.UnixEpoch };
        var publication = new ConsoleStacPublicationState { ItemId = page.ItemId };
        var item = ConsoleOpenDataMapper.BuildStacItem(page, publication, "https://example.test/stac");
        var collection = ConsoleOpenDataMapper.BuildStacCollection(page, publication, "https://example.test/stac");

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(item, ConsoleJsonContext.Default.StacProjectionItem));
        json.RootElement.GetProperty("geometry").ValueKind.Should().Be(JsonValueKind.Null);
        json.RootElement.GetProperty("assets").ValueKind.Should().Be(JsonValueKind.Object);
        json.RootElement.GetProperty("assets").EnumerateObject().Should().BeEmpty();
        collection.License.Should().Be("proprietary");
    }

    [Fact]
    public void DuplicateAndCollidingFormats_PreservesEveryDistributionInItemAndCollection()
    {
        var page = new ConsoleOpenDataPage
        {
            ItemId = "dataset",
            Distributions =
            [
                new ConsoleOpenDataDistribution { Title = "First CSV", Format = "csv", AccessUrl = "https://example.test/1.csv" },
                new ConsoleOpenDataDistribution { Title = "Second CSV", Format = "CSV", AccessUrl = "https://example.test/2.csv" },
                new ConsoleOpenDataDistribution { Title = "Explicit suffix", Format = "csv-2", AccessUrl = "https://example.test/3.csv" },
                new ConsoleOpenDataDistribution { Title = "Slash GeoJSON", Format = "geo/json", AccessUrl = "https://example.test/4.geojson" },
                new ConsoleOpenDataDistribution { Title = "Dash GeoJSON", Format = "geo-json", AccessUrl = "https://example.test/5.geojson" },
                new ConsoleOpenDataDistribution { Title = "Blank format", Format = "", AccessUrl = "https://example.test/6.bin" },
            ],
        };
        var publication = new ConsoleStacPublicationState { ItemId = page.ItemId };

        var item = ConsoleOpenDataMapper.BuildStacItem(page, publication, "https://example.test/stac");
        var collection = ConsoleOpenDataMapper.BuildStacCollection(page, publication, "https://example.test/stac");

        var expectedHrefs = page.Distributions.Select(d => d.AccessUrl).ToArray();
        item.Assets.Should().HaveCount(6);
        item.Assets.Values.Select(a => a.Href).Should().BeEquivalentTo(expectedHrefs);
        item.Assets.Keys.Should().Contain(["csv", "csv-2", "csv-2-2", "geo-json", "geo-json-2", "data-5"]);
        collection.Assets.Should().HaveCount(6);
        collection.Assets.Values.Select(a => a.Href).Should().BeEquivalentTo(expectedHrefs);
    }
}
