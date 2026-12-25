// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

public enum LayerView
{
    Unfiltered,
    Filtered,
}

// One dataset, published by one service without a filter and by another with one. Every surface that reads it has to
// return all rows through the first layer and only the matching rows through the second.
public sealed class PublishedLayerScopeMatrixFixture : IAsyncLifetime
{
    public const string ShownRow = "scope-shown";
    public const string HiddenRow = "scope-hidden";
    public const string FilteredService = "filtered-view";
    public const int FilteredIndex = 41;
    public const string FilteredSuffix = "-filtered";

    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).WithTestAuthorization();

    public long AllRows { get; private set; }

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        await InsertRowAsync(ShownRow, 37.45, "2001-01-01T00:00:00Z");
        await InsertRowAsync(HiddenRow, 37.55, "1950-01-01T00:00:00Z");
        AllRows = await App.CountStoredFeaturesAsync(WebAppFixture.TestLayerId);
        App.MutateV2Graph(AddFilteredLayer);
    }

    public Task DisposeAsync() => App.DisposeAsync();

    public void MakePrimary(string layerId) => App.MutateV2Graph(graph => graph with
    {
        Publications =
        [
            .. graph.Publications.Select(layer => layer.Metadata.Id is "pub-layer-0" or "pub-layer-0-filtered"
                ? layer with { IsPrimary = layer.Metadata.Id == layerId }
                : layer),
        ],
    });

    public void SetDatasetFilter(MetadataV2PermanentFilter? filter) => App.MutateV2Graph(graph => graph with
    {
        Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == "res-layer-0" ? resource with { PermanentFilter = filter } : resource)],
    });

    // The storage layer number of the dataset is 0, which is also the layer number of the unfiltered layer. Here neither
    // layer has that number or is the primary one. Returns the graph to restore.
    public MetadataV2Graph LeaveStorageNumberToNoLayer()
    {
        MetadataV2Graph? previous = null;
        App.MutateV2Graph(graph =>
        {
            previous = graph;
            return graph with
            {
                Publications =
                [
                    .. graph.Publications.Select(layer => layer.ResourceId != "res-layer-0"
                        ? layer
                        : layer.LayerIndex == FilteredIndex
                            ? layer with { IsPrimary = false }
                            : layer with { IsPrimary = false, LayerIndex = 7, ServiceLocalId = "7" }),
                ],
            };
        });
        return previous!;
    }

    public void RestrictUnfilteredLayerTo(string? role) => App.MutateV2Graph(graph =>
    {
        var hosts = graph.Publications
            .Where(static layer => layer.ResourceId == "res-layer-0" && !layer.Metadata.Id.EndsWith(FilteredSuffix, StringComparison.Ordinal))
            .Select(static layer => layer.ServiceId)
            .ToHashSet(StringComparer.Ordinal);
        return graph with
        {
            Services =
            [
                .. graph.Services.Select(service => hosts.Contains(service.Metadata.Id)
                    ? service with { AccessPolicy = role is null ? null : new AccessPolicy { AllowedRoles = [role] } }
                    : service),
            ],
        };
    });

    // Both return the graph to restore.
    public MetadataV2Graph WithdrawUnfilteredLayer()
        => Withdraw(static layer => !layer.Metadata.Id.EndsWith(FilteredSuffix, StringComparison.Ordinal));

    public MetadataV2Graph WithdrawFilteredLayer()
        => Withdraw(static layer => layer.Metadata.Id.EndsWith(FilteredSuffix, StringComparison.Ordinal));

    private MetadataV2Graph Withdraw(Func<MetadataV2Layer, bool> isWithdrawn)
    {
        MetadataV2Graph? previous = null;
        App.MutateV2Graph(graph =>
        {
            previous = graph;
            return graph with
            {
                Publications =
                [
                    .. graph.Publications.Select(layer => layer.ResourceId == "res-layer-0" && isWithdrawn(layer)
                        ? layer with { Status = layer.Status with { Lifecycle = MetadataV2LifecycleStatus.Retired } }
                        : layer),
                ],
            };
        });
        return previous!;
    }

    // Returns the graph to restore.
    public MetadataV2Graph ShowOnlyTheFilteredLayerToEveryone()
    {
        MetadataV2Graph? previous = null;
        App.MutateV2Graph(graph =>
        {
            previous = graph;
            var hosts = graph.Publications.Where(static layer => layer.ResourceId == "res-layer-0")
                .Select(static layer => layer.ServiceId).ToHashSet(StringComparer.Ordinal);
            return graph with
            {
                Services =
                [
                    .. graph.Services.Select(service => hosts.Contains(service.Metadata.Id)
                        ? service with
                        {
                            AccessPolicy = new AccessPolicy { AllowAnonymous = service.Metadata.Id.EndsWith(FilteredSuffix, StringComparison.Ordinal) },
                        }
                        : service),
                ],
            };
        });
        return previous!;
    }

    // Requests read the graph of the test's own schema; work outside a request, such as the refresh of a stream's
    // routes, reads the default one.
    public void ShowLayersToBackgroundWork()
    {
        MetadataV2Graph? current = null;
        App.MutateV2Graph(graph => current = graph);
        ((TestMetadataV2GraphProvider)App.GetService<IMetadataV2GraphProvider>()).SetGraph(current!);
    }

    public string Address(string template, LayerView view) => template
        .Replace("{service}", view == LayerView.Filtered ? FilteredService : WebAppFixture.TestServiceId, StringComparison.Ordinal)
        .Replace("{layer}", view == LayerView.Filtered ? "41" : "0", StringComparison.Ordinal)
        .Replace("{suffix}", view == LayerView.Filtered ? FilteredSuffix : string.Empty, StringComparison.Ordinal);

    public Task DescribeShownRowAsync(string description)
        => App.Postgres.ExecuteAsync(
            $$"""
                UPDATE features SET attributes = attributes || jsonb_build_object('description', '{{description}}')
                WHERE layer_id = 0 AND attributes->>'name' = '{{ShownRow}}';
                """,
            App.CurrentSchema);

    private Task InsertRowAsync(string name, double latitude, string timestamp)
        => App.Postgres.ExecuteAsync(
            FormattableString.Invariant($$"""
                INSERT INTO features (layer_id, geometry, attributes)
                VALUES (0, ST_SetSRID(ST_MakePoint(-122.5, {{latitude}}), 4326),
                    jsonb_build_object('name', '{{name}}', 'timestamp', '{{timestamp}}'));
                """),
            App.CurrentSchema);

    // The test graph serves each protocol family from a service of its own, all under one public name.
    private static MetadataV2Graph AddFilteredLayer(MetadataV2Graph graph)
    {
        var layers = graph.Publications.Where(static layer => layer.ResourceId == "res-layer-0").ToArray();
        var hosts = layers.Select(static layer => layer.ServiceId).ToHashSet(StringComparer.Ordinal);
        return graph with
        {
            Services =
            [
                .. graph.Services,
                .. graph.Services.Where(service => hosts.Contains(service.Metadata.Id)).Select(static service => service with
                {
                    Metadata = service.Metadata with { Id = service.Metadata.Id + FilteredSuffix, Name = FilteredService },
                    PublicName = null,
                }),
            ],
            Publications =
            [
                .. graph.Publications.Select(static layer => layer.Metadata.Id == "pub-layer-0" ? layer with { IsPrimary = true } : layer),
                .. layers.Select(static layer => layer with
                {
                    Metadata = layer.Metadata with { Id = layer.Metadata.Id + FilteredSuffix },
                    ServiceId = layer.ServiceId + FilteredSuffix,
                    ServiceLocalId = "41",
                    LayerIndex = FilteredIndex,
                    IsPrimary = false,
                    PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name = '{ShownRow}'" },
                }),
            ],
        };
    }

    public static async Task<string> ReadBodyAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (response.Content.Headers.ContentEncoding.Contains("gzip") || bytes is [0x1F, 0x8B, ..])
            {
                using var unzipped = new MemoryStream();
                await using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                await gzip.CopyToAsync(unzipped);
                bytes = unzipped.ToArray();
            }

            var body = Encoding.UTF8.GetString(bytes);
            response.IsSuccessStatusCode.Should().BeTrue("{0} {1}: {2}", response.StatusCode, response.RequestMessage?.RequestUri, body);
            return body;
        }
    }
}
