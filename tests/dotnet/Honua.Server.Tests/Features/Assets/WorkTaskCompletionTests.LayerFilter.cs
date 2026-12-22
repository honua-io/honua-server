// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Assets;

public sealed partial class WorkTaskCompletionTests
{
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_MappedAssetOnlyASiblingLayerHides_IsWritten()
    {
        await MapInspectionFieldsAsync();
        var assetId = _assets.First(static asset => asset.AssetId != "1").AssetId;
        var taskId = await StartedInspectionAsync(assetId);
        _fixture.HideRowsThroughASiblingLayer();

        var accepted = await CompleteAsync(taskId, Completion(3, Later, 4));

        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        using var stored = JsonDocument.Parse((string)(await ReadStoredMappedFeatureAsync(assetId))!);
        stored.RootElement.GetProperty("population").GetInt32().Should().Be(4);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_MappedAssetTheLayerHides_DoesNotWriteTheAsset()
    {
        await MapInspectionFieldsAsync();
        var assetId = _assets.First(static asset => asset.AssetId != "1").AssetId;
        var taskId = await StartedInspectionAsync(assetId);
        var before = await ReadStoredMappedFeatureAsync(assetId);
        _fixture.HideRowsThroughTheTestLayer();

        var refused = await CompleteAsync(taskId, Completion(3, Later, 4));

        refused.StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await ReadStoredMappedFeatureAsync(assetId)).Should().Be(before);
    }
}
