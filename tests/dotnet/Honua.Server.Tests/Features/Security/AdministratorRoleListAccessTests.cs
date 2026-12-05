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
            .AddResource("role-listed-parcels", LayerName, accessPolicy: rolesNoGroupCarries)
            .AddPublication("role-listed-publication", ServiceName, "role-listed-parcels", layerIndex: 0)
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
        using var metadata = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        metadata.RootElement.GetProperty("layers").EnumerateArray()
            .Select(layer => layer.GetProperty("name").GetString())
            .Should().Contain(LayerName);

        using var anonymous = _fixture.CreateClient();
        (await anonymous.GetAsync($"/rest/services/{ServiceName}/FeatureServer?f=json"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
