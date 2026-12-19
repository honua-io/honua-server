// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Grpc.Core;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Security;

public sealed partial class GaSecurityFieldMaskMatrixTests
{
    public sealed record ScopedReadOnlyCase
    {
        public required string Method { get; init; }
        public required string Path { get; init; }
        public string? Body { get; init; }
        public string? ContentType { get; init; }
    }

    public static TheoryData<ScopedReadOnlyCase> ScopedReadOnlyCases => new()
    {
        new ScopedReadOnlyCase
        {
            Method = "POST",
            Path = $"{Service}/FeatureServer/0/applyEdits",
            Body = "adds=%5B%7B%22attributes%22%3A%7B%22name%22%3A%22x%22%7D%7D%5D&f=json",
            ContentType = "application/x-www-form-urlencoded",
        },
        new ScopedReadOnlyCase
        {
            Method = "POST",
            Path = "/ogc/features/collections/0/items",
            Body = """{"type":"Feature","properties":{"name":"x"},"geometry":{"type":"Point","coordinates":[-122.5,37.5]}}""",
            ContentType = "application/geo+json",
        },
        new ScopedReadOnlyCase
        {
            Method = "GET",
            Path = "/api/v1/admin/api-keys",
        },
    };

    // ---- 3. Refused layer (objectid masked) omitted from listings and denied on direct access ----

    [IntegrationTheory]
    [Protocol(
        TestProtocols.FeatureServer,
        TestProtocols.MapServer,
        TestProtocols.OgcApiFeatures,
        TestProtocols.OgcApiTiles,
        TestProtocols.ODataV4,
        TestProtocols.Stac,
        TestProtocols.Wfs20,
        TestProtocols.Wms13)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer")]
    [Endpoint("GET /ogc/features/collections")]
    [Endpoint("GET /ogc/tiles/collections")]
    [Endpoint("GET /odata/$metadata")]
    [Endpoint("GET /stac/collections")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /ogc/services/{serviceId}/wms")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    [InlineData("FeatureServer", $"{Service}/FeatureServer?f=json", $"{Service}/FeatureServer/1?f=json")]
    [InlineData("MapServer", $"{Service}/MapServer?f=json", $"{Service}/MapServer/1?f=json")]
    [InlineData("OGC-Features", "/ogc/features/collections?f=json", "/ogc/features/collections/1?f=json")]
    [InlineData("OGC-Tiles", "/ogc/tiles/collections?f=json", "/ogc/tiles/collections/1?f=json")]
    [InlineData("OData", "/odata/$metadata", "/odata/Features(1)")]
    [InlineData("STAC", "/stac/collections", "/stac/collections/1")]
    [InlineData("WFS", "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetCapabilities", "/wfs?SERVICE=WFS&VERSION=2.0.0&REQUEST=GetFeature&TYPENAMES=test:Related_Test_Layer_1")]
    [InlineData("WMS", $"/ogc/services/{WebAppFixture.TestServiceId}/wms?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetCapabilities", null)]
    public async Task RefusedLayer_HttpListingOmitsLayer_AndDirectAccessIsDenied(
        string surface,
        string listingPath,
        string? directPath)
    {
        fixture.Masks.RefuseRelatedLayer = true;
        try
        {
            await AssertListingOmitsRefusedLayerAsync(surface, listingPath);
            if (directPath is not null)
            {
                await AssertDirectAccessDeniedAsync(surface, directPath);
            }
        }
        finally
        {
            fixture.Masks.RefuseRelatedLayer = false;
        }
    }

    private async Task AssertListingOmitsRefusedLayerAsync(string surface, string listingPath)
    {
        using var listingRequest = new HttpRequestMessage(HttpMethod.Get, listingPath);
        listingRequest.Headers.Add(AdminKeyHeader, fixture.ReaderKey);
        if (surface == "OData")
        {
            listingRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));
        }

        using var listingResponse = await _app.Client.SendAsync(listingRequest);
        var listingBody = await listingResponse.Content.ReadAsStringAsync();

        listingResponse.StatusCode.Should().Be(HttpStatusCode.OK, "{0} listing: {1}", surface, listingBody);
        listingBody.Should().NotContain(GaSecurityFieldMaskMatrixFixture.RelatedLayer1Name,
            "{0} listing must omit refused layer", surface);
        listingBody.Should().NotContain("related_test_layer_1",
            "{0} listing must omit refused layer identifier", surface);
    }

    private async Task AssertDirectAccessDeniedAsync(string surface, string directPath)
    {
        using var directRequest = new HttpRequestMessage(HttpMethod.Get, directPath);
        directRequest.Headers.Add(AdminKeyHeader, fixture.ReaderKey);
        using var directResponse = await _app.Client.SendAsync(directRequest);
        var directBody = await directResponse.Content.ReadAsStringAsync();
        if (surface is "FeatureServer" or "MapServer")
        {
            GeoServicesErrorAssertions.AssertGeoServicesError((int)directResponse.StatusCode, directBody, [403]);
        }
        else
        {
            directResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden,
                "{0} direct access to refused layer: {1}", surface, directBody);
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Grpc)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeService")]
    [Endpoint("POST /geospatial.v1.FeatureService/DescribeLayer")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeService")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DescribeLayer")]
    public async Task RefusedLayer_GrpcDescribeServiceOmitsLayer_AndOriginOmitsRelationship()
    {
        fixture.Masks.RefuseRelatedLayer = true;
        try
        {
            using var channel = CreateGrpcWebChannel();
            var client = new Proto.FeatureService.FeatureServiceClient(channel);

            var service = await client.DescribeServiceAsync(new Proto.DescribeServiceRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
            });
            service.Layers.Select(static l => l.LayerId).Should().Contain(0).And.NotContain(1);

            var origin = await client.DescribeLayerAsync(new Proto.DescribeLayerRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = 0,
            });
            origin.Layer.Relationships.Select(static r => r.RelatedLayerId).Should().NotContain(1);

            var act = async () => await client.DescribeLayerAsync(new Proto.DescribeLayerRequest
            {
                ServiceId = WebAppFixture.TestServiceId,
                LayerId = 1,
            });
            (await act.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.PermissionDenied);
        }
        finally
        {
            fixture.Masks.RefuseRelatedLayer = false;
        }
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Mcp)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("POST /mcp tools/call honua_list_layers")]
    [Endpoint("POST /mcp tools/call honua_describe_layer")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task RefusedLayer_McpListLayersOmitsLayer_AndDescribeRefusesWithoutRowCount()
    {
        fixture.Masks.RefuseRelatedLayer = true;
        try
        {
            var list = await InvokeMcpToolAsync(
                new ListLayersTool(NullLogger<ListLayersTool>.Instance),
                """{}""");
            list.IsError.Should().BeFalse();
            list.StructuredContent!.Value.GetRawText()
                .Should().NotContain(GaSecurityFieldMaskMatrixFixture.RelatedLayer1Name);

            var describeAct = () => InvokeMcpToolAsync(
                new DescribeLayerTool(NullLogger<DescribeLayerTool>.Instance),
                $$"""{"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":1,"includeRowCount":true}""");
            await describeAct.Should().ThrowAsync<Honua.Core.Exceptions.ResourceAccessDeniedException>();
        }
        finally
        {
            fixture.Masks.RefuseRelatedLayer = false;
        }
    }

    // ---- 4. Scoped read-only API key denied on mutations/admin & invalid/query-string admin key denied ----

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.OgcApiFeatures, TestProtocols.Admin)]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /api/v1/admin/api-keys")]
    [MemberData(nameof(ScopedReadOnlyCases))]
    public async Task ScopedReadOnlyApiKey_DeniedOnMutationsAndAdmin(ScopedReadOnlyCase testCase)
    {
        var store = _app.Services.GetRequiredService<IAdminApiKeyStore>();
        var readOnly = await store.CreateAsync(
            $"ro-matrix-{Guid.NewGuid():N}",
            [$"read:{WebAppFixture.TestServiceId}"],
            DateTimeOffset.UtcNow.AddMinutes(5),
            "test",
            CancellationToken.None);

        using var request = new HttpRequestMessage(new HttpMethod(testCase.Method), testCase.Path);
        request.Headers.Add(AdminKeyHeader, readOnly.Key);
        if (testCase.Body is not null)
        {
            request.Content = new StringContent(testCase.Body, Encoding.UTF8, testCase.ContentType!);
        }

        using var response = await _app.Client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();

        if (testCase.Path.Contains("/FeatureServer/", StringComparison.Ordinal))
        {
            GeoServicesErrorAssertions.AssertGeoServicesError((int)response.StatusCode, responseBody, [401, 403]);
        }
        else
        {
            new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden }
                .Should().Contain(response.StatusCode, "{0} {1}: {2}", testCase.Method, testCase.Path, responseBody);
        }
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.Admin, TestProtocols.FeatureServer)]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/admin/api-keys")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    [InlineData("/api/v1/admin/api-keys", null, "invalid-key")]
    [InlineData($"/api/v1/admin/services/{WebAppFixture.TestServiceId}/layers/0/export?format=csv", null, "invalid-key")]
    [InlineData("/api/v1/admin/api-keys?api_key=" + WebAppFixture.SharedAdminPassword, null, null)]
    [InlineData("/api/v1/admin/api-keys?token=" + WebAppFixture.SharedAdminPassword, null, null)]
    [InlineData($"/api/v1/admin/services/{WebAppFixture.TestServiceId}/layers/0/export?format=csv&api_key=" + WebAppFixture.SharedAdminPassword, null, null)]
    public async Task InvalidOrQueryStringAdminKey_IsDenied(string path, string? unused, string? headerKey)
    {
        _ = unused;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (headerKey is not null)
        {
            request.Headers.Add(AdminKeyHeader, headerKey);
        }

        using var response = await _app.Client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
    }
}

public sealed class GaSecurityFieldMaskMatrixFixture : IAsyncLifetime
{
    public const string MaskedDisplayField = "notes";
    public const string MaskedStatsField = "founded_year";
    public const string MaskedTemporalField = "timestamp";
    public const string RelatedLayer1Name = "Related Test Layer 1";
    public const string MaskedValue = "withheld-matrix-note";
    public const string MaskedYear = "1998";
    public static readonly string[] LayerMaskedFields = [MaskedDisplayField, MaskedTemporalField, MaskedStatsField];

    public MatrixFieldMasks Masks { get; } = new();

    public string ReaderKey { get; private set; } = string.Empty;

    public WebAppFixture App { get; }

    public GaSecurityFieldMaskMatrixFixture()
        => App = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ReplaceService<IFieldMaskSource>(Masks);

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        var keyStore = App.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await keyStore.CreateAsync(
            $"ga-matrix-reader-{Guid.NewGuid():N}",
            [$"read:{WebAppFixture.TestServiceId}"],
            DateTimeOffset.UtcNow.AddMinutes(30),
            "test",
            CancellationToken.None);
        ReaderKey = created.Key;
        await App.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            Display = (resource.Display ?? new MetadataV2ObjectDisplay()) with { DisplayField = MaskedDisplayField },
        });
        var origin = await InsertAsync(WebAppFixture.TestLayerId, $$"""
            {"name":"masked-probe","notes":"{{MaskedValue}}","timestamp":"{{MaskedYear}}-06-01T00:00:00Z","founded_year":1850,"population":100}
            """);
        await InsertAsync(1, $$"""{"name":"related-1-probe","related_id":{{origin}}}""");
        await InsertAsync(2, $$"""{"name":"related-2-probe","type":"withheld-type","secondary_id":{{origin}}}""");
    }

    public Task DisposeAsync() => App.DisposeAsync();

    private async Task<long> InsertAsync(int layerId, string attributes)
    {
        var schema = App.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await App.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(-122.5, 37.5), 4326), @attributes::jsonb)
            RETURNING objectid;
            """;
        command.Parameters.AddWithValue("layerId", layerId);
        command.Parameters.AddWithValue("attributes", attributes);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public sealed class MatrixFieldMasks : IFieldMaskSource
    {
        public bool RefuseRelatedLayer { get; set; }

        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
        {
            if (RefuseRelatedLayer && string.Equals(resource.Metadata.Name, RelatedLayer1Name, StringComparison.Ordinal))
            {
                throw new Honua.Core.Exceptions.ResourceAccessDeniedException();
            }

            return Task.FromResult(resource.Metadata.Name switch
            {
                "Test Layer" => [.. LayerMaskedFields],
                "Secondary Related Layer" => ImmutableArray.Create("type"),
                _ => ImmutableArray<string>.Empty,
            });
        }
    }
}
