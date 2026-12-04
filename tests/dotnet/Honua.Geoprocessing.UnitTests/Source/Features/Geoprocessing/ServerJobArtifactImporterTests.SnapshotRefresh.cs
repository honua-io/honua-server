// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Geoprocessing.Tests;

public sealed partial class ServerJobArtifactImporterTests
{
    [UnitTest]
    public async Task ImportByReference_RefreshesLayersPublishedFromTheTargetTable()
    {
        var artifact = await BufferArtifactAsync("3857", "10");
        var recording = new RecordingImports();
        var publishing = Substitute.For<ILayerPublishingService>();
        var connections = Substitute.For<IDatabaseConnectionProvider>();
        connections.GetConnectionString().Returns("Host=refresh");
        var services = new ServiceCollection()
            .AddSingleton(publishing)
            .AddSingleton(connections)
            .BuildServiceProvider();
        var jobs = Substitute.For<IGeoprocessingJobService>();
        var job = CompletedJob(artifact.Uri, version: 2);
        jobs.GetJobAsync(job.OperationId, Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>()).Returns(job);

        var receipt = await ServerJobArtifactImporter.ImportAsync(
            Command(Reference(artifact, 2, 1)),
            Principal(),
            jobs,
            recording.Service,
            new MemoryServerJobArtifactImportLedger(),
            services,
            CancellationToken.None);

        await publishing.Received(1).RefreshMaterializedFeaturesForSourceTableAsync(
            "Host=refresh", receipt.Schema, receipt.PhysicalTable, Arg.Any<CancellationToken>());
    }
}
