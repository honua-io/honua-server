// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Providers;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
[Operation(Operations.Wms)]
public sealed class WmsRegisteredGetMapAccessTests : WmsRegisteredGetMapTestBase
{
    private static readonly SKColor _officeColor = new(0, 255, 0);
    private static readonly SKColor _otherTypeColor = new(255, 0, 255);

    [IntegrationTest]
    [SecurityTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_AuthenticatedCallerWithoutRoles_HasReadTheStyleBeforeTheSlot()
    {
        using var anonymous = Fixture.CreateClient();
        using var expected = await anonymous.GetAsync(ParcelsUrl);
        using var client = Fixture.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "reader");
        using var listener = CaptureRoundTrips();

        using var response = await GetMapBehindFullSlotsAsync(client, ParcelsUrl, AssertStyleReadOnceWithMasks);

        (await ReadCentrePixelAsync(response)).Should().Be(ParcelsColor);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(await expected.Content.ReadAsByteArrayAsync());
        AssertStyleReadOnceWithMasks();
    }

    [IntegrationTest]
    [SecurityTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_CallerWithRole_ReadsTheSameStyleInsideTheSlot()
    {
        using var anonymous = Fixture.CreateClient();
        using var expected = await anonymous.GetAsync(ParcelsUrl);
        using var client = Fixture.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "reader");
        client.DefaultRequestHeaders.Add(TestAuthHandler.RolesHeader, "reader");
        using var listener = CaptureRoundTrips();

        using var response = await GetMapBehindFullSlotsAsync(client, ParcelsUrl, () => TripsReading(StyleTable).Should().BeEmpty());

        (await ReadCentrePixelAsync(response)).Should().Be(ParcelsColor);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(await expected.Content.ReadAsByteArrayAsync());
        TripsReading(StyleTable).Should().ContainSingle().Which.Should().NotContain(MaskTable);
        TripsReading(RowPolicyTable).Should().ContainSingle();
    }

    [IntegrationTheory]
    [SecurityTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [InlineData("*")]
    [InlineData("reader")]
    public async Task GetMap_RowPolicyWithoutMatchingCaller_DrawsNoRows(string policyRole)
    {
        using var client = Fixture.CreateClient();
        await using var scope = Fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>();
        var policy = await store.CreatePolicyAsync(new RlsPolicy
        {
            Role = policyRole,
            Service = ProviderSmokeGraph.ServiceName,
            Layer = "parcels",
            Attribute = "name",
            ClaimType = "parcel"
        });
        try
        {
            using var listener = CaptureRoundTrips();
            using var restricted = await client.GetAsync(ParcelsUrl);
            (await ReadCentrePixelAsync(restricted)).Alpha.Should().Be(0);
            AssertStyleReadOnceWithMasks();
            TripsReading(RowPolicyTable).Should().ContainSingle();
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }

        using var unrestricted = await client.GetAsync(ParcelsUrl);
        (await ReadCentrePixelAsync(unrestricted)).Should().Be(ParcelsColor);
    }

    [IntegrationTest]
    [SecurityTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_ObjectIdMasked_RefusesTheLayerWithoutReadingFeatures()
    {
        using var client = Fixture.CreateClient();
        await using var scope = Fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(MaskFor("objectid"));
        try
        {
            using var listener = CaptureRoundTrips();
            using var response = await client.GetAsync(ParcelsUrl);
            await AssertServiceExceptionAsync(response, "LayerNotDefined");
            RequestRoundTrips().Should().ContainSingle();
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    [IntegrationTest]
    [SecurityTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_StyledFieldMasked_DrawsTheSameAsTheInSlotPath()
    {
        await StyleParcelsByTypeAsync();
        using var client = Fixture.CreateClient();
        using var visible = await client.GetAsync(ParcelsUrl);
        (await ReadCentrePixelAsync(visible)).Should().Be(_officeColor);
        await using var scope = Fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(MaskFor("type"));
        try
        {
            using var inSlot = await client.GetAsync($"{GetMapUrl}{RoadsLayer},{ParcelsLayer}");
            using var listener = CaptureRoundTrips();
            using var response = await client.GetAsync(ParcelsUrl);

            var pixel = await ReadCentrePixelAsync(response);
            pixel.Should().Be(_otherTypeColor);
            pixel.Should().Be(await ReadCentrePixelAsync(inSlot));
            AssertStyleReadOnceWithMasks();
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    [IntegrationTheory]
    [SecurityTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [InlineData(ParcelsLayer, 1)]
    [InlineData($"{RoadsLayer},{ParcelsLayer}", 2)]
    public async Task GetMap_MaskRemovedWhileWaiting_KeepsTheFieldHiddenAsAuthorized(string layers, int styleReads)
    {
        await StyleParcelsByTypeAsync();
        using var client = Fixture.CreateClient();
        await using var scope = Fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(MaskFor("type"));
        try
        {
            using var listener = CaptureRoundTrips();
            using var response = await GetMapBehindFullSlotsAsync(
                client, GetMapUrl + layers, async () => await store.DeletePolicyAsync(policy.PolicyId));

            (await ReadCentrePixelAsync(response)).Should().Be(_otherTypeColor);
            TripsReading(StyleTable).Should().HaveCount(styleReads);
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    private static FieldMaskPolicy MaskFor(string field) => new()
    {
        Role = "*",
        Service = ProviderSmokeGraph.ServiceName,
        Layer = "parcels",
        Attribute = field
    };

    private async Task StyleParcelsByTypeAsync()
    {
        PublishGraph(AddRoads(BuildParcelsGraph()));
        var style = CircleStyle("#0000ff").Replace(
            "\"#0000ff\"", """["match",["get","type"],"office","#00ff00","#ff00ff"]""", StringComparison.Ordinal);
        await using var connection = await Fixture.Postgres.GetConnectionAsync(Fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE honua.layers SET maplibre_style = '{style}'::jsonb WHERE layer_id = {ParcelsStorageId}";
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }
}
