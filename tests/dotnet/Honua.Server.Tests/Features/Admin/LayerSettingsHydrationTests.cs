// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using static Honua.Server.Tests.Features.Admin.LayerSettingsTestHost;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class LayerSettingsHydrationTests
{
    private const string ServiceLayerPath = $"/api/v1/admin/services/{ServiceName}/layers/0/metadata";
    private static readonly string DisplayPath = $"/api/v1/admin/metadata/layers/{ParcelsLayerId}/display";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task ServiceLayerMetadata_Get_ReturnsEditingPolicyAndDisplay()
    {
        await using var fixture = await StartAsync(Graph());
        using var client = CreateAdminClient(fixture);

        using var response = await client.GetAsync(ServiceLayerPath);

        response.Be200Ok();
        var data = await ReadDataAsync(response);
        var policy = data.GetProperty("editingPolicy");
        policy.GetProperty("allowCreate").GetBoolean().Should().BeTrue();
        policy.GetProperty("allowUpdate").GetBoolean().Should().BeTrue();
        policy.GetProperty("allowDelete").GetBoolean().Should().BeFalse();
        policy.GetProperty("supportsAttachments").GetBoolean().Should().BeFalse();
        policy.GetProperty("globalIdField").GetString().Should().Be("global_id");
        var display = data.GetProperty("display");
        display.GetProperty("minScale").GetDouble().Should().Be(25000);
        display.GetProperty("maxScale").GetDouble().Should().Be(500);
        display.GetProperty("displayField").GetString().Should().Be("parcel_name");
        data.GetProperty("timeInfo").GetProperty("startTimeField").GetString().Should().Be("observed_at");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task ServiceLayerMetadata_Put_SavesDisplayTimeAndEditingTogether()
    {
        await using var fixture = await StartAsync(Graph());
        using var client = CreateAdminClient(fixture);

        using var put = await PutJsonAsync(client, ServiceLayerPath, """
            {
              "display": { "minScale": 100000, "maxScale": 1000, "displayField": "OWNER_NAME", "defaultVisibility": false },
              "timeInfo": { "startTimeField": "updated_at" },
              "editing": { "create": false, "update": true, "delete": true, "supportsAttachments": true }
            }
            """);
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        using var reloaded = await client.GetAsync(ServiceLayerPath);

        var data = await ReadDataAsync(reloaded);
        var policy = data.GetProperty("editingPolicy");
        policy.GetProperty("allowCreate").GetBoolean().Should().BeFalse();
        policy.GetProperty("allowDelete").GetBoolean().Should().BeTrue();
        policy.GetProperty("supportsAttachments").GetBoolean().Should().BeTrue();
        var display = data.GetProperty("display");
        display.GetProperty("minScale").GetDouble().Should().Be(100000);
        display.GetProperty("displayField").GetString().Should().Be("owner_name");
        display.GetProperty("defaultVisibility").GetBoolean().Should().BeFalse();
        data.GetProperty("timeInfo").GetProperty("startTimeField").GetString().Should().Be("updated_at");
    }

    [IntegrationTheory]
    [InlineData("""{"display":{"displayField":"nonexistent_column"}}""")]
    [InlineData("""{"display":{"minScale":100,"maxScale":5000}}""")]
    [InlineData("""{"timeInfo":{"startTimeField":"nonexistent_column"}}""")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task ServiceLayerMetadata_InvalidDisplayOrTime_AnswersBadRequestAndSavesNothing(string payload)
    {
        await using var fixture = await StartAsync(Graph());
        using var client = CreateAdminClient(fixture);
        var etag = fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await PutJsonAsync(client, ServiceLayerPath, payload);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(etag);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    public async Task LayerDisplay_Put_ClearsScalesAndTimeFields()
    {
        await using var fixture = await StartAsync(Graph());
        using var client = CreateAdminClient(fixture);

        using var response = await PutJsonAsync(client, DisplayPath,
            """{"clearMinScale":true,"clearMaxScale":true,"timeInfo":{"startTimeField":"","endTimeField":"","trackIdField":""}}""");

        response.Be200Ok();
        var data = await ReadDataAsync(response);
        data.GetProperty("minScale").ValueKind.Should().Be(JsonValueKind.Null);
        data.GetProperty("maxScale").ValueKind.Should().Be(JsonValueKind.Null);
        data.TryGetProperty("timeInfo", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    public async Task LayerDisplay_Put_SetsDeclaredTimeFieldAndRefusesUndeclaredOne()
    {
        await using var fixture = await StartAsync(Graph());
        using var client = CreateAdminClient(fixture);

        using var refused = await PutJsonAsync(client, DisplayPath, """{"timeInfo":{"endTimeField":"missing"}}""");
        using var saved = await PutJsonAsync(client, DisplayPath, """{"timeInfo":{"endTimeField":"UPDATED_AT"}}""");
        using var reloaded = await client.GetAsync(DisplayPath);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        saved.Be200Ok();
        var timeInfo = (await ReadDataAsync(reloaded)).GetProperty("timeInfo");
        timeInfo.GetProperty("startTimeField").GetString().Should().Be("observed_at");
        timeInfo.GetProperty("endTimeField").GetString().Should().Be("updated_at");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ServiceLayerTarget_LayerOwnedByCallerTenant_Resolves()
    {
        var target = await ResolveTenantOwnedParcelsAsync("tenant-a");

        target.Error.Should().BeNull();
        target.Resource!.Metadata.Id.Should().Be(ParcelsResourceId);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public async Task ServiceLayerTarget_LayerOwnedByAnotherTenant_ResolvesAsNotFound()
    {
        var target = await ResolveTenantOwnedParcelsAsync("tenant-b");

        target.Resource.Should().BeNull();
        target.Error.Should().BeOfType<NotFound<Honua.Infrastructure.Models.ApiResponse<object>>>();
    }

    private static async Task<ServiceSettingsEndpoints.FeatureLayerTarget> ResolveTenantOwnedParcelsAsync(string callerTenant)
    {
        var graph = WithParcels(Graph(), parcels => parcels with { Metadata = parcels.Metadata with { Tenant = "tenant-a" } });
        var snapshot = await new TestMetadataV2GraphProvider(graph).GetCurrentAsync();
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(callerTenant);
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(tenant)
                .AddSingleton(Options.Create(new TenantContextOptions { Enabled = true }))
                .BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", callerTenant)], "PortalToken")),
        };
        return ServiceSettingsEndpoints.ResolveFeatureLayerTarget(context, snapshot, new(ServiceName, 0));
    }
}
