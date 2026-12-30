// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcApiFeaturesImportServiceTests
{
    [UnitTheory]
    [InlineData(HttpStatusCode.InternalServerError, "", OgcApiFeaturesImportErrorCodes.SourceUnreachable)]
    [InlineData(HttpStatusCode.OK, "not json", OgcApiFeaturesImportErrorCodes.InvalidItemsDocument)]
    public async Task ImportCollectionAsync_LaterPageFails_ReportsTheRowsAlreadyStored(
        HttpStatusCode secondPageStatus, string secondPageBody, string expectedErrorCode)
    {
        using var httpClient = new HttpClient(TwoPages(
            () => new CallerOwnedHttpResponseMessage(secondPageStatus) { Content = new StringContent(secondPageBody) }));

        var result = await CreateService(httpClient, new RecordingSink()).ImportCollectionAsync(NewRequest());

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(expectedErrorCode);
        result.FeaturesImported.Should().Be(2);
        result.PagesFetched.Should().Be(1);
        result.ErrorMessage.Should().Contain("2 feature(s) from 1 earlier page(s) were stored.");
    }

    [UnitTest]
    public async Task ImportCollectionAsync_LaterPageTimesOut_ReportsTheRowsAlreadyStored()
    {
        using var httpClient = new HttpClient(TwoPages(() => throw new OperationCanceledException()));

        var result = await CreateService(httpClient, new RecordingSink()).ImportCollectionAsync(NewRequest());

        result.ErrorCode.Should().Be(OgcApiFeaturesImportErrorCodes.Timeout);
        result.FeaturesImported.Should().Be(2);
        result.PagesFetched.Should().Be(1);
        result.ErrorMessage.Should().Contain("2 feature(s) from 1 earlier page(s) were stored.");
    }

    [UnitTest]
    public async Task ImportCollectionAsync_LaterPageStopsEarly_ReportsTheRowsAlreadyStored()
    {
        using var httpClient = new HttpClient(TwoPages(
            () => new CallerOwnedHttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream()) }));

        var result = await CreateService(httpClient, new RecordingSink()).ImportCollectionAsync(NewRequest());

        result.ErrorCode.Should().Be(OgcApiFeaturesImportErrorCodes.SourceUnreachable);
        result.FeaturesImported.Should().Be(2);
        result.PagesFetched.Should().Be(1);
        result.ErrorMessage.Should().Contain("2 feature(s) from 1 earlier page(s) were stored.");
    }

    [UnitTest]
    public async Task ImportCollectionAsync_FirstPageStopsEarly_OmitsEarlierPageMessage()
    {
        using var httpClient = new HttpClient(new StubItemsHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/items", StringComparison.Ordinal)
                ? new CallerOwnedHttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedStream()) }
                : new CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound)));

        var result = await CreateService(httpClient, new RecordingSink()).ImportCollectionAsync(NewRequest());

        result.ErrorCode.Should().Be(OgcApiFeaturesImportErrorCodes.SourceUnreachable);
        result.FeaturesImported.Should().Be(0);
        result.ErrorMessage.Should().NotContain("earlier page(s) were stored");
    }

    private sealed class InterruptedStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new IOException("The response ended prematurely.");
    }

    [UnitTest]
    public async Task ImportCollectionAsync_LaterPageRepeatsAnIdentifier_FailsTheCountCheckAndCountsStoredRows()
    {
        using var httpClient = new HttpClient(TwoPages(() => FeaturePage(["road.2", "road.3"])));

        var result = await CreateService(httpClient, new RecordingSink()).ImportCollectionAsync(NewRequest());

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.FeaturesImported.Should().Be(3);
        result.FeatureCountParity!.State.Should().Be(OgcApiFeaturesFeatureCountParityStates.Fail);
        result.FeatureCountParity.Observed.Should().Be(3);
        result.Warnings.Should().Contain(warning => warning.Contains("repeated", StringComparison.Ordinal));
    }

    private static StubItemsHandler TwoPages(Func<CallerOwnedHttpResponseMessage> secondPage) => new(request =>
        (request.RequestUri!.AbsolutePath.EndsWith("/items", StringComparison.Ordinal), request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal)) switch
        {
            (false, _) => new CallerOwnedHttpResponseMessage(HttpStatusCode.NotFound),
            (true, false) => FeaturePage(["road.1", "road.2"], """{"rel":"next","href":"https://demo.example/ogcapi/collections/roads/items?page=2"}"""),
            (true, true) => secondPage(),
        });

    private static CallerOwnedHttpResponseMessage FeaturePage(string[] ids, string link = "")
    {
        var features = string.Join(",", ids.Select(id =>
            $$"""{ "type": "Feature", "id": "{{id}}", "geometry": null, "properties": {} }"""));
        return new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{ "type": "FeatureCollection", "numberMatched": 4, "links": [{{link}}], "features": [{{features}}] }""",
                System.Text.Encoding.UTF8,
                "application/geo+json")
        };
    }
}
