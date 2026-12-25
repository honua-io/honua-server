// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const int NextLinkRowCount = 2500;
    private const string LargerIdentifiers = "row + 50000";
    private const string IdentifiersWithGaps = "row + row / 3";
    private const string ZeroBasedIdentifiers = "row - 1";
    private const string SparseIdentifiers = "NULLIF(row % 7, 0)";

    [IntegrationTheory]
    [InlineData(LargerIdentifiers, "")]
    [InlineData(IdentifiersWithGaps, "")]
    [InlineData(ZeroBasedIdentifiers, "")]
    [InlineData(SparseIdentifiers, "")]
    [InlineData("row", "")]
    [InlineData(LargerIdentifiers, "?$top=5000")]
    [InlineData(LargerIdentifiers, "?$orderby=objectid desc")]
    [InlineData(SparseIdentifiers, "?$orderby=objectid")]
    [Protocol(TestProtocols.ODataV4)]
    [Operation(Operations.Pagination)]
    [Endpoint("GET /odata/Features({layerId})")]
    public async Task NextLink_SourceTableWithSeparateObjectIdColumn_ReachesEveryRowOnce(string identifiers, string options)
    {
        var layer = await PublishTableWithObjectIdColumnAsync(identifiers);

        var rowKeys = new List<long>();
        var pageCount = 0;
        for (var next = $"/odata/Features({layer.StorageLayerId}){options}"; next is not null && pageCount < 8; pageCount++)
        {
            using var page = await GetJsonAsync(next);
            rowKeys.AddRange(page.RootElement.GetProperty("value").EnumerateArray().Select(row => row.GetProperty("ObjectId").GetInt64()));
            next = page.RootElement.TryGetProperty("@odata.nextLink", out var link) ? PathOf(link.GetString()!) : null;
        }

        rowKeys.Should().OnlyHaveUniqueItems().And.HaveCount(NextLinkRowCount);
        pageCount.Should().Be(3);
    }

    private async Task<PublishedLayerSummary> PublishTableWithObjectIdColumnAsync(string identifiers)
    {
        var table = $"numbered_{Guid.NewGuid():N}";
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{table} (gid integer PRIMARY KEY, objectid integer, geom geometry(Point,4326));
            INSERT INTO public.{table}
            SELECT row, {identifiers}, ST_SetSRID(ST_MakePoint(-150 + row * 0.01, 21.3), 4326) FROM generate_series(1, {NextLinkRowCount}) AS row;
            """);
        return await PublishTableAsync(table, "gid");
    }

    private static string PathOf(string link)
        => new Uri(link, UriKind.RelativeOrAbsolute) is { IsAbsoluteUri: true } absolute ? absolute.PathAndQuery : link;
}
