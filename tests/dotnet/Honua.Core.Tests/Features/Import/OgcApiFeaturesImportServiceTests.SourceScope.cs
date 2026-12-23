// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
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
}
