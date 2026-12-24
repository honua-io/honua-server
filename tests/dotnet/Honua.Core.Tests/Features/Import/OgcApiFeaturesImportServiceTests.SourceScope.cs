// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcApiFeaturesImportServiceTests
{
    [UnitTest]
    public async Task ImportCollectionAsync_TwoSourcesWithSameCollectionDefaultTable_RefusesSecondWithoutOverwriting()
    {
        var handler = new SinglePageHandler(numberMatchedJsonFragment: "\"numberMatched\": 1,");
        using var httpClient = new HttpClient(handler);
        var sink = new RecordingSink();
        var service = CreateService(httpClient, sink);

        var first = await service.ImportCollectionAsync(NewRequest() with
        {
            ServiceUrl = "https://source-a.example/ogcapi/"
        });
        var second = await service.ImportCollectionAsync(NewRequest() with
        {
            ServiceUrl = "https://source-b.example/ogcapi/"
        });

        first.Success.Should().BeTrue();
        second.Success.Should().BeFalse();
        second.ErrorCode.Should().Be("ogc_api_features.target_source_conflict");
        second.ErrorMessage.Should().Contain("test_schema.roads");
        sink.WrittenFeatures.Should().HaveCount(1);
    }

    [UnitTest]
    public async Task ImportCollectionAsync_TwoCollectionsSameExplicitTable_RefusesSecondWithoutOverwriting()
    {
        var handler = new SinglePageHandler(numberMatchedJsonFragment: "\"numberMatched\": 1,");
        using var httpClient = new HttpClient(handler);
        var sink = new RecordingSink();
        var service = CreateService(httpClient, sink);

        var first = await service.ImportCollectionAsync(NewRequest() with
        {
            CollectionId = "roads",
            TargetTable = "shared_table"
        });
        var second = await service.ImportCollectionAsync(NewRequest() with
        {
            CollectionId = "trails",
            TargetTable = "shared_table"
        });

        first.Success.Should().BeTrue();
        second.Success.Should().BeFalse();
        second.ErrorCode.Should().Be("ogc_api_features.target_source_conflict");
        second.ErrorMessage.Should().Contain("test_schema.shared_table");
        sink.WrittenFeatures.Should().HaveCount(1);
    }

    [UnitTest]
    public async Task ImportCollectionAsync_SameSourceTrailingSlashVariance_ReimportsIdempotently()
    {
        var handler = new SinglePageHandler(numberMatchedJsonFragment: "\"numberMatched\": 1,");
        using var httpClient = new HttpClient(handler);
        var sink = new RecordingSink();
        var service = CreateService(httpClient, sink);

        var first = await service.ImportCollectionAsync(NewRequest() with
        {
            ServiceUrl = "https://source-a.example/ogcapi/"
        });
        var second = await service.ImportCollectionAsync(NewRequest() with
        {
            ServiceUrl = "https://source-a.example/ogcapi"
        });

        first.Success.Should().BeTrue();
        second.Success.Should().BeTrue();
        second.ScopeDriftDetected.Should().BeFalse();
        sink.WrittenFeatures.Should().HaveCount(2);
    }

    [UnitTest]
    public async Task ImportCollectionAsync_TwoSourcesWithDistinctTargetTables_BothSucceed()
    {
        var handler = new SinglePageHandler(numberMatchedJsonFragment: "\"numberMatched\": 1,");
        using var httpClient = new HttpClient(handler);
        var sink = new RecordingSink();
        var service = CreateService(httpClient, sink);

        var first = await service.ImportCollectionAsync(NewRequest() with
        {
            ServiceUrl = "https://source-a.example/ogcapi/",
            TargetTable = "roads_a"
        });
        var second = await service.ImportCollectionAsync(NewRequest() with
        {
            ServiceUrl = "https://source-b.example/ogcapi/",
            TargetTable = "roads_b"
        });

        first.Success.Should().BeTrue();
        second.Success.Should().BeTrue();
        sink.WrittenFeatures.Should().HaveCount(2);
    }

    [UnitTest]
    public async Task ImportCollectionAsync_FirstRunFailsBeforeAnyRow_LeavesTheTableFreeForTheCorrectedAddress()
    {
        using var httpClient = new HttpClient(new StubItemsHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/ogcapi/collections/roads/items" => FeaturePage(["road.1"]),
            _ => new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound)
        }));
        var sink = new RecordingSink();
        var service = CreateService(httpClient, sink);

        var mistyped = await service.ImportCollectionAsync(NewRequest() with { ServiceUrl = "https://demo.example/ogcapi/wrong/" });
        var corrected = await service.ImportCollectionAsync(NewRequest());

        mistyped.ErrorCode.Should().Be(OgcApiFeaturesImportErrorCodes.SourceUnreachable);
        corrected.Success.Should().BeTrue(corrected.ErrorMessage);
        sink.WrittenFeatures.Should().ContainSingle();
    }

    [UnitTest]
    public async Task ImportCollectionAsync_CollectionMovedToANewAddress_ContinuesTheTableOnlyWhenAccepted()
    {
        using var httpClient = new HttpClient(new StubItemsHandler(_ => FeaturePage(["road.1"])));
        var sink = new RecordingSink();
        var service = CreateService(httpClient, sink);
        var moved = NewRequest() with { ServiceUrl = "https://demo.example/ogcapi/v2/" };
        (await service.ImportCollectionAsync(NewRequest())).Success.Should().BeTrue();

        var refused = await service.ImportCollectionAsync(moved);
        var accepted = await service.ImportCollectionAsync(moved with { AcceptMovedSource = true });
        var afterwards = await service.ImportCollectionAsync(moved);

        refused.ErrorCode.Should().Be(OgcApiFeaturesImportErrorCodes.TargetSourceConflict);
        refused.ErrorMessage.Should().Contain("acceptMovedSource");
        accepted.Success.Should().BeTrue(accepted.ErrorMessage);
        accepted.Warnings.Should().Contain(warning => warning.Contains("another address", StringComparison.Ordinal));
        afterwards.Success.Should().BeTrue(afterwards.ErrorMessage);
    }

    [UnitTest]
    public async Task ImportCollectionAsync_TableHoldsAnotherCollection_DoesNotAdviseAcceptingAMove()
    {
        using var httpClient = new HttpClient(new StubItemsHandler(_ => FeaturePage(["road.1"])));
        var sink = new RecordingSink
        {
            RecordFailure = OgcApiFeaturesTargetSourceConflictException.ForAnotherCollection("test_schema", "roads"),
        };

        var result = await CreateService(httpClient, sink).ImportCollectionAsync(NewRequest() with { AcceptMovedSource = true });

        result.ErrorCode.Should().Be(OgcApiFeaturesImportErrorCodes.TargetSourceConflict);
        result.ErrorMessage.Should().Contain("different collection").And.NotContain("acceptMovedSource");
    }
}
