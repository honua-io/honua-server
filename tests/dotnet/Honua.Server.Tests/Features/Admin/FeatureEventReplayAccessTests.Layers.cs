// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class FeatureEventReplayAccessTests
{
    private const string PartnerService = "partner";
    private const string PartnerDataset = "Partner Layer";
    private const string ReadPartner = $"read:{PartnerService}";
    private const string ReadOtherLayer = $"read:{WebAppFixture.TestServiceId}/Related Test Layer 1";
    private const string PolicyArea = """{"type":"Polygon","coordinates":[[[-123,37],[-122,37],[-122,38],[-123,38],[-123,37]]]}""";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_AdminWriteKey_ReceivesEveryRecordedChange()
    {
        await AddAsync(LayerId, InsideRow);
        await AddAsync(OtherLayerId, OutsideRow);
        await RestrictLayerAsync();
        using var key = await CreateKeyClientAsync("admin:write");

        var changes = await ReplayAllAsync(key);

        changes.Select(NameOf).Should().Contain([InsideRow, OutsideRow]);
        changes.Should().Contain(static change => change.GetRawText().Contains(HiddenNote, StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_ReadableLayerBetweenOthers_FillsEachPageWithItsChanges()
    {
        await AddAsync(LayerId, "first");
        for (var index = 0; index < 5; index++)
        {
            await AddAsync(OtherLayerId, OutsideRow);
        }

        await AddAsync(LayerId, "second");
        using var key = await CreateKeyClientAsync("admin:read", ReadLayer);
        var beforeFirst = (await ReplayAllAsync(_admin)).Single(static change => NameOf(change) == "first").GetProperty("Cursor").GetInt64() - 1;

        using var page = await key.GetAsync(ReplayPath(beforeFirst, limit: 2));

        using var json = JsonDocument.Parse(await page.Content.ReadAsStringAsync());
        json.RootElement.GetProperty("Events").EnumerateArray().Select(NameOf).Should().Equal("first", "second");
        json.RootElement.GetProperty("HasMore").GetBoolean().Should().BeFalse();
        json.RootElement.GetProperty("NextCursor").GetInt64()
            .Should().Be(json.RootElement.GetProperty("Events")[1].GetProperty("Cursor").GetInt64());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_RowLevelSecurity_SelectsTheRowsOfTheCallersClaim()
    {
        await AddAsync(LayerId, InsideRow);
        await AddAsync(LayerId, OutsideRow);
        await CreateRowPolicyAsync("Test Layer", areaGeometry: null);
        using var key = await CreateNamedKeyClientAsync(InsideRow, "admin:read", ReadLayer);

        var changes = await ReplayAllAsync(key);

        changes.Select(NameOf).Should().Contain(InsideRow).And.NotContain(OutsideRow);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_LayerWithARowRuleThatChangesCannotApply_IsLeftOut()
    {
        await AddAsync(LayerId, InsideRow);
        await AddAsync(OtherLayerId, OutsideRow);
        await CreateRowPolicyAsync("Test Layer", PolicyArea);
        using var both = await CreateNamedKeyClientAsync(InsideRow, "admin:read", ReadLayer, ReadOtherLayer);
        using var restrictedOnly = await CreateNamedKeyClientAsync(InsideRow, "admin:read", ReadLayer);

        var changes = await ReplayAllAsync(both);
        using var refused = await restrictedOnly.GetAsync(ReplayPath(cursor: 0, limit: 1000));

        changes.Should().NotBeEmpty().And.OnlyContain(static change => change.GetProperty("LayerId").GetInt32() == OtherLayerId);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_ChangeMadeThroughAnotherService_FollowsTheLayersOfTheCaller()
    {
        await RestrictLayerAsync();
        PublishDatasetThroughPartnerService();
        await AddAsync(LayerId, InsideRow, PartnerService);
        await AddAsync(LayerId, OutsideRow, PartnerService);
        using var filtered = await CreateKeyClientAsync("admin:read", ReadLayer);
        using var partner = await CreateKeyClientAsync("admin:read", ReadPartner);

        (await ReplayAllAsync(filtered)).Select(NameOf).Should().Contain(InsideRow).And.NotContain(OutsideRow);
        (await ReplayAllAsync(partner)).Select(NameOf).Should().Contain([InsideRow, OutsideRow]);
    }

    [IntegrationTheory]
    [InlineData("listed first", "published")]
    [InlineData("listed last", "published")]
    [InlineData("listed first", "unpublished")]
    [InlineData("listed last", "unpublished")]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_Change_IsDeliveredWhenTheCallerReadsEveryDatasetItCanBelongTo(string position, string publication)
    {
        await AddAsync(LayerId, InsideRow);
        await AddAsync(OtherLayerId, OutsideRow);
        AddPartnerDataset(position, publication);
        using var one = await CreateKeyClientAsync("admin:read", ReadLayer, ReadOtherLayer);
        using var both = await CreateKeyClientAsync("admin:read", ReadLayer, ReadOtherLayer, ReadPartner);

        (await ReplayAllAsync(one)).Select(NameOf).Should().Contain(OutsideRow).And.NotContain(InsideRow);
        (await ReplayAllAsync(both)).Any(static change => NameOf(change) == InsideRow).Should().Be(publication == "published");
        (await ReplayAllAsync(_admin)).Select(NameOf).Should().Contain([InsideRow, OutsideRow]);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/feature-events/replay")]
    public async Task Replay_Change_IsDeliveredWhenTheRulesOfEveryDatasetItCanBelongToApply()
    {
        await AddAsync(LayerId, InsideRow);
        await AddAsync(OtherLayerId, OutsideRow);
        AddPartnerDataset("listed last", "published");
        await CreateRowPolicyAsync(PartnerDataset, PolicyArea);
        using var key = await CreateNamedKeyClientAsync(InsideRow, "admin:read", ReadLayer, ReadOtherLayer, ReadPartner);

        (await ReplayAllAsync(key)).Select(NameOf).Should().Contain(OutsideRow).And.NotContain(InsideRow);
    }

    // A second dataset that a recorded change of the test layer can belong to.
    private void AddPartnerDataset(string position, string publication)
        => _app.MutateV2Graph(graph =>
        {
            var service = graph.Services.Single(static service => service.Metadata.Id == "svc-test-feature");
            var layer = graph.Publications.Single(static layer => layer.Metadata.Id == "pub-feature-0");
            var dataset = graph.Resources.Single(static dataset => dataset.Metadata.Id == "res-layer-0");
            var binding = graph.StorageBindings.Single(static binding => binding.Metadata.Id == "binding-layer-0");
            var partnerBinding = binding with
            {
                ResourceId = "res-partner",
                Metadata = binding.Metadata with { Id = "binding-partner" },
            };
            var partnerLayer = layer with
            {
                ServiceId = "svc-partner",
                ResourceId = "res-partner",
                StorageBindingId = "binding-partner",
                Metadata = layer.Metadata with { Id = "pub-partner-0" },
            };
            return graph with
            {
                Resources = [.. graph.Resources, dataset with
                {
                    PrimaryStorageBindingId = "binding-partner",
                    Metadata = dataset.Metadata with { Id = "res-partner", Name = PartnerDataset },
                }],
                StorageBindings = position == "listed first" ? [partnerBinding, .. graph.StorageBindings] : [.. graph.StorageBindings, partnerBinding],
                Services = [.. graph.Services, service with { Metadata = service.Metadata with { Id = "svc-partner", Name = PartnerService } }],
                Publications = publication == "published" ? [.. graph.Publications, partnerLayer] : graph.Publications,
            };
        });

    // The same dataset, published a second time without a layer filter.
    private void PublishDatasetThroughPartnerService()
    {
        _app.MutateV2Graph(static graph =>
        {
            var service = graph.Services.Single(static service => service.Metadata.Id == "svc-test-feature");
            var layer = graph.Publications.Single(static layer => layer.Metadata.Id == "pub-feature-0");
            return graph with
            {
                Services = [.. graph.Services, service with { Metadata = service.Metadata with { Id = "svc-partner", Name = PartnerService } }],
                Publications = [.. graph.Publications, layer with
                {
                    ServiceId = "svc-partner",
                    PermanentFilter = null,
                    Metadata = layer.Metadata with { Id = "pub-partner-0" },
                }],
            };
        });
        _app.EnableV2ServiceEditingCapabilities(PartnerService, ["Query", "Create", "Update", "Delete"]);
    }

    // Rows whose name equals the caller's name claim, inside the area when one is given.
    private async Task CreateRowPolicyAsync(string layer, string? areaGeometry)
    {
        using var created = await _admin.PostAsJsonAsync("/api/v1/admin/rls-policies", new
        {
            role = "*",
            service = "*",
            layer,
            attribute = "name",
            claimType = ClaimTypes.Name,
            areaGeometry,
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
    }
}
