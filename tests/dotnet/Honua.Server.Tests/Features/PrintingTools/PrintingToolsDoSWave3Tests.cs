// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Progress;
using Honua.Infrastructure.Services;
using Honua.Server.Features.PrintingTools;
using Honua.Server.Features.PrintingTools.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.PrintingTools;

[Trait("Component", "PrintingTools")]
public sealed class PrintingToolsDoSWave3Tests
{
    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public void ValidateOperationalLayerCount_ExceedingLimit_ReturnsError()
    {
        var atLimit = new WebMapDefinition
        {
            OperationalLayers =
            [
                new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer/0" },
                new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer/1" }
            ]
        };
        var overLimit = new WebMapDefinition
        {
            OperationalLayers =
            [
                new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer/0" },
                new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer/0" },
                new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer/0" }
            ]
        };

        PrintingToolsRequestHandlers.ValidateOperationalLayerCount(atLimit, maxLayers: 2).Should().BeNull();
        PrintingToolsRequestHandlers.ValidateOperationalLayerCount(overLimit, maxLayers: 2)
            .Should().Contain("maximum allowed operational layers (2)");
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task HandleSubmitJob_OperationalLayersExceedingMaxMapLayers_ReturnsBadRequestWithoutEnqueueing()
    {
        var channel = Channel.CreateUnbounded<PrintJob>();
        var progressStore = Substitute.For<IUniversalProgressStore>();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(channel)
            .AddSingleton(progressStore)
            .AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions
            {
                Query = new QueryLimits { MaxMapLayersPerRequest = 2 }
            }))
            .BuildServiceProvider();

        var webMap = new WebMapDefinition
        {
            MapOptions = new WebMapExtent
            {
                Extent = new WebMapBbox { Xmin = 0, Ymin = 0, Xmax = 10, Ymax = 10 }
            },
            ExportOptions = new WebMapExportOptions { OutputSize = [256, 256] },
            OperationalLayers =
            [
                new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer/0" },
                new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer/0" },
                new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer/0" }
            ]
        };
        var webMapJson = JsonSerializer.Serialize(webMap, PrintingToolsJsonContext.Default.WebMapDefinition);

        var context = new DefaultHttpContext { RequestServices = services };
        context.Items[PrintingToolsEndpoints.SoapParametersItemKey] = new Dictionary<string, string>
        {
            ["Web_Map_as_JSON"] = webMapJson,
            ["Format"] = "PNG32",
            ["Layout_Template"] = "MAP_ONLY"
        };
        context.Response.Body = new MemoryStream();

        var handleSubmitJob = typeof(PrintingToolsEndpoints)
            .GetMethod("HandleSubmitJob", BindingFlags.Static | BindingFlags.NonPublic)!;
        var result = await (Task<IResult>)handleSubmitJob.Invoke(null, [context, CancellationToken.None])!;

        await result.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        channel.Reader.TryRead(out _).Should().BeFalse("rejected print requests must never enter the background queue");
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task Execute_ServiceLevelOperationalLayerExpandingPastLimit_ThrowsPrintLayerLimitExceeded()
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc", Name = "svc" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res", Name = "res" },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            StorageBindingIds = ["binding"],
            PrimaryStorageBindingId = "binding",
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var publications = Enumerable.Range(0, 3)
            .Select(index => new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata { Id = $"pub-{index}", Name = $"pub-{index}" },
                ServiceId = "svc",
                ResourceId = "res",
                StorageBindingId = "binding",
                LayerIndex = index,
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
            })
            .ToArray();
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Revision = 1,
            Services = [service],
            Resources = [resource],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding", Name = "binding" },
                    ResourceId = "res",
                    StorageLayerId = 7,
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
                }
            ],
            Publications = publications
        }, "print-limit-test", DateTimeOffset.UnixEpoch);

        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceV2Async("svc", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service));
        var graph = Substitute.For<IMetadataV2GraphProvider>();
        graph.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var reader = Substitute.For<IFeatureReader>();
        var styles = Substitute.For<ILayerStyleCatalog>();

        await using var authorizationServices = new ServiceCollection()
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()))
            .AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions
            {
                Query = new QueryLimits { MaxMapLayersPerRequest = 2 }
            }))
            .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
            .BuildServiceProvider();

        var webMap = new WebMapDefinition
        {
            MapOptions = new WebMapExtent
            {
                Extent = new WebMapBbox { Xmin = 0, Ymin = 0, Xmax = 10, Ymax = 10 }
            },
            ExportOptions = new WebMapExportOptions { OutputSize = [256, 256] },
            // Single service-level URL expands to 3 default-visible layers, exceeding limit 2.
            OperationalLayers = [new WebMapOperationalLayer { Url = "/rest/services/svc/MapServer" }]
        };

        var act = () => PrintingToolsRequestHandlers.ExecuteAsync(
            webMap,
            "PNG32",
            "MAP_ONLY",
            96,
            validator,
            graph,
            reader,
            styles,
            NullLogger.Instance,
            CancellationToken.None,
            callerPrincipal: new ClaimsPrincipal(new ClaimsIdentity()),
            authorizationServices: authorizationServices);

        await act.Should().ThrowAsync<PrintLayerLimitExceededException>();
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    [Protocol(TestProtocols.PrintingTools)]
    public async Task BackgroundWorker_StalledJobExceedingPerJobTimeout_FailsWithTimeoutAndProcessesNextJob()
    {
        var channel = Channel.CreateUnbounded<PrintJob>();
        var progressById = new ConcurrentDictionary<string, IOperationProgress>(StringComparer.Ordinal);
        var job1Failed = new TaskCompletionSource<PrintProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job2Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var progressStore = Substitute.For<IUniversalProgressStore>();
        progressStore.GetProgressAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(progressById.TryGetValue(call.Arg<string>(), out var existing) ? existing : null));
        progressStore.SetProgressAsync(Arg.Any<string>(), Arg.Any<IOperationProgress>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var id = call.Arg<string>();
                var value = call.Arg<IOperationProgress>();
                progressById[id] = value;
                if (id == "job-timeout" && value is PrintProgress { Status: OperationStatus.Failed } failed)
                {
                    job1Failed.TrySetResult(failed);
                }

                return Task.CompletedTask;
            });

        var graph = new BlockingFirstGraphProvider(job2Started);

        await using var services = new ServiceCollection()
            .AddSingleton(progressStore)
            .AddSingleton<IMetadataV2GraphProvider>(graph)
            .AddSingleton(Substitute.For<IResourceValidator>())
            .AddSingleton(Substitute.For<IFeatureReader>())
            .AddSingleton(Substitute.For<ILayerStyleCatalog>())
            .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
            .AddSingleton(Substitute.For<ITemporaryFileService>())
            .BuildServiceProvider();

        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "test"));
        var security = JobSecurityContextCapture.Capture(principal, new RbacOptions());
        var job1 = new PrintJob("job-timeout", new WebMapDefinition(), "PNG32", "MAP_ONLY", 96, 1, security);
        var job2 = new PrintJob("job-after", new WebMapDefinition(), "PNG32", "MAP_ONLY", 96, 1, security);

        progressById[job1.JobId] = PrintProgress.CreateInitial(job1.JobId, job1.Format, job1.TemplateName, job1.TotalElements);
        progressById[job2.JobId] = PrintProgress.CreateInitial(job2.JobId, job2.Format, job2.TemplateName, job2.TotalElements);

        await channel.Writer.WriteAsync(job1);
        await channel.Writer.WriteAsync(job2);
        channel.Writer.Complete();

        var limits = Options.Create(new LimitsOptions
        {
            Connections = new ConnectionLimits { RequestTimeout = TimeSpan.FromMilliseconds(100) }
        });

        using var worker = new PrintingToolsBackgroundService(
            channel,
            services.GetRequiredService<IServiceScopeFactory>(),
            new PrintJobCancellationTokens(),
            NullLogger<PrintingToolsBackgroundService>.Instance,
            limitsOptions: limits);

        await worker.StartAsync(CancellationToken.None);
        try
        {
            var timedOutProgress = await job1Failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            timedOutProgress.Status.Should().Be(OperationStatus.Failed);
            timedOutProgress.ErrorMessage.Should().Contain("timed out");

            var secondJobRan = await job2Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            secondJobRan.Should().BeTrue("a timed-out print job must not wedge the sequential background worker");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private sealed class BlockingFirstGraphProvider(TaskCompletionSource<bool> secondJobStarted) : IMetadataV2GraphProvider
    {
        private int _callCount;

        public async ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _callCount) == 1)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            secondJobStarted.TrySetResult(true);
            return new MetadataV2GraphSnapshot(new MetadataV2Graph(), "print-timeout-test", DateTimeOffset.UnixEpoch);
        }

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);
    }
}
