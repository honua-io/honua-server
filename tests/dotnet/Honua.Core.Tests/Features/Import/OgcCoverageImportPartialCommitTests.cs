// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests.Features.Import;

public sealed class OgcCoverageImportPartialCommitTests
{
    private const string ServiceUrl = "https://example.com/geoserver/wcs";
    private static readonly byte[] MinimalTiffBytes = [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00];

    [UnitTest]
    public async Task ImportAsync_DatabaseErrorOnSecondCoverage_PreservesFirstCommittedCoverage()
    {
        var rasterImport = Substitute.For<IRasterImportService>();
        var callCount = 0;
        rasterImport.ImportAsync(Arg.Any<RasterImportRequest>(), null, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var req = call.ArgAt<RasterImportRequest>(0);
                if (Interlocked.Increment(ref callCount) == 1)
                {
                    return Task.FromResult(new RasterImportResult
                    {
                        Success = true,
                        RasterId = 101,
                        LayerId = req.LayerId,
                        Name = req.Name,
                        Format = req.Format
                    });
                }

                return Task.FromException<RasterImportResult>(new InvalidOperationException("simulated database outage"));
            });
        using var handler = new TiffStubHandler();
        using var httpClient = new HttpClient(handler);
        var service = new OgcCoverageImportService(httpClient, rasterImport, NullLogger<OgcCoverageImportService>.Instance);

        var result = await service.ImportAsync(BuildTwoCoverageRequest());

        result.Records.Should().HaveCount(2);
        var first = result.Records.Single(static r => r.SourceCoverageId == "cov-a");
        first.Action.Should().Be("imported");
        first.RasterId.Should().Be(101);
        var second = result.Records.Single(static r => r.SourceCoverageId == "cov-b");
        second.Action.Should().Be("failed");
        second.ErrorMessage.Should().Contain("could not be imported");
    }

    [UnitTest]
    public async Task ImportAsync_CancelledAfterFirstCoverageCommitted_ReturnsCommittedCoverageAndMarksInterrupted()
    {
        using var cts = new CancellationTokenSource();
        var rasterImport = Substitute.For<IRasterImportService>();
        rasterImport.ImportAsync(Arg.Any<RasterImportRequest>(), null, Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var req = call.ArgAt<RasterImportRequest>(0);
                await cts.CancelAsync();
                return new RasterImportResult
                {
                    Success = true,
                    RasterId = 202,
                    LayerId = req.LayerId,
                    Name = req.Name,
                    Format = req.Format
                };
            });
        using var handler = new TiffStubHandler();
        using var httpClient = new HttpClient(handler);
        var service = new OgcCoverageImportService(httpClient, rasterImport, NullLogger<OgcCoverageImportService>.Instance);

        var result = await service.ImportAsync(BuildTwoCoverageRequest(), cts.Token);

        result.Records.Should().HaveCount(2);
        var first = result.Records.Single(static r => r.SourceCoverageId == "cov-a");
        first.Action.Should().Be("imported");
        first.RasterId.Should().Be(202);
        var second = result.Records.Single(static r => r.SourceCoverageId == "cov-b");
        second.Action.Should().Be("failed");
        second.ErrorMessage.Should().Contain("interrupted");
    }

    [UnitTest]
    public async Task ImportAsync_CancelledBeforeAnyCoverageCommitted_ThrowsOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var rasterImport = Substitute.For<IRasterImportService>();
        using var handler = new TiffStubHandler();
        using var httpClient = new HttpClient(handler);
        var service = new OgcCoverageImportService(httpClient, rasterImport, NullLogger<OgcCoverageImportService>.Instance);

        await FluentActions.Awaiting(() => service.ImportAsync(BuildTwoCoverageRequest(), cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private static OgcCoverageImportRequest BuildTwoCoverageRequest() => new()
    {
        ServiceType = "WCS",
        ServiceUrl = ServiceUrl,
        Version = "2.0.1",
        Inventory = new MigrationSourceInventoryArtifact
        {
            SourceKind = "ogc-wcs",
            Source = new MigrationSourceIdentity { DisplayName = "demo", BaseUrl = ServiceUrl, Version = "2.0.1" },
            AuthPosture = new MigrationInventoryAuthPosture { Mode = "anonymous" },
            ScanCompleteness = new MigrationInventoryCompleteness { Status = "complete" },
            Summary = new MigrationInventorySummary { ContainerCount = 1, ResourceCount = 2 },
            OverallCompatibility = new MigrationCompatibilityAssessment { Level = "compatible", Reason = "Compatible." },
            Resources = [BuildGeoTiffResource("cov-a"), BuildGeoTiffResource("cov-b")]
        },
        Targets = new Dictionary<string, OgcCoverageImportTarget>(StringComparer.Ordinal)
        {
            ["cov-a"] = new OgcCoverageImportTarget { LayerId = 7, Name = "cov-a" },
            ["cov-b"] = new OgcCoverageImportTarget { LayerId = 8, Name = "cov-b" }
        },
        DryRun = false,
        ApplyMode = true
    };

    private static MigrationInventoryResource BuildGeoTiffResource(string id) => new()
    {
        Id = id,
        ContainerId = "service:wcs",
        Name = id,
        Title = id,
        Kind = "coverage",
        Compatibility = new MigrationCompatibilityAssessment
        {
            Level = "compatible",
            Code = OgcCoverageMigrationCompatibilityCodes.GeoTiffSupported,
            Reason = "GeoTIFF coverage is supported."
        }
    };

    private sealed class TiffStubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(MinimalTiffBytes)
            });
        }
    }
}
