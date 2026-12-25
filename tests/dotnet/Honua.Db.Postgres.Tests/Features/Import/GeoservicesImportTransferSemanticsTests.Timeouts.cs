// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportTransferSemanticsTests
{
    [IntegrationTest]
    public async Task ImportLayerAsync_SourceAndIndexSlowerThanTheServingLimits_ImportsTheLayer()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("SlowTransfer");
        try
        {
            await using var slowIndex = await SlowIndexBuilds.InSchemaAsync(fixture, schemaName);
            using var source = new SlowPages(new TransferFeatureServerHandler(["A", "B"]));
            var service = CreateService(source, new ServingTimeoutsConnectionProvider(fixture.ConnectionString), schemaName);

            var result = await service.ImportLayerAsync(
                BuildRequest(schemaName) with { JobId = JobIdFor("slow", schemaName) }, progress: null);

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.FeatureCount.Should().Be(2);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportLayerAsync_ReplacementBuildsItsIndex_KeepsThePriorTargetReadable()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ReadableWhileIndexing");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            await using var slowIndex = await SlowIndexBuilds.InSchemaAsync(fixture, schemaName);

            var import = Task.Run(() => CreateService(new TransferFeatureServerHandler(["CCC", "DDD"]), targetSchema: schemaName)
                .ImportLayerAsync(BuildRequest(schemaName)));
            await slowIndex.WaitUntilBuildingAsync();
            var codesReadWhileIndexing = ReadCodes(schemaName, lockTimeout: "500ms");
            var result = await import;

            codesReadWhileIndexing.Should().Equal("AAA", "BBB");
            result.Success.Should().BeTrue(result.ErrorMessage);
            (await ReadCodesAsync(schemaName)).Should().Equal("CCC", "DDD");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private sealed class SlowPages(HttpMessageHandler source) : DelegatingHandler(source)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Query.Contains("resultOffset=0", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
