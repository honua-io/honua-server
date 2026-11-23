// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Honua.Server.Tests.Features.Export;

// Response headers must be ASCII: a layer named with non-ASCII letters must still
// download in every export format, with the UTF-8 name carried in filename*.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class ExportNonAsciiFileNameTests : IAsyncLifetime
{
    private const string LayerName = "Café Zürich";
    private readonly WebAppFixture _fixture = new();
    private string _serviceName = string.Empty;
    private int _serviceLayerIndex;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        RenameTestLayerResource();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("csv", "csv")]
    [InlineData("shapefile", "zip")]
    [InlineData("gpkg", "gpkg")]
    [InlineData("geoparquet", "parquet")]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_NonAsciiLayerName_NamesFileInUtf8(string format, string extension)
    {
        using var client = _fixture.CreateAdminClient();
        using var response = await client.GetAsync(
            $"/api/v1/admin/services/{Uri.EscapeDataString(_serviceName)}/layers/{_serviceLayerIndex}/export?format={format}");
        var body = response.StatusCode == HttpStatusCode.OK ? string.Empty : await response.Content.ReadAsStringAsync();

        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        var disposition = response.Content.Headers.ContentDisposition;
        Assert.NotNull(disposition);
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.Equal($"{_serviceName}_{LayerName}.{extension}", disposition.FileNameStar);
    }

    private void RenameTestLayerResource()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var publication = snapshot.Graph.Publications.First(candidate =>
            snapshot.ResolveStorageLayerId(candidate) == WebAppFixture.TestLayerId &&
            snapshot.ResolveResource(candidate)?.Type == MetadataV2ObjectType.FeatureDataset);
        var resource = snapshot.ResolveResource(publication)!;
        _serviceName = snapshot.Index.ServicesById[publication.ServiceId].Metadata.Name;
        _serviceLayerIndex = publication.LayerIndex
            ?? throw new InvalidOperationException("The fixture's test layer publication has no layer index.");
        var graph = snapshot.Graph with
        {
            Revision = snapshot.Graph.Revision + 1,
            Resources = snapshot.Graph.Resources.Select(candidate => candidate.Metadata.Id == resource.Metadata.Id
                ? candidate with { Metadata = candidate.Metadata with { Name = LayerName } }
                : candidate).ToArray(),
        };
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>().SetGraph(graph, schema: _fixture.MetadataGraphSchema);
    }
}
