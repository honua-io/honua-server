// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Protocols.Ogc.Api.Processes;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Processes;

public sealed class OgcProcessesProbeRegressionTests
{
    [UnitTest]
    public async Task BuildRawResultsResponseAsync_OutputNameWithCrlf_RejectsHeaderInjection()
    {
        var response = await RenderMultipartAsync("out>\r\nX-Injected: evil\r\n<ignored", "second");

        response.Status.Should().Be(StatusCodes.Status500InternalServerError);
        response.Body.Should().NotContain("X-Injected: evil");
    }

    [UnitTest]
    public void TryDecodeDataUri_EmptyMediaType_DecodesAsTextPlain()
    {
        var ok = ProcessEndpoints.TryDecodeDataUri(
            "data:,hello",
            64,
            out var payload,
            out var mediaType,
            out var error);

        ok.Should().BeTrue(error);
        Encoding.UTF8.GetString(payload).Should().Be("hello");
        mediaType.Should().Be("text/plain");
    }

    [UnitTest]
    public void TryDecodeDataUri_MaxLongArtifactBudget_DoesNotOverflowSizeCheck()
    {
        var ok = ProcessEndpoints.TryDecodeDataUri(
            "data:application/octet-stream;base64,AP8=",
            long.MaxValue - 2L,
            out var payload,
            out var mediaType,
            out var error);

        ok.Should().BeTrue(error);
        payload.Should().Equal(0, 255);
        mediaType.Should().Be("application/octet-stream");
    }

    private static async Task<(int Status, string Body)> RenderMultipartAsync(string firstLabel, string secondLabel)
    {
        await using var services = new ServiceCollection()
            .AddLogging()
            .Configure<GeoprocessingExecutorOptions>(static options => options.MaxArtifactBytes = 4096)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        await using var body = new MemoryStream();
        context.Response.Body = body;

        var job = new ExecutionJobRecord
        {
            OperationId = "crlf-probe",
            Status = ExecutionJobStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "transform.attribute-rename"
            }
        };
        var package = AnalysisResultPackage.CreateCompleted(
            "crlf-probe:v1",
            new ResultSummary { Title = "crlf output" },
            [
                new ArtifactRef { ArtifactId = "a1", Kind = ArtifactKind.Scalar, Label = firstLabel, Uri = "data:text/plain,one" },
                new ArtifactRef { ArtifactId = "a2", Kind = ArtifactKind.Scalar, Label = secondLabel, Uri = "data:text/plain,two" }
            ],
            [],
            new ProvenanceRecord { Sources = [], ProcessDefinitions = ["transform.attribute-rename"], ExecutedAt = DateTimeOffset.UtcNow });

        var result = await JobEndpoints.BuildRawResultsResponseAsync(job, context, package);
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }
}
