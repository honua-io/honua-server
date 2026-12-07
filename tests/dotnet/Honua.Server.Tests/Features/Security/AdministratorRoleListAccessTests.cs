// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Security;

[Collection("Database")]
[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class AdministratorRoleListAccessTests : IAsyncLifetime
{
    private const string ServiceName = "RoleListed";
    private const string LayerName = "Parcels";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        var rolesNoGroupCarries = new AccessPolicy
        {
            AllowAnonymous = false,
            AllowedRoles = ["viewer"],
            AllowedWriteRoles = ["editor"],
        };
        var graph = new TestMetadataV2GraphBuilder()
            .AddService(ServiceName, ServiceName, protocols: [ServiceProtocols.FeatureServer], accessPolicy: rolesNoGroupCarries)
            .AddResource(
                "role-listed-parcels",
                LayerName,
                MetadataV2ObjectType.FeatureDataset,
                fields: [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false }],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point,
                    Bbox = new MetadataV2Bbox { West = -180, South = -90, East = 180, North = 90 },
                },
                accessPolicy: rolesNoGroupCarries)
            .AddStorageBinding("role-listed-binding", "role-listed-parcels", "test.layers.0", storageLayerId: 0)
            .AddPublication(
                "role-listed-publication",
                ServiceName,
                "role-listed-parcels",
                layerIndex: 0,
                storageBindingId: "role-listed-binding",
                publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .Build();
        ((TestMetadataV2GraphProvider)_fixture.GetService<IMetadataV2GraphProvider>())
            .SetGraph(graph, schema: _fixture.CurrentSchema);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task ReadRoleList_NamingRolesNoGroupCarries_StillAdmitsTheAdministrator()
    {
        using var administrator = _fixture.CreateAdminClient();
        using var response = await administrator.GetAsync($"/rest/services/{ServiceName}/FeatureServer?f=json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await LayerNamesAsync(response)).Should().Contain(LayerName);

        using var anonymous = _fixture.CreateClient();
        using var anonymousResponse = await anonymous.GetAsync($"/rest/services/{ServiceName}/FeatureServer?f=json");
        var anonymousBody = await anonymousResponse.Content.ReadAsStringAsync();
        // GeoServices answers some refusals with HTTP 200 and an error document (499 asks for a token);
        // either way nothing is described.
        if (anonymousResponse.StatusCode == HttpStatusCode.OK)
        {
            using var refusal = JsonDocument.Parse(anonymousBody);
            refusal.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().BeOneOf(401, 403, 499);
        }
        else
        {
            anonymousResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        anonymousBody.Should().NotContain(LayerName).And.NotContain("\"layers\"");
    }

    private static async Task<IReadOnlyList<string?>> LayerNamesAsync(HttpResponseMessage response)
    {
        using var metadata = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return metadata.RootElement.GetProperty("layers").EnumerateArray()
            .Select(layer => layer.GetProperty("name").GetString()).ToList();
    }
}
