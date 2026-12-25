// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

// A version keeps its edits by dataset. What a caller sees or resolves of them is limited by the service's layers.
[Collection("Database")]
[Protocol(TestProtocols.VersionManagementServer)]
[Operation(Operations.VersionManagement)]
public sealed partial class VersionManagementServerLayerRestrictionTests : IAsyncLifetime
{
    private const string ServiceId = BranchVersioningPublicationFixture.ServiceName;
    private const string VersionBase = "/rest/services/" + ServiceId + "/VersionManagementServer";
    private const string ShownName = "conflict-shown";
    private const string HiddenName = "conflict-hidden";
    private const int SecondLayer = 57;

    private readonly WebAppFixture _fixture = new();
    private string _version = null!;
    private long _shownId;
    private long _hiddenId;

    public async Task InitializeAsync()
    {
        _fixture.WithTestLicense(HonuaEdition.Enterprise);
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
        await CreateConflictsAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/inspectConflicts")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    public async Task ConflictReports_LayerHasAFilter_LeaveOutTheHiddenRow()
    {
        (await InspectAsync()).Should().Contain(HiddenName, "no filter is set yet");
        ChangeServiceLayers(static layer => layer with
        {
            PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name NOT LIKE '{HiddenName}%'" },
        });

        var inspected = await InspectAsync();
        var reconciled = await PostAsync($"versions/{_version}/reconcile", ("f", "json"));

        inspected.Should().Contain(ShownName).And.NotContain(HiddenName);
        reconciled.Should().Contain(ShownName).And.NotContain(HiddenName);
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    public async Task ResolveConflicts_LayerHidesTheRow_IsRefusedAndTheConflictStays()
    {
        ChangeServiceLayers(static layer => layer with
        {
            PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name NOT LIKE '{HiddenName}%'" },
        });

        var refused = await PostAsync($"versions/{_version}/resolveConflicts", ("conflicts", TakeVersion(_hiddenId)), ("f", "json"));
        var accepted = await PostAsync($"versions/{_version}/resolveConflicts", ("conflicts", TakeVersion(_shownId)), ("f", "json"));

        using var error = JsonDocument.Parse(refused);
        error.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(403, refused);
        using var result = JsonDocument.Parse(accepted);
        result.RootElement.GetProperty("resolved").GetInt32().Should().Be(1, accepted);
        result.RootElement.GetProperty("remaining").GetInt32().Should().Be(1, "the hidden row is still in conflict");
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    public async Task ConflictRequests_ServiceAddressedByItsMetadataId_AnswerLikeThoseByName()
    {
        var serviceMetadataId = _fixture.GetCurrentV2GraphSnapshot().Index.ServicesByName[ServiceId].Metadata.Id;
        var versionById = $"/rest/services/{serviceMetadataId}/VersionManagementServer/versions/{_version}";

        var reconciled = await SendFormAsync($"{versionById}/reconcile", ("f", "json"));
        var resolved = await SendFormAsync($"{versionById}/resolveConflicts", ("conflicts", TakeVersion(_shownId)), ("f", "json"));

        serviceMetadataId.Should().NotBe(ServiceId);
        reconciled.Should().Contain(ShownName).And.Contain(HiddenName);
        RemainingOf(resolved).Should().Be(1, resolved);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/inspectConflicts")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/differences")]
    public async Task VersionReads_ProtocolTurnedOffOnTheLayer_LeaveOutItsRows()
    {
        (await ReadDifferencesAsync()).Should().Contain(ShownName, "the protocol is still on");
        ChangeServiceLayers(static layer => layer with { DisabledProtocols = [ServiceProtocols.FeatureServer] });

        (await InspectAsync()).Should().NotContain(ShownName);
        (await ReadDifferencesAsync()).Should().NotContain(ShownName);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/inspectConflicts")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/differences")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/restoreRows")]
    public async Task VersionRequests_TwoLayersOfADatasetShowDifferentRows_AskWhichLayerIsMeant()
    {
        PublishAsTwoFilteredLayers();

        var differences = await ReadDifferencesAsync();
        var oneLayer = await PostAsync($"versions/{_version}/differences", ("layers", "[0]"), ("f", "json"));
        var resolved = await PostAsync($"versions/{_version}/resolveConflicts", ("conflicts", TakeVersion(_shownId)), ("f", "json"));
        var restored = await PostAsync(
            $"versions/{_version}/restoreRows",
            ("rows", $"[{{\"layerId\":0,\"objectId\":{_shownId}}},{{\"layerId\":{SecondLayer},\"objectId\":{_shownId}}}]"),
            ("f", "json"));
        var inspected = await InspectAsync();

        ErrorCodeOf(restored).Should().Be(400, restored);
        restored.Should().Contain("one request for each layer");
        ErrorCodeOf(differences).Should().Be(400, differences);
        ErrorCodeOf(resolved).Should().Be(400, resolved);
        resolved.Should().Contain("serviceLayerId", "the answer has to say how a layer is named");
        oneLayer.Should().Contain(ShownName).And.NotContain(HiddenName);
        inspected.Should().Contain(ShownName).And.Contain(HiddenName, "each row is shown by one of the layers");
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/inspectConflicts")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    public async Task ResolveConflicts_TwoFilteredLayersOfADataset_EachConflictIsResolvedThroughALayerThatShowsIt()
    {
        PublishAsTwoFilteredLayers();
        using var inspected = JsonDocument.Parse(await InspectAsync());
        var layersOf = inspected.RootElement.GetProperty("conflicts").EnumerateArray().ToDictionary(
            static conflict => conflict.GetProperty("objectId").GetInt64(),
            static conflict => conflict.GetProperty("serviceLayerIds").EnumerateArray().Select(static id => id.GetInt32()).ToArray());

        var throughTheOtherLayer = await ResolveAsync(Resolution(_shownId, SecondLayer));
        var throughBoth = await ResolveAsync(Resolution(_shownId, 0), Resolution(_hiddenId, SecondLayer));
        var unknownLayer = await ResolveAsync(Resolution(_shownId, 4711));
        var first = await ResolveAsync(Resolution(_shownId, 0));
        var second = await ResolveAsync(Resolution(_hiddenId, SecondLayer));

        layersOf[_shownId].Should().Equal(0);
        layersOf[_hiddenId].Should().Equal(SecondLayer);
        ErrorCodeOf(throughTheOtherLayer).Should().Be(403, throughTheOtherLayer);
        ErrorCodeOf(throughBoth).Should().Be(400, throughBoth);
        throughBoth.Should().Contain("one request for each layer");
        ErrorCodeOf(unknownLayer).Should().Be(403, unknownLayer);
        RemainingOf(first).Should().Be(1, first);
        RemainingOf(second).Should().Be(0, second);
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/restoreRows")]
    public async Task VersionWrites_LayerDoesNotAllowUpdates_AreRefused()
    {
        ChangeServiceLayers(static layer => layer with { Capabilities = ["Query"] });

        var resolved = await ResolveAsync(Resolution(_shownId, 0));
        var restored = await PostAsync(
            $"versions/{_version}/restoreRows", ("rows", $"[{{\"layerId\":0,\"objectId\":{_shownId}}}]"), ("f", "json"));

        ErrorCodeOf(resolved).Should().Be(403, resolved);
        ErrorCodeOf(restored).Should().Be(403, restored);
        (await InspectAsync()).Should().Contain(ShownName);
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    public async Task ResolveConflicts_PrimaryLayerDoesNotAllowUpdates_NumberIsRefused()
    {
        PublishAsTwoFilteredLayers();
        ChangeServiceLayers(static layer => layer.LayerIndex == 0
            ? layer with { IsPrimary = true, PermanentFilter = null, Capabilities = ["Query"] }
            : layer);

        var byNumber = await PostAsync($"versions/{_version}/resolveConflicts", ("conflicts", TakeVersion(_hiddenId)), ("f", "json"));
        var throughThePrimaryLayer = await ResolveAsync(Resolution(_hiddenId, 0));
        var stillInConflict = await InspectAsync();
        var throughTheOtherLayer = await ResolveAsync(Resolution(_hiddenId, SecondLayer));

        ErrorCodeOf(byNumber).Should().Be(403, byNumber);
        ErrorCodeOf(throughThePrimaryLayer).Should().Be(403, throughThePrimaryLayer);
        stillInConflict.Should().Contain(ShownName).And.Contain(HiddenName);
        RemainingOf(throughTheOtherLayer).Should().Be(1, throughTheOtherLayer);
        (await InspectAsync()).Should().Contain(ShownName).And.NotContain(HiddenName);
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    public async Task ResolveConflicts_AnotherLayerHasNoFilter_NumberMeansThePrimaryLayer()
    {
        PublishAsTwoFilteredLayers();
        ChangeServiceLayers(static layer => layer.LayerIndex == SecondLayer
            ? layer with { PermanentFilter = null }
            : layer with { IsPrimary = true });

        var hiddenByThePrimaryLayer = await PostAsync(
            $"versions/{_version}/resolveConflicts", ("conflicts", TakeVersion(_hiddenId)), ("f", "json"));
        var shownByThePrimaryLayer = await PostAsync(
            $"versions/{_version}/resolveConflicts", ("conflicts", TakeVersion(_shownId)), ("f", "json"));
        var throughTheOtherLayer = await ResolveAsync(Resolution(_hiddenId, SecondLayer));

        ErrorCodeOf(hiddenByThePrimaryLayer).Should().Be(403, hiddenByThePrimaryLayer);
        RemainingOf(shownByThePrimaryLayer).Should().Be(1, shownByThePrimaryLayer);
        RemainingOf(throughTheOtherLayer).Should().Be(0, throughTheOtherLayer);
    }

    private void PublishAsTwoFilteredLayers()
    {
        var service = _fixture.GetCurrentV2GraphSnapshot().Index.ServicesByName[ServiceId].Metadata.Id;
        _fixture.MutateV2Graph(graph =>
        {
            var published = graph.Publications.Single(layer => layer.ServiceId == service && layer.LayerIndex == 0);
            return graph with
            {
                Publications =
                [
                    .. graph.Publications.Where(layer => layer != published),
                    published with
                    {
                        IsPrimary = false,
                        PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name LIKE '{ShownName}%'" },
                    },
                    published with
                    {
                        Metadata = published.Metadata with { Id = published.Metadata.Id + "-second" },
                        LayerIndex = SecondLayer,
                        ServiceLocalId = SecondLayer.ToString(CultureInfo.InvariantCulture),
                        IsPrimary = false,
                        PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name LIKE '{HiddenName}%'" },
                    },
                ],
            };
        });
    }

    private Task<string> ResolveAsync(params string[] resolutions)
        => PostAsync($"versions/{_version}/resolveConflicts", ("conflicts", $"[{string.Join(',', resolutions)}]"), ("f", "json"));

    private static string Resolution(long objectId, int serviceLayerId)
        => string.Create(
            CultureInfo.InvariantCulture,
            $$"""{"layerId":0,"serviceLayerId":{{serviceLayerId}},"objectId":{{objectId}},"choice":"version"}""");

    private static int RemainingOf(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("remaining", out var remaining) ? remaining.GetInt32() : -1;
    }

    private static int ErrorCodeOf(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("error", out var error) ? error.GetProperty("code").GetInt32() : 0;
    }

    private async Task CreateConflictsAsync()
    {
        _shownId = await AddAsync(ShownName);
        _hiddenId = await AddAsync(HiddenName);
        using var created = JsonDocument.Parse(await PostAsync(
            "create", ("versionName", $"admin.restrictions-{Guid.NewGuid():N}"), ("accessPermission", "private"), ("f", "json")));
        _version = created.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString()!;
        foreach (var (id, name) in new[] { (_shownId, ShownName), (_hiddenId, HiddenName) })
        {
            await RenameAsync(id, name + "-branch", ("gdbVersion", _version));
            await RenameAsync(id, name + "-default");
        }

        (await PostAsync($"versions/{_version}/reconcile", ("f", "json"))).Should().Contain(ShownName).And.Contain(HiddenName);
    }

    private void ChangeServiceLayers(Func<MetadataV2Layer, MetadataV2Layer> change)
    {
        var service = _fixture.GetCurrentV2GraphSnapshot().Index.ServicesByName[ServiceId].Metadata.Id;
        _fixture.MutateV2Graph(graph => graph with
        {
            Publications = [.. graph.Publications.Select(layer => layer.ServiceId == service ? change(layer) : layer)],
        });
    }

    private async Task<long> AddAsync(string name)
    {
        var body = await EditAsync(("adds", JsonSerializer.Serialize(new[] { new { attributes = new { name } } })));
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("addResults")[0].GetProperty("objectId").GetInt64();
    }

    private async Task RenameAsync(long objectid, string name, params (string Key, string Value)[] options)
        => (await EditAsync([("updates", JsonSerializer.Serialize(new[] { new { attributes = new { objectid, name } } })), .. options]))
            .Should().Contain("\"success\":true");

    private Task<string> EditAsync(params (string Key, string Value)[] fields)
        => SendFormAsync($"/rest/services/{ServiceId}/FeatureServer/0/applyEdits", [.. fields, ("f", "json")]);

    private Task<string> ReadDifferencesAsync() => PostAsync($"versions/{_version}/differences", ("f", "json"));

    private async Task<string> InspectAsync()
        => await _fixture.Client.GetStringAsync($"{VersionBase}/versions/{_version}/inspectConflicts?f=json");

    private Task<string> PostAsync(string operation, params (string Key, string Value)[] fields)
        => SendFormAsync($"{VersionBase}/{operation}", fields);

    private async Task<string> SendFormAsync(string url, params (string Key, string Value)[] fields)
    {
        using var content = new FormUrlEncodedContent(fields.Select(static field => new KeyValuePair<string, string>(field.Key, field.Value)));
        using var response = await _fixture.Client.PostAsync(url, content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private static string TakeVersion(long objectId)
        => string.Create(CultureInfo.InvariantCulture, $$"""[{"layerId":0,"objectId":{{objectId}},"choice":"version"}]""");
}
