// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

public sealed partial class VersionManagementServerLayerRestrictionTests
{
    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    public async Task PostRows_LayerHidesARow_IsRefusedAsAWholeAndTheRowsStay()
    {
        await ResolveBothConflictsAsync();
        HideTheHiddenRow();

        var both = await PostAsync($"versions/{_version}/post", ("rows", RowsOf(0, _shownId, _hiddenId)), ("f", "json"));
        var shown = await PostAsync($"versions/{_version}/post", ("rows", RowsOf(0, _shownId)), ("f", "json"));
        ShowEveryRow();

        ErrorCodeOf(both).Should().Be(403, both);
        AppliedChangesOf(shown).Should().Be(1, shown);
        (await ReadDifferencesAsync()).Should().Contain(HiddenName + "-branch").And.NotContain(ShownName + "-branch");
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    public async Task PostRowsJob_LayerHidesARow_FailsAndTheRowStays()
    {
        await ResolveBothConflictsAsync();
        HideTheHiddenRow();

        var hidden = await RunPostJobAsync(_hiddenId);
        var shown = await RunPostJobAsync(_shownId);
        ShowEveryRow();

        hidden.Should().Contain("failed");
        shown.Should().Contain("succeeded");
        (await ReadDifferencesAsync()).Should().Contain(HiddenName + "-branch").And.NotContain(ShownName + "-branch");
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    public async Task PostRows_TwoLayersOfADatasetShowDifferentRows_AsksForOneRequestPerLayer()
    {
        await ResolveBothConflictsAsync();
        PublishAsTwoFilteredLayers();

        var together = await PostAsync(
            $"versions/{_version}/post",
            ("rows", $"[{{\"layerId\":0,\"objectId\":{_shownId}}},{{\"layerId\":{SecondLayer},\"objectId\":{_hiddenId}}}]"),
            ("f", "json"));
        var throughTheOtherLayer = await PostAsync($"versions/{_version}/post", ("rows", RowsOf(SecondLayer, _shownId)), ("f", "json"));
        var throughItsLayer = await PostAsync($"versions/{_version}/post", ("rows", RowsOf(SecondLayer, _hiddenId)), ("f", "json"));

        ErrorCodeOf(together).Should().Be(400, together);
        together.Should().Contain("one request for each layer");
        ErrorCodeOf(throughTheOtherLayer).Should().Be(403, throughTheOtherLayer);
        AppliedChangesOf(throughItsLayer).Should().Be(1, throughItsLayer);
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    public async Task FullPost_LayerHidesARow_IsRefusedAsAWholeAndTheRowsStay()
    {
        await ResolveBothConflictsAsync();
        HideTheHiddenRow();

        var syncPost = await PostAsync($"versions/{_version}/post", ("f", "json"));
        var asyncPost = await RunFullPostJobAsync();
        ShowEveryRow();

        ErrorCodeOf(syncPost).Should().Be(403, syncPost);
        asyncPost.Should().Contain("failed");
        (await ReadDifferencesAsync()).Should().Contain(HiddenName + "-branch").And.Contain(ShownName + "-branch");
    }

    private async Task<string> RunFullPostJobAsync()
        => await PollJobAsync(await SendForFullJobAsync());

    private async Task<string> SendForFullJobAsync()
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["async"] = "true",
            ["f"] = "json",
        });
        using var response = await _fixture.Client.PostAsync($"{VersionBase}/versions/{_version}/post", content);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task ResolveBothConflictsAsync()
        => RemainingOf(await ResolveAsync(Resolution(_shownId, 0), Resolution(_hiddenId, 0))).Should().Be(0);

    private void HideTheHiddenRow()
        => ChangeServiceLayers(static layer => layer with
        {
            PermanentFilter = new MetadataV2PermanentFilter { Expression = $"name NOT LIKE '{HiddenName}%'" },
        });

    private void ShowEveryRow() => ChangeServiceLayers(static layer => layer with { PermanentFilter = null });

    private async Task<string> RunPostJobAsync(long objectId)
        => await PollJobAsync(await SendForJobAsync(objectId));

    private async Task<string> PollJobAsync(string acceptedJson)
    {
        using var accepted = JsonDocument.Parse(acceptedJson);
        var status = accepted.RootElement.GetProperty("statusUrl").GetString()!;
        string body;
        do
        {
            await Task.Delay(100);
            body = (await _fixture.Client.GetStringAsync(status)).ToLowerInvariant();
        }
        while (body.Contains("pending") || body.Contains("running"));

        return body;
    }

    private async Task<string> SendForJobAsync(long objectId)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["rows"] = RowsOf(0, objectId),
            ["async"] = "true",
            ["f"] = "json",
        });
        using var response = await _fixture.Client.PostAsync($"{VersionBase}/versions/{_version}/post", content);
        return await response.Content.ReadAsStringAsync();
    }

    private static string RowsOf(int layerId, params long[] objectIds)
        => JsonSerializer.Serialize(new[] { new { layerId, objectIds } });

    private static int AppliedChangesOf(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("appliedChanges", out var applied) ? applied.GetInt32() : -1;
    }
}
