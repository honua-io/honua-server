// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Moq;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcCoverageImportServiceTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ImportAsync_EmptyCoverageResponse_IsUnimportableData()
    {
        using var handler = new CountingHandler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) });
        var service = CreateService(handler, new Mock<IRasterImportService>(MockBehavior.Strict).Object);

        var record = (await service.ImportAsync(ApplyRequest(timeoutSeconds: 120))).Records.Should().ContainSingle().Subject;

        record.FailureKind.Should().Be(CoverageImportFailureKinds.UnimportableData);
        record.ErrorMessage.Should().Contain("response was empty");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ImportAsync_SourceSlowerThanTheTimeout_IsASourceTimeout()
    {
        using var handler = new UnansweredHandler();
        var service = CreateService(handler, new Mock<IRasterImportService>(MockBehavior.Strict).Object);

        var record = (await service.ImportAsync(ApplyRequest(timeoutSeconds: 1))).Records.Should().ContainSingle().Subject;

        record.FailureKind.Should().Be(CoverageImportFailureKinds.SourceTimedOut);
        record.ErrorMessage.Should().Contain("within 1 seconds");
    }

    private static OgcCoverageImportRequest ApplyRequest(int timeoutSeconds) => new()
    {
        ServiceType = "WCS",
        ServiceUrl = ServiceUrl,
        Inventory = BuildInventory(BuildGeoTiffResource("dem-tiff")),
        Targets = new Dictionary<string, OgcCoverageImportTarget>(StringComparer.Ordinal)
        {
            ["dem-tiff"] = new OgcCoverageImportTarget { LayerId = 3 }
        },
        DryRun = false,
        ApplyMode = true,
        TimeoutSeconds = timeoutSeconds
    };

    private sealed class UnansweredHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("The delay only ends by cancellation.");
        }
    }
}
