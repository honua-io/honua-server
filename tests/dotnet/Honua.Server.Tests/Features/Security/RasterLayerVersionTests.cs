// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Security;

// Version management covers feature layers only. Each request is first made while the service has a feature layer, where
// it succeeds. The service answers to its name and to its metadata id.
[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Update)]
public sealed class RasterLayerVersionTests(RasterCatalogFixture fixture) : IClassFixture<RasterCatalogFixture>, IAsyncLifetime
{
    private const int RasterLayer = 0;
    private const int FeatureLayer = 1;
    private static readonly string[] _addresses = [RasterCatalogFixture.RasterServiceName, RasterCatalogFixture.RasterService];

    private static readonly AccessPolicy _policy = new() { AllowAnonymous = true, AllowedWriteRoles = [RasterCatalogFixture.Editor] };

    private static readonly Dictionary<string, (string Operation, Func<int, (string Key, string Value)[]> Form)> _requests = new(StringComparer.Ordinal)
    {
        ["post rows"] = ("post", static layer => [("rows", Rows(layer))]),
        ["post the version"] = ("post", static _ => []),
        ["post rows in a job"] = ("post", static layer => [("rows", Rows(layer)), ("async", "true")]),
        ["post the version in a job"] = ("post", static _ => [("async", "true")]),
        ["reconcile and post"] = ("reconcile", static _ => [("withPost", "true")]),
        ["restore rows"] = ("restoreRows", static layer => [("rows", Rows(layer))]),
    };

    private HttpClient _client = null!;
    private string _service = RasterCatalogFixture.RasterService;

    public static TheoryData<string> Addresses => [.. _addresses];

    public static TheoryData<string, string> Requests
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var address in _addresses)
            {
                foreach (var name in _requests.Keys)
                {
                    data.Add(address, name);
                }
            }

            return data;
        }
    }

    public async Task InitializeAsync()
    {
        _client = await fixture.EditorAsync();
        await fixture.RestoreAsync();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        return Task.CompletedTask;
    }

    [IntegrationTheory]
    [MemberData(nameof(Requests))]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/restoreRows")]
    public async Task VersionEdit_ServiceWithoutAFeatureLayer_IsRefused(string address, string name)
    {
        _service = address;
        var (operation, form) = _requests[name];
        var version = await CreateEditedVersionAsync();
        var stored = await fixture.StoredAsync();
        var accepted = await SendToVersionAsync(version, operation, form(FeatureLayer));
        (await fixture.StoredAsync()).Should().NotBe(stored, accepted);

        await ExpectRefusalAsync(await CreateEditedVersionAsync(), target => SendToVersionAsync(target, operation, form(RasterLayer)));
    }

    [IntegrationTheory]
    [InlineData(RasterCatalogFixture.RasterServiceName, "false")]
    [InlineData(RasterCatalogFixture.RasterServiceName, "true")]
    [InlineData(RasterCatalogFixture.RasterService, "false")]
    [InlineData(RasterCatalogFixture.RasterService, "true")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    public async Task Reconcile_ServiceWithoutAFeatureLayer_IsRefused(string address, string inAJob)
    {
        _service = address;
        var accepted = await SendToVersionAsync(await CreateEditedVersionAsync(), "reconcile", [("async", inAJob)]);
        accepted.Should().NotContain("\"error\"");

        await ExpectRefusalAsync(await CreateEditedVersionAsync(), async version =>
        {
            var refused = await SendToVersionAsync(version, "reconcile", [("async", inAJob)]);
            refused.Should().Contain("no feature layers");
            return refused;
        });
    }

    [IntegrationTheory]
    [MemberData(nameof(Addresses))]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    public async Task ResolveConflicts_ServiceWithoutAFeatureLayer_IsRefused(string address)
    {
        _service = address;
        var resolved = await ResolveAsync(await CreateConflictedVersionAsync(), FeatureLayer);
        resolved.Should().Contain("\"remaining\":0");

        var version = await CreateConflictedVersionAsync();
        await ExpectRefusalAsync(version, target => ResolveAsync(target, RasterLayer));

        PublishWithAFeatureLayer();
        (await ResolveAsync(version, FeatureLayer)).Should().Contain("\"resolved\":1", "the conflict was still there");
    }

    [IntegrationTheory]
    [MemberData(nameof(Addresses))]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/create")]
    public async Task CreateVersion_ServiceWithoutAFeatureLayer_IsRefused(string address)
    {
        _service = address;
        await ExpectRefusalAsync(string.Empty, _ => CreateVersionAsync());
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task EditInAVersion_RasterLayer_IsRefused()
        => await ExpectRefusalAsync(await CreateEditedVersionAsync(), version => EditAsync(RasterCatalogFixture.RasterService, "OTHER", version));

    private string VersionsUrl => $"/rest/services/{_service}/VersionManagementServer";

    private static string Rows(int layer) => $$"""[{"layerId":{{layer}},"objectIds":[1]}]""";

    private async Task ExpectRefusalAsync(string version, Func<string, Task<string>> send)
    {
        var stored = await fixture.StoredAsync();
        foreach (var order in Enum.GetValues<RasterCatalogFixture.CatalogOrder>())
        {
            fixture.PublishForEditing(_policy, order);
            fixture.DescribeRasterAsFeatures();
            fixture.PublishRasterAsFeatureLayer();
            var refused = await send(version);
            (await fixture.StoredAsync()).Should().Be(stored, refused);
            refused.Should().Contain("\"error\"");

            fixture.WithdrawFeatureLayer();
            refused = await send(version);
            (await fixture.StoredAsync()).Should().Be(stored, refused);
            refused.Should().Contain("\"error\"");
        }
    }

    private void PublishWithAFeatureLayer()
    {
        fixture.PublishForEditing(_policy);
        fixture.AddFeatureLayerToTheImageService();
    }

    private async Task<string> CreateEditedVersionAsync()
    {
        PublishWithAFeatureLayer();
        using var created = JsonDocument.Parse(await CreateVersionAsync());
        var version = created.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString()!;
        (await EditAsync(RasterCatalogFixture.FeatureService, "BRANCH", version)).Should().Contain("\"success\":true");
        return version;
    }

    private async Task<string> CreateConflictedVersionAsync()
    {
        var version = await CreateEditedVersionAsync();
        (await EditAsync(RasterCatalogFixture.FeatureService, $"DEFAULT {version}", string.Empty)).Should().Contain("\"success\":true");
        await SendToVersionAsync(version, "reconcile", []);
        return version;
    }

    private Task<string> CreateVersionAsync()
        => PostFormAsync($"{VersionsUrl}/create", ("versionName", $"edits-{Guid.NewGuid():N}"), ("accessPermission", "private"));

    private Task<string> ResolveAsync(string version, int layer)
        => SendToVersionAsync(version, "resolveConflicts",
            [("conflicts", $$"""[{"layerId":0,"serviceLayerId":{{layer}},"objectId":1,"choice":"version"}]""")]);

    private Task<string> EditAsync(string service, string name, string version)
        => PostFormAsync($"/rest/services/{service}/FeatureServer/0/applyEdits",
            ("updates", JsonSerializer.Serialize(new[] { new { attributes = new { objectid = 1, name } } })), ("gdbVersion", version));

    private async Task<string> SendToVersionAsync(string version, string operation, (string Key, string Value)[] form)
    {
        var answer = await PostFormAsync($"{VersionsUrl}/versions/{version}/{operation}", form);
        using var json = JsonDocument.Parse(answer);
        return json.RootElement.TryGetProperty("statusUrl", out var status) ? await WaitForJobAsync(status.GetString()!) : answer;
    }

    private async Task<string> WaitForJobAsync(string status)
    {
        string answer;
        do
        {
            await Task.Delay(100);
            answer = await _client.GetStringAsync(status);
        }
        while (answer.Contains("pending", StringComparison.OrdinalIgnoreCase) || answer.Contains("running", StringComparison.OrdinalIgnoreCase));

        return answer;
    }

    private async Task<string> PostFormAsync(string path, params (string Key, string Value)[] fields)
    {
        using var content = new FormUrlEncodedContent(
            fields.Append(("f", "json")).Select(static field => new KeyValuePair<string, string>(field.Item1, field.Item2)));
        using var response = await _client.PostAsync(path, content);
        return await response.Content.ReadAsStringAsync();
    }
}
