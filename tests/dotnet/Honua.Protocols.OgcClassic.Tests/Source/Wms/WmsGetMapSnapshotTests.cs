// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
public sealed class WmsGetMapSnapshotTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private readonly IResourceValidator _validator = Substitute.For<IResourceValidator>();

    public async Task InitializeAsync()
    {
        _fixture.ReplaceService(_validator);
        await _fixture.InitializeAsync();
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task GetMap_FilteredLayerRemovedAfterValidation_RendersValidatedPublication()
    {
        RemovePublicationAfterValidation();

        await AssertFilteredMapAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task GetMap_FilteredLayerRemovedAfterValidation_StillAppliesServiceMask()
    {
        var layerName = RemovePublicationAfterValidation();
        var store = _fixture.GetService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "*",
            Service = WebAppFixture.TestServiceId,
            Layer = layerName,
            Attribute = "name"
        });
        try
        {
            using var response = await GetFilteredMapAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await response.Content.ReadAsStringAsync()).Should()
                .Contain("InvalidParameterValue").And.Contain("Invalid FILTER expression.");
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task GetMap_MaskedLayerRemovedAfterValidation_StillAppliesServiceRowPolicy()
    {
        await InsertParkAsync();

        await AssertServiceRowPolicyAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task GetMap_MaskedSourceLayerRemovedAfterValidation_StillAppliesServiceRowPolicy()
    {
        await CreateParkSourceAsync();

        await AssertServiceRowPolicyAsync();
    }

    private async Task AssertServiceRowPolicyAsync()
    {
        var layerName = RemovePublicationAfterValidation();
        var masks = _fixture.GetService<IFieldMaskPolicyStore>();
        var rows = _fixture.GetService<IRlsPolicyStore>();
        var mask = await masks.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "*",
            Service = WebAppFixture.TestServiceId,
            Layer = layerName,
            Attribute = "description"
        });
        RlsPolicy? restriction = null;
        try
        {
            // Hiding an unrelated field projects a new resource. The Park should still render.
            (await CountRenderedPixelsAsync()).Should().BeGreaterThan(0);
            restriction = await rows.CreatePolicyAsync(new RlsPolicy
            {
                Role = "*",
                Service = WebAppFixture.TestServiceId,
                Layer = layerName,
                Attribute = "name",
                ClaimType = "wms-missing-park-claim"
            });

            (await CountRenderedPixelsAsync()).Should().Be(0, "the caller lacks the required claim");
        }
        finally
        {
            if (restriction is not null)
            {
                await rows.DeletePolicyAsync(restriction.PolicyId);
            }
            await masks.DeletePolicyAsync(mask.PolicyId);
        }
    }

    private async Task InsertParkAsync()
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326), '{"name":"Park"}');
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task CreateParkSourceAsync()
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        // Only the source table contains Park, so a managed-table fallback cannot pass the baseline.
        command.CommandText = """
            CREATE TABLE wms_snapshot_parks (
                objectid integer PRIMARY KEY, name text, description text, category text,
                "timestamp" timestamptz, event_date timestamptz, created_date date,
                population integer, area_sq_km double precision, is_capital boolean,
                state text, country text, founded_year integer, rating double precision,
                notes text, shape geometry(Point, 4326) NOT NULL
            );
            INSERT INTO wms_snapshot_parks (objectid, name, shape)
            VALUES (1, 'Park', ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326));
            """;
        await command.ExecuteNonQueryAsync();
        BindParkSource(schema);
    }

    private void BindParkSource(string schema)
    {
        const string table = "wms_snapshot_parks";
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var (_, publication) = GetTestPublication(snapshot);
        var bindingId = snapshot.Index.ResourcesById[publication.ResourceId].StorageBindingIds.Single();
        var options = new Dictionary<string, JsonElement>
        {
            ["schemaName"] = JsonSerializer.SerializeToElement(schema),
            ["tableName"] = JsonSerializer.SerializeToElement(table),
            ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("objectid"),
            ["geometryColumn"] = JsonSerializer.SerializeToElement("shape"),
            ["sourceBacked"] = JsonSerializer.SerializeToElement(true)
        };
        _fixture.MutateV2Graph(graph => graph with
        {
            Revision = graph.Revision + 1,
            StorageBindings = graph.StorageBindings.Select(binding => binding.Metadata.Id == bindingId
                ? binding with { Locator = table, Options = options }
                : binding).ToArray(),
            Publications = graph.Publications.Select(layer => layer.Metadata.Id == publication.Metadata.Id
                ? layer with { StorageBindingId = bindingId }
                : layer).ToArray(),
        });
    }

    private async Task<int> CountRenderedPixelsAsync()
    {
        using var response = await GetFilteredMapAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync())!;
        return bitmap.Pixels.Count(pixel => pixel != SKColors.White);
    }

    private static (MetadataV2Service Service, MetadataV2Layer Publication) GetTestPublication(
        MetadataV2GraphSnapshot snapshot)
    {
        var service = snapshot.Index.ServicesByName[WebAppFixture.TestServiceId];
        var publication = snapshot.Index.PublicationsByService[service.Metadata.Id]
            .Single(layer => layer.LayerIndex == WebAppFixture.TestLayerId);
        return (service, publication);
    }

    private string RemovePublicationAfterValidation()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var (service, publication) = GetTestPublication(snapshot);
        _validator.ValidateServiceV2Async(WebAppFixture.TestServiceId, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service, snapshot));
        _fixture.MutateV2Graph(graph => graph with
        {
            Revision = graph.Revision + 1,
            // Several protocols publish this same resource under the same service name.
            Publications = graph.Publications.Where(layer => layer.ResourceId != publication.ResourceId).ToArray(),
        });
        _fixture.GetCurrentV2GraphSnapshot().Index.ServiceNamesByResource.Should().NotContainKey(publication.ResourceId);

        return snapshot.Index.ResourcesById[publication.ResourceId].Metadata.Name;
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    public async Task GetMap_ValidatorOmitsSnapshot_ResolvesCurrentPublication()
    {
        var service = _fixture.GetCurrentV2GraphSnapshot().Index.ServicesByName[WebAppFixture.TestServiceId];
        _validator.ValidateServiceV2Async(WebAppFixture.TestServiceId, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service));

        await AssertFilteredMapAsync();
    }

    private Task<HttpResponseMessage> GetFilteredMapAsync()
    {
        const string filter = """
            <Filter xmlns="http://www.opengis.net/fes/2.0">
              <PropertyIsEqualTo><ValueReference>name</ValueReference><Literal>Park</Literal></PropertyIsEqualTo>
            </Filter>
            """;
        return _fixture.Client.GetAsync(
            $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0" +
            $"&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&CRS=CRS:84&BBOX=-123,37,-122,38" +
            $"&WIDTH=64&HEIGHT=64&FORMAT=image/png&FILTER={Uri.EscapeDataString(filter)}");
    }

    private async Task AssertFilteredMapAsync()
    {
        using var response = await GetFilteredMapAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        await _validator.Received(1).ValidateServiceV2Async(WebAppFixture.TestServiceId, Arg.Any<CancellationToken>());
    }
}
