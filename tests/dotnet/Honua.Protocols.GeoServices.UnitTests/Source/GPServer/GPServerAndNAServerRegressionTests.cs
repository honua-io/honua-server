// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Protocols.GeoServices.GPServer.Models;
using Honua.Protocols.GeoServices.Soap;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GPServer;

[Protocol(TestProtocols.GPServer)]
public sealed class GPServerAndNAServerRegressionTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    public void ResolveTaskDefinition_MatchesPublishedGPServerTaskName()
    {
        var packProcess = new ProcessDefinition
        {
            ProcessId = "honua.gpu.raster_ops",
            GPServerTaskName = "GpuRasterOps",
            Title = "GPU Raster Ops",
            Description = "Runs GPU raster ops.",
            Category = "imagery",
            Parameters = [],
            OutputArtifactKinds = [ArtifactKind.Raster],
            ExecutionKind = ProcessExecutionKind.Job,
            SupportedExecutionModes = ProcessExecutionModes.Async,
            SupportedEntryPoints = ProcessEntryPoints.Job | ProcessEntryPoints.Protocol,
        };
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.ListProcesses().Returns([packProcess]);
        catalog.GetProcess(Arg.Any<string>()).Returns(call =>
            string.Equals(call.Arg<string>(), packProcess.ProcessId, StringComparison.OrdinalIgnoreCase)
                ? packProcess
                : null);

        GPServerEndpoints.ResolveTaskDefinition(catalog, "GpuRasterOps").Should().BeSameAs(packProcess);
        GPServerEndpoints.ResolveTaskDefinition(catalog, "gpurasterops").Should().BeSameAs(packProcess);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void ResolveTaskDefinition_ExactProcessIdShadowsMatchingTaskName()
    {
        var packProcess = CreatePackProcess("honua.gpu.alpha", "ShadowName", ProcessEntryPoints.Job);
        var shadowProcess = CreatePackProcess("ShadowName", null, ProcessEntryPoints.Job);
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.ListProcesses().Returns([packProcess, shadowProcess]);
        catalog.GetProcess(Arg.Any<string>()).Returns(call =>
            string.Equals(call.Arg<string>(), shadowProcess.ProcessId, StringComparison.OrdinalIgnoreCase)
                ? shadowProcess
                : null);

        GPServerEndpoints.ResolveTaskDefinition(catalog, "ShadowName").Should().BeSameAs(shadowProcess);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void ResolveTaskDefinition_IgnoresNonJobCallableTaskName()
    {
        var workflowOnly = CreatePackProcess("honua.gpu.workflow", "WorkflowOnlyTask", ProcessEntryPoints.Workflow);
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.ListProcesses().Returns([workflowOnly]);
        catalog.GetProcess(Arg.Any<string>()).Returns((ProcessDefinition?)null);

        GPServerEndpoints.ResolveTaskDefinition(catalog, "WorkflowOnlyTask").Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public async Task ValidateServiceAsync_WhenNAServerRequired_EnforcesNAServerProtocol()
    {
        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceV2Async("net", "NAServer", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.NotFound<MetadataV2Service>("NAServer disabled"));
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        var services = new ServiceCollection()
            .AddSingleton(validator)
            .AddSingleton(graphProvider)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };

        var previous = GPServerEndpoints.SetRequiredProtocol(context, "NAServer");
        try
        {
            var result = await GPServerEndpoints.ValidateServiceAsync(context, "net", NullLogger.Instance, CancellationToken.None);
            result.IsValid.Should().BeFalse();
        }
        finally
        {
            GPServerEndpoints.SetRequiredProtocol(context, previous);
        }

        GPServerEndpoints.ResolveRequiredProtocol(context).Should().Be("GPServer");
        await validator.Received(1).ValidateServiceV2Async("net", "NAServer", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task ValidateServiceAsync_WhenNAServerRequiredAndVirtualRoutingUnshadowed_Succeeds()
    {
        var emptyGraph = new TestMetadataV2GraphBuilder().Build();
        var snapshot = new MetadataV2GraphSnapshot(emptyGraph, "test", DateTimeOffset.UtcNow);
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        var validator = Substitute.For<IResourceValidator>();
        var services = new ServiceCollection()
            .AddSingleton(validator)
            .AddSingleton(graphProvider)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.RouteValues["serviceId"] = "Routing";

        var previous = GPServerEndpoints.SetRequiredProtocol(context, "NAServer");
        try
        {
            var result = await GPServerEndpoints.ValidateServiceAsync(context, "Routing", NullLogger.Instance, CancellationToken.None);
            result.IsValid.Should().BeTrue();
        }
        finally
        {
            GPServerEndpoints.SetRequiredProtocol(context, previous);
        }

        await validator.DidNotReceiveWithAnyArgs().ValidateServiceV2Async(default!, default!, default);
    }

    [UnitTheory]
    [InlineData("int", "esriFieldTypeInteger", "not-an-int")]
    [InlineData("double", "esriFieldTypeDouble", "not-a-double")]
    [InlineData("dateTime", "esriFieldTypeDate", "not-a-date")]
    [Operation(Operations.ErrorHandling)]
    public void ReadSubmission_MalformedRecordSetAttribute_ThrowsValidationException(
        string schemaType,
        string fieldType,
        string rawValue)
    {
        var xml = XElement.Parse($"""
            <tns:SubmitJob xmlns:tns="{GeoServicesSoapNamespaces.Current}" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <ToolName>Inspect</ToolName>
              <Values>
                <GPValue xsi:type="tns:GPRecordSet">
                  <RecordSet>
                    <Fields>
                      <FieldArray>
                        <Field><Name>Val</Name><Type>{fieldType}</Type></Field>
                      </FieldArray>
                    </Fields>
                    <Records>
                      <Record>
                        <Values>
                          <Value xsi:type="xsd:{schemaType}">{rawValue}</Value>
                        </Values>
                      </Record>
                    </Records>
                  </RecordSet>
                </GPValue>
              </Values>
            </tns:SubmitJob>
            """);
        var task = new GPTaskInfoResponse
        {
            Name = "Inspect",
            Parameters = [new GPParameterInfo { Name = "records", DataType = "GPRecordSet", Direction = "esriGPParameterDirectionInput" }],
        };

        var act = () => GPServerSoapExecution.ReadSubmission(xml, task);

        act.Should().Throw<GeoprocessingValidationException>();
    }

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public Task TryReadRequestParametersAsync_MalformedForm_ReturnsBadRequest()
        => AssertFormReadFailureAsync(
            new InvalidDataException("Unexpected end of stream."),
            StatusCodes.Status400BadRequest);

    [UnitTest]
    [Operation(Operations.ErrorHandling)]
    public Task TryReadRequestParametersAsync_OversizedForm_ReturnsPayloadTooLarge()
        => AssertFormReadFailureAsync(
            new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge),
            StatusCodes.Status413PayloadTooLarge);

    private static async Task AssertFormReadFailureAsync(Exception failure, int expectedStatus)
    {
        var formFeature = Substitute.For<Microsoft.AspNetCore.Http.Features.IFormFeature>();
        formFeature.HasFormContentType.Returns(true);
        formFeature.ReadFormAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IFormCollection>(failure));
        var context = new DefaultHttpContext();
        context.Features.Set(formFeature);

        var (parameters, error) = await GPServerParameterTranslation.TryReadRequestParametersAsync(context, CancellationToken.None);

        parameters.Should().BeNull();
        (error as IStatusCodeHttpResult)?.StatusCode.Should().Be(expectedStatus);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task PackReleaseProcessCatalog_AsyncStore_DoesNotQueryPerLookupWithinCacheTtl()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<GpProcessBinding>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Substitute.For<IGpProcessReleaseStore>();
        store.ListBindingsAsync(Arg.Any<CancellationToken>()).Returns(pending.Task);
        var gpuOpts = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        gpuOpts.CurrentValue.Returns(new GpuPacksOptions { Enabled = true });
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(FeatureCatalog.GpuGeoprocessingKey).Returns(
            new LicenseEntitlementDecision(
                FeatureCatalog.GpuGeoprocessingKey,
                true,
                HonuaEdition.Pro,
                LicenseValidationState.Valid,
                HonuaEdition.Pro,
                string.Empty));
        var catalog = new PackReleaseProcessCatalog(store, gpuOpts, license);

        // Multiple synchronous lookups before refresh completes must share a single in-flight refresh.
        catalog.ListProcesses().Should().BeEmpty();
        catalog.ListProcesses().Should().BeEmpty();
        catalog.GetProcess("any").Should().BeNull();

        await Task.Delay(50);
        store.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(IGpProcessReleaseStore.ListBindingsAsync))
            .Should().BeLessThanOrEqualTo(1);

        pending.TrySetResult([]);
        await catalog.RefreshAsync(CancellationToken.None);
        store.ClearReceivedCalls();

        // Within CacheTtl after refresh, lookups must not touch the store at all.
        catalog.ListProcesses().Should().BeEmpty();
        catalog.GetProcess("any").Should().BeNull();
        await store.DidNotReceiveWithAnyArgs().ListBindingsAsync(default);
    }

    private static ProcessDefinition CreatePackProcess(string processId, string? taskName, ProcessEntryPoints entryPoints)
        => new()
        {
            ProcessId = processId,
            GPServerTaskName = taskName,
            Title = processId,
            Description = "test process",
            Category = "test",
            Parameters = [],
            OutputArtifactKinds = [ArtifactKind.Raster],
            ExecutionKind = ProcessExecutionKind.Job,
            SupportedExecutionModes = ProcessExecutionModes.Async,
            SupportedEntryPoints = entryPoints,
        };
}
