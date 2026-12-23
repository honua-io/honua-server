// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class RemoteSourceIncompleteReadTests
{
    private const string ServiceUrl = "https://8.8.8.8/rest/services/stations/FeatureServer";

    private const string WfsPage = """
        {"type":"FeatureCollection","numberMatched":9,"features":[
          {"type":"Feature","id":1,"geometry":{"type":"Point","coordinates":[1,1]},"properties":{"gid":1}}]}
        """;

    private const string OgcPage = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","id":1,"geometry":{"type":"Point","coordinates":[1,1]},"properties":{"gid":1}}],
         "links":[{"rel":"next","href":"https://8.8.8.8/next"}]}
        """;

    private const string FeatureServerPage = """
        {"exceededTransferLimit":true,"features":[{"geometry":{"x":1,"y":1},"attributes":{"OBJECTID":1}}]}
        """;

    [UnitTheory]
    [InlineData("source.wfs", "typeName", WfsPage)]
    [InlineData("source.ogc-features", "collectionId", OgcPage)]
    [InlineData(RemoteSourceExecutor.FeatureServiceSourceId, RemoteSourceExecutor.FeatureServiceLayerInput, FeatureServerPage)]
    public async Task RemoteSource_MoreFeaturesThanMaxPagesAllows_IsTerminalAndNamesTheLimit(
        string processId, string layerInput, string page)
    {
        var result = await ReadAsync(processId, page, (layerInput, "0"), ("pageSize", "1"), ("maxPages", "1"));

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("maxPages=1");
        result.IsRetryable.Should().BeFalse("the same limit is reached on every attempt");
    }

    [UnitTheory]
    [InlineData("source.wfs", "typeName", WfsPage)]
    [InlineData("source.ogc-features", "collectionId", OgcPage)]
    public async Task RemoteSource_ServiceThatRepeatsAPage_IsTerminalAndSaysSo(
        string processId, string layerInput, string page)
    {
        var result = await ReadAsync(processId, page, (layerInput, "0"), ("pageSize", "1"));

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("repeated the first feature");
        result.IsRetryable.Should().BeFalse("a service that ignores paging does so on every attempt");
    }

    [UnitTest]
    public async Task RemoteSource_NextPageOnAnotherOrigin_IsTerminalAndSaysHowToFixIt()
    {
        var result = await ReadAsync(
            "source.ogc-features", OgcPage.Replace("https://8.8.8.8/next", "http://8.8.8.8/next", StringComparison.Ordinal), ("collectionId", "0"));

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("Set serviceUrl to the origin the service links to");
        result.IsRetryable.Should().BeFalse("the service links to the same origin on every attempt");
    }

    [UnitTest]
    public async Task RemoteSource_ServiceUnavailable_StaysRetryable()
    {
        var result = await ReadAsync("source.wfs", page: null, ("typeName", "0"));

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeTrue();
    }

    private static async Task<JobExecutionResult> ReadAsync(
        string processId, string? page, params (string Name, string Value)[] inputs)
    {
        using var client = new HttpClient(new SamePageHandler(page));
        var services = new ServiceCollection();
        services.AddSingleton<IDagFeatureSource>(new WfsDagSource(client, NullLogger<WfsDagSource>.Instance));
        services.AddSingleton<IDagFeatureSource>(new OgcFeaturesDagSource(client, NullLogger<OgcFeaturesDagSource>.Instance));
        services.AddSingleton<IDagFeatureSource>(new GeoServicesFeatureServerDagSource(
            new GeoServicesRestClient(client, NullLogger<GeoServicesRestClient>.Instance),
            NullLogger<GeoServicesFeatureServerDagSource>.Instance));
        using var provider = services.BuildServiceProvider();
        var options = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        options.CurrentValue.Returns(new GeoprocessingExecutorOptions { MaxArtifactBytes = 1024 * 1024 });
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = processId,
            ["protocolProcessId"] = processId,
            [$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.serviceUrl"] = ServiceUrl,
        };
        foreach (var (name, value) in inputs)
        {
            parameters[$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.{name}"] = value;
        }

        var executor = RemoteSourceExecutor.ForProcess(processId, provider.GetRequiredService<IServiceScopeFactory>(),
            options, NullLogger<RemoteSourceExecutor>.Instance);
        return await executor.ExecuteAsync(RunningJob(parameters), Substitute.For<IJobExecutionContext>(), CancellationToken.None);
    }

    private static ExecutionJobRecord RunningJob(Dictionary<string, string> parameters)
        => new()
        {
            OperationId = "incomplete-read",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = parameters,
            },
        };

    private sealed class SamePageHandler(string? page) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(page is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(page, Encoding.UTF8, "application/json"),
                });
    }
}
