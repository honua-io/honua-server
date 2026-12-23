// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using FluentAssertions.Execution;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcIntegrationTests
{
    private const string OpenCategory = "open";
    private const string ClosedCategory = "closed";

    [IntegrationTest]
    [Operation(Operations.Query, Operations.ApplyEdits)]
    [Endpoint("POST /geospatial.v1.FeatureService/DownloadReplicaPage")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DownloadReplicaPage")]
    public async Task DownloadReplicaPage_DatasetAlsoPublishedWithAFilter_ReplicatesEveryRowOfTheUnfilteredLayer()
    {
        _fixture.MutateV2Graph(PublishOpenRowsAsAnotherLayer);
        var openId = await AddCategorizedFeatureAsync(OpenCategory);
        try
        {
            var snapshot = await DownloadReplicaAsync(ReplicaRequest());
            await SetCategoryAsync(openId, ClosedCategory);
            var resume = ReplicaRequest();
            resume.Checkpoint = snapshot[^1].Checkpoint;
            var delta = await DownloadReplicaAsync(resume);

            using var assertions = new AssertionScope();
            snapshot.SelectMany(static page => page.Upserts).Select(static row => row.Id)
                .Should().HaveCount((int)SeededFeatureCount + 1).And.Contain(openId);
            delta.SelectMany(static page => page.DeletedObjectIds).Should().BeEmpty("the row still exists");
            delta.SelectMany(static page => page.Upserts).Select(static row => (row.Id, row.Attributes["category"].StringValue))
                .Should().Equal((openId, ClosedCategory));
        }
        finally
        {
            await RemoveAddedFeatureAsync(openId);
        }
    }

    private static MetadataV2Graph PublishOpenRowsAsAnotherLayer(MetadataV2Graph graph)
    {
        var unfiltered = graph.Publications.First(static layer => layer.LayerIndex == WebAppFixture.TestLayerId);
        return graph with
        {
            Publications =
            [
                .. graph.Publications,
                unfiltered with
                {
                    Metadata = unfiltered.Metadata with { Id = unfiltered.Metadata.Id + "-open" },
                    LayerIndex = 900,
                    IsPrimary = false,
                    PermanentFilter = new MetadataV2PermanentFilter { Expression = $"category = '{OpenCategory}'" },
                },
            ],
        };
    }

    private async Task<List<Proto.DownloadReplicaPageResponse>> DownloadReplicaAsync(Proto.DownloadReplicaPageRequest request)
    {
        List<Proto.DownloadReplicaPageResponse> pages = [await _client.DownloadReplicaPageAsync(request, _headers)];
        while (pages[^1].HasNextPageToken)
        {
            request.ClearCheckpoint();
            request.PageToken = pages[^1].NextPageToken;
            pages.Add(await _client.DownloadReplicaPageAsync(request, _headers));
        }

        return pages;
    }

    private async Task<long> AddCategorizedFeatureAsync(string category)
    {
        var edits = CategoryEdits();
        edits.Adds.Add(new Proto.Feature
        {
            Attributes =
            {
                ["name"] = new Proto.AttributeValue { StringValue = AddedFeatureName },
                ["category"] = new Proto.AttributeValue { StringValue = category },
            },
            Geometry = new Proto.Geometry { Point = new Proto.PointGeometry { X = AddedFeatureX, Y = AddedFeatureY } },
        });
        var result = (await _client.ApplyEditsAsync(edits, _headers)).AddResults.Should().ContainSingle().Which;
        result.Success.Should().BeTrue();
        return result.ObjectId;
    }

    private async Task SetCategoryAsync(long objectId, string category)
    {
        var edits = CategoryEdits();
        edits.Updates.Add(new Proto.Feature
        {
            Id = objectId,
            Attributes = { ["category"] = new Proto.AttributeValue { StringValue = category } },
        });
        (await _client.ApplyEditsAsync(edits, _headers)).UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
    }

    private static Proto.ApplyEditsRequest CategoryEdits() => new()
    {
        ServiceId = WebAppFixture.TestServiceId,
        LayerId = WebAppFixture.TestLayerId,
        RollbackOnFailure = true,
    };
}
