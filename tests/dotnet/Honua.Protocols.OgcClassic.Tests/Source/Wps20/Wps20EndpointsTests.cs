// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Geoprocessing;
using NSubstitute;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wps20;

[Collection("Database")]
[Protocol(TestProtocols.Wps202)]
public sealed class Wps20EndpointsTests : IClassFixture<Wps20EndpointsTests.Fixture>,
    IClassFixture<Wps20EndpointsTests.CanonicalRejectionHost>,
    IClassFixture<Wps20EndpointsTests.InvalidContractHost>
{
    private readonly WebAppFixture _fixture;
    private readonly WebAppFixture _conformanceFixture;
    private readonly CanonicalRejectionHost _canonicalRejectionHost;
    private readonly InvalidContractHost _invalidContractHost;

    public Wps20EndpointsTests(
        Fixture fixture,
        CanonicalRejectionHost canonicalRejectionHost,
        InvalidContractHost invalidContractHost)
    {
        _fixture = fixture.Default;
        _conformanceFixture = fixture.Conformance;
        _canonicalRejectionHost = canonicalRejectionHost;
        _invalidContractHost = invalidContractHost;
    }

    // Shares the default and echo-enabled applications while keeping service overrides
    // and configuration changes isolated from the sequential shared cases.
    public sealed class Fixture : IAsyncLifetime
    {
        public WebAppFixture Default { get; } = new();

        public WebAppFixture Conformance { get; } = CreateConformanceFixture();

        public async Task InitializeAsync()
        {
            await Default.InitializeAsync();
            await Conformance.InitializeAsync();
        }

        public async Task DisposeAsync()
        {
            try
            {
                await Conformance.DisposeAsync();
            }
            finally
            {
                await Default.DisposeAsync();
            }
        }
    }

    // Starts its application on first use, so a host whose cases are not selected never boots.
    public abstract class LazyApplicationHost(WebAppFixture fixture) : IAsyncLifetime
    {
        private Task? _initialized;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task<HttpClient> CreateClientAsync()
        {
            await (_initialized ??= fixture.InitializeAsync());
            return fixture.CreateClient();
        }

        public Task DisposeAsync() => _initialized is null ? Task.CompletedTask : fixture.DisposeAsync();
    }

    public sealed class CanonicalRejectionHost : LazyApplicationHost
    {
        public CanonicalRejectionHost()
            : this(Substitute.For<IGeoprocessingJobService>())
        {
        }

        private CanonicalRejectionHost(IGeoprocessingJobService jobs)
            : base(CreateFixture(jobs)) => Jobs = jobs;

        internal IGeoprocessingJobService Jobs { get; }

        private static WebAppFixture CreateFixture(IGeoprocessingJobService jobs)
        {
            var catalog = Substitute.For<IProcessCatalog>();
            catalog.GetProcess("canonical.test").Returns(new ProcessDefinition
            {
                ProcessId = "canonical.test",
                Title = "Canonical",
                Description = "Test process.",
                Category = "test",
                ExecutionKind = ProcessExecutionKind.Job,
                SupportedExecutionModes = ProcessExecutionModes.Async | ProcessExecutionModes.Sync,
                SupportedEntryPoints = ProcessEntryPoints.Job,
                Parameters = [],
                OutputArtifactKinds = []
            });
            return new WebAppFixture().ReplaceService(catalog).ReplaceService(jobs);
        }
    }

    public sealed class InvalidContractHost()
        : LazyApplicationHost(CreateConformanceFixture(allowedHosts: ["does-not-resolve.invalid"]));

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetCapabilities")]
    public async Task GetCapabilities_AdvertisesAsyncExecutionForCanonicalProcesses()
    {
        var response = await _fixture.Client.GetAsync("/wps?service=WPS&request=GetCapabilities&version=2.0.0");
        var xml = await response.Content.ReadAsStringAsync();
        var document = XDocument.Parse(xml);
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        XNamespace ows = "http://www.opengis.net/ows/2.0";
        var canonicalProcess = document
            .Descendants(wps + "ProcessSummary")
            .Single(summary => summary.Element(ows + "Identifier")?.Value == "geometry.buffer");
        var advertisedProcessIds = document
            .Descendants(wps + "ProcessSummary")
            .Select(summary => summary.Element(ows + "Identifier")?.Value)
            .ToArray();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        xml.Should().Contain("<wps:Capabilities");
        canonicalProcess.Attribute("jobControlOptions")?.Value.Should().Be("async-execute");
        xml.Should().Contain("processVersion=\"1.0.0\"");
        advertisedProcessIds.Should().NotContain("source.geojson");
        advertisedProcessIds.Should().NotContain("analytics.cluster");
        var krigingProcess = document
            .Descendants(wps + "ProcessSummary")
            .Single(summary => summary.Element(ows + "Identifier")?.Value == "raster.interpolate-kriging");
        krigingProcess.Attribute("jobControlOptions")?.Value.Should().Be("async-execute");
        xml.Should().NotContain("Operation name=\"Dismiss\"").And.NotContain("jobControlOptions=\"sync-execute\"");
    }

    [IntegrationTest]
    [Operation(Operations.ProcessDiscovery)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetCapabilities")]
    [InterfaceOperation(TestProtocols.Wps202, "DescribeProcess")]
    public async Task Discovery_RequiresExplicitJobEntryPoint()
    {
        var undeclared = new ProcessDefinition
        {
            ProcessId = "test.undeclared",
            Title = "Undeclared",
            Description = "An asynchronous job without a declared entry point.",
            Category = "test",
            ExecutionKind = ProcessExecutionKind.Job,
            SupportedExecutionModes = ProcessExecutionModes.Async,
            Parameters = [],
            OutputArtifactKinds = []
        };
        var declared = undeclared with
        {
            ProcessId = "test.declared",
            SupportedEntryPoints = ProcessEntryPoints.Job
        };
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.ListProcesses().Returns(new[] { undeclared, declared });
        catalog.GetProcess(undeclared.ProcessId).Returns(undeclared);
        catalog.GetProcess(declared.ProcessId).Returns(declared);
        await using var fixture = new WebAppFixture().ReplaceService(catalog);
        await fixture.InitializeAsync();

        using var capabilities = await fixture.Client.GetAsync("/wps?service=WPS&request=GetCapabilities&version=2.0.0");
        var xml = await capabilities.Content.ReadAsStringAsync();
        capabilities.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        XNamespace ows = "http://www.opengis.net/ows/2.0";
        XDocument.Parse(xml).Descendants(wps + "ProcessSummary")
            .Select(summary => summary.Element(ows + "Identifier")?.Value)
            .Should().Equal(declared.ProcessId);

        using var excluded = await fixture.Client.GetAsync($"/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier={undeclared.ProcessId}");
        excluded.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await excluded.Content.ReadAsStringAsync()).Should().Contain("NoSuchProcess");
        using var included = await fixture.Client.GetAsync($"/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier={declared.ProcessId}");
        included.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.ProcessDiscovery)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "DescribeProcess")]
    public async Task DescribeProcess_NonJobProcess_ReturnsNoSuchProcess()
    {
        var response = await _fixture.Client.GetAsync(
            "/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier=source.geojson");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, xml);
        xml.Should().Contain("NoSuchProcess");
    }

    [IntegrationTest]
    [Operation(Operations.ProcessDiscovery)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "DescribeProcess")]
    public async Task DescribeProcess_Kvp_ReturnsNamespaceCorrectDescription()
    {
        var response = await _fixture.Client.GetAsync("/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier=geometry.buffer");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        xml.Should().Contain($"xmlns:wps=\"http://www.opengis.net/wps/2.0\"");
        xml.Should().Contain("<ows:Identifier>geometry.buffer</ows:Identifier>");
        xml.Should().Contain("<ows:Identifier>featureLayer1</ows:Identifier>");
        xml.Should().Contain("<LiteralDataDomain").And.NotContain("<wps:LiteralDataDomain");
        xml.Should().Contain("<wps:ProcessOffering processVersion=\"1.0.0\"");
        xml.Should().Contain("<wps:Process>").And.NotContain("<wps:Process processVersion=");
    }

    [IntegrationTest]
    [Operation(Operations.ProcessDiscovery)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "DescribeProcess")]
    public async Task DescribeProcess_AllCanonicalProcessesDeclareLiteralDataDomains()
    {
        var response = await _fixture.Client.GetAsync(
            "/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier=ALL");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        var document = XDocument.Parse(xml);
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        var processes = document.Descendants(wps + "Process").ToArray();

        processes.Should().NotBeEmpty();
        processes.SelectMany(process => process.Descendants(wps + "LiteralData"))
            .Select(literalData => literalData.Element(XName.Get("LiteralDataDomain")))
            .Should().NotBeEmpty()
            .And.OnlyContain(domain => domain != null);
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "Execute")]
    public async Task Execute_WithoutDurableJobStore_ProjectsCapabilityUnavailableReceiptIntoExceptionReport()
    {
        // The WPS surface must carry the same machine-readable receipt as the
        // other job surfaces on a Redis-less install. OWS constrains the exceptionCode vocabulary
        // (and CITE checks it), so the code stays ServerBusy and the receipt rides additional
        // ows:ExceptionText lines using the stable "key: value" convention.
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.GetProcess("echo").Returns(new ProcessDefinition
        {
            ProcessId = "echo",
            Title = "Echo",
            Description = "Echoes a literal value.",
            Category = "test",
            ExecutionKind = ProcessExecutionKind.Job,
            SupportedExecutionModes = ProcessExecutionModes.Async | ProcessExecutionModes.Sync,
            SupportedEntryPoints = ProcessEntryPoints.Job,
            Parameters = [new ProcessParameterSpec { Name = "value", DisplayName = "Value", Description = "Value to echo.", ValueType = ProcessParameterValueType.Text, Required = true }],
            OutputArtifactKinds = []
        });
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.SubmitJobAsync(Arg.Any<AnalysisPlan>(), Arg.Any<string?>(), Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns<ExecutionJobRecord>(_ => throw new GeoprocessingStoreUnavailableException());

        await using var fixture = new WebAppFixture().ReplaceService(catalog).ReplaceService(jobs);
        await fixture.InitializeAsync();
        const string body = "<wps:Execute service='WPS' version='2.0.0' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>echo</ows:Identifier><wps:Input id='value'><wps:Data><wps:LiteralValue>aloha</wps:LiteralValue></wps:Data></wps:Input></wps:Execute>";

        using var content = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wps", content);
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, xml);

        XNamespace ows = "http://www.opengis.net/ows/2.0";
        var document = XDocument.Parse(xml);
        var exception = document.Descendants(ows + "Exception").Single();
        exception.Attribute("exceptionCode")?.Value.Should().Be(
            "ServerBusy",
            "the OWS exception-code vocabulary is constrained and CITE checks it");

        var texts = exception.Elements(ows + "ExceptionText").Select(element => element.Value).ToArray();
        texts.Should().Contain($"code: {CapabilityUnavailableCodes.ErrorCode}");
        texts.Should().Contain($"missingDependency: {CapabilityUnavailableCodes.SystemDatabaseDependency}");
        texts.Should().Contain($"capability: {CapabilityUnavailableCodes.DurableJobsCapability}");
        texts.Should().Contain($"remediationRef: {CapabilityUnavailableCodes.SystemDatabaseRemediationRef}");
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "Execute")]
    public async Task Execute_XmlInputId_SubmitsCanonicalPlan()
    {
        AnalysisPlan? submittedPlan = null;
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.GetProcess("echo").Returns(new ProcessDefinition
        {
            ProcessId = "echo",
            Title = "Echo",
            Description = "Echoes a literal value.",
            Category = "test",
            ExecutionKind = ProcessExecutionKind.Job,
            SupportedExecutionModes = ProcessExecutionModes.Async | ProcessExecutionModes.Sync,
            SupportedEntryPoints = ProcessEntryPoints.Job,
            Parameters = [new ProcessParameterSpec { Name = "value", DisplayName = "Value", Description = "Value to echo.", ValueType = ProcessParameterValueType.Text, Required = true }],
            OutputArtifactKinds = []
        });
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.SubmitJobAsync(Arg.Do<AnalysisPlan>(plan => submittedPlan = plan), Arg.Any<string?>(), Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobRecord
            {
                OperationId = "wps-job-1",
                Status = ExecutionJobStatus.Queued,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Spec = new ExecutionJobSpec { TargetKind = default, Backend = "test", Kind = ExecutionJobKind.Geoprocessing, WorkloadName = "echo" }
            });
        await using var fixture = new WebAppFixture().ReplaceService(catalog).ReplaceService(jobs);
        await fixture.InitializeAsync();
        const string body = "<wps:Execute service='WPS' version='2.0.0' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>echo</ows:Identifier><wps:Input id='value'><wps:Data><wps:LiteralValue>aloha</wps:LiteralValue></wps:Data></wps:Input></wps:Execute>";

        using var content = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wps", content);
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Created, xml);
        submittedPlan.Should().NotBeNull();
        submittedPlan!.Steps.Single().Inputs["value"].Should().Be("aloha");
    }

    [IntegrationTheory]
    [InlineData("OTHER", "2.0.0", "service")]
    [InlineData("WPS", "1.0.0", "version")]
    [Operation(Operations.ContractTesting)]
    [Endpoint("GET /wps")]
    public async Task Kvp_WrongServiceOrVersion_ReturnsProtocolException(string service, string version, string locator)
    {
        var response = await _fixture.Client.GetAsync($"/wps?service={service}&request=GetCapabilities&version={version}");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, xml);
        xml.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        xml.Should().Contain($"locator=\"{locator}\"");
    }

    [IntegrationTheory]
    [InlineData("OTHER", "2.0.0", "service")]
    [InlineData("WPS", "2.0.2", "version")]
    [Operation(Operations.ContractTesting)]
    [Endpoint("POST /wps")]
    public async Task Xml_WrongServiceOrVersion_ReturnsProtocolException(string service, string version, string locator)
    {
        var body = $"<wps:GetCapabilities service='{service}' version='{version}' xmlns:wps='http://www.opengis.net/wps/2.0'/>";
        using var content = new StringContent(body, Encoding.UTF8, "application/xml");

        using var response = await _fixture.Client.PostAsync("/wps", content);
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, xml);
        xml.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        xml.Should().Contain($"locator=\"{locator}\"");
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    [Endpoint("POST /wps")]
    public async Task GetCapabilities_XmlWithoutVersion_NegotiatesWps200()
    {
        const string body = "<wps:GetCapabilities service='WPS' xmlns:wps='http://www.opengis.net/wps/2.0'/>";
        using var content = new StringContent(body, Encoding.UTF8, "application/xml");

        var response = await _fixture.Client.PostAsync("/wps", content);
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        xml.Should().Contain("<wps:Capabilities").And.Contain("version=\"2.0.0\"");
    }

    [IntegrationTest]
    [Operation(Operations.JobResults)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetResult")]
    public async Task GetResult_MapsAdvertisedResultIdentifierAndLiteralMediaType()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.GetJobResultsAsync("wps-job-result", Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new AnalysisResultPackage
            {
                ResultPackageId = "result-1",
                Status = GeoprocessingWorkflowStatus.Completed,
                Summary = new ResultSummary { Title = "buffer complete" },
                Provenance = null!
            });
        await using var fixture = new WebAppFixture().ReplaceService(jobs);
        await fixture.InitializeAsync();

        var response = await fixture.Client.GetAsync("/wps?service=WPS&request=GetResult&version=2.0.0&jobId=wps-job-result");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        xml.Should().Contain("<ows:Identifier>result</ows:Identifier>");
        xml.Should().Contain("<wps:Data mimeType=\"text/plain\">");
        xml.Should().Contain("<wps:LiteralValue>buffer complete</wps:LiteralValue>");
    }

    [IntegrationTest]
    [Operation(Operations.JobResults)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetResult")]
    public async Task GetResult_ExposesEveryArtifactOutput()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.GetJobResultsAsync("wps-job-artifacts", Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new AnalysisResultPackage
            {
                ResultPackageId = "result-artifacts",
                Status = GeoprocessingWorkflowStatus.Completed,
                Summary = new ResultSummary { Title = "summary must not replace outputs" },
                Artifacts =
                [
                    new ArtifactRef
                    {
                        ArtifactId = "artifact-1",
                        Kind = ArtifactKind.FeatureLayer,
                        Label = "features",
                        Uri = "https://example.test/results/features.geojson",
                        ContentType = "application/geo+json"
                    },
                    new ArtifactRef
                    {
                        ArtifactId = "artifact-2",
                        Kind = ArtifactKind.Scalar,
                        Label = "count",
                        Uri = "data:text/plain;base64,MTI=",
                        ContentType = "text/plain"
                    }
                ],
                Provenance = null!
            });
        await using var fixture = new WebAppFixture().ReplaceService(jobs);
        await fixture.InitializeAsync();

        var response = await fixture.Client.GetAsync("/wps?service=WPS&request=GetResult&version=2.0.0&jobId=wps-job-artifacts");
        var xml = await response.Content.ReadAsStringAsync();
        var document = XDocument.Parse(xml);
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        XNamespace ows = "http://www.opengis.net/ows/2.0";
        var outputs = document.Descendants(wps + "Output").ToArray();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        outputs.Select(output => output.Element(ows + "Identifier")?.Value)
            .Should().Equal("featureLayer1", "scalar1");
        outputs[0].Element(wps + "Reference")!.Attribute(XName.Get("href", "http://www.w3.org/1999/xlink"))!.Value
            .Should().Be("https://example.test/results/features.geojson");
        xml.Should().NotContain("summary must not replace outputs");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetCapabilities")]
    public async Task GetCapabilities_KvpAcceptVersionsNegotiatesWithoutVersion()
    {
        var response = await _fixture.Client.GetAsync("/wps?service=WPS&request=GetCapabilities&acceptVersions=2.0.0");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        xml.Should().Contain("<wps:Capabilities").And.Contain("version=\"2.0.0\"");
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "Execute")]
    public async Task Execute_XmlWithDtd_IsRejectedWithoutEntityExpansion()
    {
        const string body = "<!DOCTYPE x [<!ENTITY xxe SYSTEM 'file:///etc/passwd'>]><wps:Execute xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>&xxe;</ows:Identifier></wps:Execute>";
        using var content = new StringContent(body, Encoding.UTF8, "application/xml");

        var response = await _fixture.Client.PostAsync("/wps", content);
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, xml);
        xml.Should().Contain("ExceptionReport").And.Contain("prohibited constructs");
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    public async Task ReadRequest_XmlWithUndeclaredWpsOperation_ReturnsValidationError()
    {
        const string body = "<wps:DeleteEverything service='WPS' version='2.0.0' xmlns:wps='http://www.opengis.net/wps/2.0'/>";
        using var content = new StringContent(body, Encoding.UTF8, "application/xml");

        using var response = await _fixture.Client.PostAsync("/wps", content);
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, xml);
        xml.Should().Contain("ExceptionReport")
            .And.Contain("The XML request is not valid or contains prohibited constructs.")
            .And.NotContain("DeleteEverything");
    }

    [IntegrationTest]
    [Operation(Operations.JobStatus)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetStatus")]
    public async Task GetStatus_CanonicalRunningJob_ReturnsIdentityAndProgress()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.GetJobAsync("wps-running-job", Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobRecord
            {
                OperationId = "wps-running-job",
                Status = ExecutionJobStatus.Running,
                PercentComplete = 42,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Spec = new ExecutionJobSpec { TargetKind = default, Backend = "test", Kind = ExecutionJobKind.Geoprocessing, WorkloadName = "geometry.buffer" }
            });
        await using var fixture = new WebAppFixture().ReplaceService(jobs);
        await fixture.InitializeAsync();

        var response = await fixture.Client.GetAsync("/wps?service=WPS&request=GetStatus&version=2.0.0&jobId=wps-running-job");
        var xml = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        var document = XDocument.Parse(xml);
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        document.Root!.Name.Should().Be(wps + "StatusInfo");
        document.Root.Element(wps + "JobID")?.Value.Should().Be("wps-running-job");
        document.Root.Element(wps + "Status")?.Value.Should().Be("Running");
        document.Root.Element(wps + "PercentCompleted")?.Value.Should().Be("42");
    }

    [IntegrationTest]
    [Operation(Operations.JobStatus)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetStatus")]
    public async Task GetStatus_UnknownJob_ReturnsOwsExceptionReport()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.GetJobAsync("missing-job", Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ExecutionJobRecord>(new GeoprocessingNotFoundException("Job 'missing-job' not found.")));
        await using var fixture = new WebAppFixture().ReplaceService(jobs);
        await fixture.InitializeAsync();

        var response = await fixture.Client.GetAsync("/wps?service=WPS&request=GetStatus&version=2.0.0&jobId=missing-job");
        var xml = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, xml);
        xml.Should().Contain("exceptionCode=\"NoSuchJob\"");
        xml.Should().Contain("xmlns:ows=\"http://www.opengis.net/ows/2.0\"");
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    [Endpoint("GET /wps")]
    public async Task ConformanceEcho_DefaultOff_IsNotAdvertised()
    {
        var response = await _fixture.Client.GetAsync("/wps?service=WPS&request=GetCapabilities&version=2.0.0");
        var xml = await response.Content.ReadAsStringAsync();

        xml.Should().NotContain("honua.cite.echo");

        var alias = await _fixture.Client.GetAsync("/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier=org.n52.javaps.test.EchoProcess");
        alias.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_DefaultOffAlias_UsesCanonicalAuthorization()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        await using var fixture = new WebAppFixture().ReplaceService(jobs);
        await fixture.InitializeAsync();
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='raw' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>org.n52.javaps.test.EchoProcess</ows:Identifier><wps:Input id='literalInput'><wps:Data><wps:LiteralValue>blocked</wps:LiteralValue></wps:Data></wps:Input></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wps", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await jobs.Received(1).EnsureCallerAuthorizedAsync(
            Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
            Honua.Core.Features.Authorization.Domain.OperatorResourceType.Process,
            Honua.Core.Features.Authorization.Domain.OperatorOperation.Execute,
            Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    public void ConformanceEcho_FlagOutsideTestEnvironment_RemainsDisabled()
    {
        var options = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<Honua.Protocols.Ogc.Classic.Wps20.Wps20Options>>();
        options.CurrentValue.Returns(new Honua.Protocols.Ogc.Classic.Wps20.Wps20Options { EnableConformanceEcho = true });
        var environment = Substitute.For<Microsoft.Extensions.Hosting.IHostEnvironment>();
        environment.EnvironmentName.Returns("Production");
        using var echo = new Honua.Protocols.Ogc.Classic.Wps20.Wps20ConformanceEcho(options, environment);

        echo.Enabled.Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.ProcessDiscovery)]
    [Endpoint("GET /wps")]
    public async Task ConformanceEcho_DescribeAndAll_ExposeEtsDataCategories()
    {
        var response = await _conformanceFixture.Client.GetAsync("/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier=honua.cite.echo");
        var xml = await response.Content.ReadAsStringAsync();
        var all = await _conformanceFixture.Client.GetStringAsync("/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier=ALL");

        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        xml.Should().Contain("jobControlOptions=\"sync-execute async-execute\"");
        xml.Should().Contain("<wps:ProcessOffering processVersion=\"1.0.0\"");
        xml.Should().Contain("<wps:Process>").And.NotContain("<wps:Process processVersion=");
        xml.Should().Contain("<wps:LiteralData>").And.Contain("<LiteralDataDomain default=\"true\">");
        xml.Should().Contain("<ows:AnyValue/>").And.Contain("<ows:DataType ows:reference=");
        xml.Should().NotContain("<wps:LiteralDataDomain");
        xml.Should().Contain("<ows:DataType ows:reference=\"http://www.w3.org/2001/XMLSchema#string\">string</ows:DataType>");
        xml.Should().Contain("<wps:ComplexData>").And.Contain("<wps:BoundingBoxData>");
        all.Should().Contain("honua.cite.echo").And.Contain("geometry.buffer");
    }

    [IntegrationTheory]
    [InlineData("document")]
    [InlineData("raw")]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_SyncLiteral_ReturnsRequestedResponse(string responseForm)
    {
        var body = $"<wps:Execute service='WPS' version='2.0.0' mode='sync' response='{responseForm}' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='literalInput'><wps:Data><wps:LiteralValue>hello_literal</wps:LiteralValue></wps:Data></wps:Input><wps:Output id='literalOutput' transmission='value'/></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await _conformanceFixture.Client.PostAsync("/wps", requestContent);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("hello_literal");
        if (responseForm == "document")
        {
            content.Should().Contain("<wps:Result").And.Contain("<ows:Identifier>literalOutput</ows:Identifier>");
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_SyncComplex_PreservesXmlPayload()
    {
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data><testElement>hello_complex</testElement></wps:Data></wps:Input><wps:Output id='complexOutput' transmission='value'/></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await _conformanceFixture.Client.PostAsync("/wps", requestContent);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<testElement>hello_complex</testElement>");
    }

    [IntegrationTheory]
    [InlineData("crs='urn:ogc:def:crs:OGC:1.3:CRS84'", "2")]
    [InlineData("", "2")]
    [InlineData("", "02")]
    [InlineData("", "+2")]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_Crs84BoundingBox_PreservesAsymmetricAxisOrder(string crsAttribute, string dimensions)
    {
        var box = $"<ows:BoundingBox {crsAttribute} dimensions='{dimensions}'><ows:LowerCorner>-123.5 37.25</ows:LowerCorner><ows:UpperCorner>-121.75 39.5</ows:UpperCorner></ows:BoundingBox>";
        using var body = new StringContent(BoundingBoxExecute(box), Encoding.UTF8, "application/xml");
        using var response = await _conformanceFixture.Client.PostAsync("/wps", body);
        var xml = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        var document = XDocument.Parse(xml);
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        XNamespace ows = "http://www.opengis.net/ows/2.0";
        document.Root!.Name.Should().Be(wps + "Result");
        var output = document.Root.Elements(wps + "Output").Single();
        output.Element(ows + "Identifier")!.Value.Should().Be("boundingBoxOutput");
        var actual = output.Element(wps + "Data")!.Elements().Single();
        actual.Name.Should().Be(ows + "BoundingBox");
        actual.Attribute("crs")!.Value.Should().Be("urn:ogc:def:crs:OGC:1.3:CRS84");
        actual.Element(ows + "LowerCorner")!.Value.Should().Be("-123.5 37.25");
        actual.Element(ows + "UpperCorner")!.Value.Should().Be("-121.75 39.5");
    }

    [IntegrationTheory]
    [InlineData("<ows:BoundingBox crs='urn:unsupported'><ows:LowerCorner>-123 37</ows:LowerCorner><ows:UpperCorner>-121 39</ows:UpperCorner></ows:BoundingBox>")]
    [InlineData("<ows:BoundingBox>unexpected<ows:LowerCorner>-123 37</ows:LowerCorner><ows:UpperCorner>-121 39</ows:UpperCorner></ows:BoundingBox>")]
    [InlineData("<ows:BoundingBox crs='urn:ogc:def:crs:OGC:1.3:CRS84'><ows:LowerCorner>-123 37</ows:LowerCorner></ows:BoundingBox>")]
    [InlineData("<ows:BoundingBox crs='urn:ogc:def:crs:OGC:1.3:CRS84'><ows:LowerCorner>37 -123</ows:LowerCorner><ows:UpperCorner>39 -121</ows:UpperCorner></ows:BoundingBox>")]
    [InlineData("<ows:BoundingBox crs='urn:ogc:def:crs:OGC:1.3:CRS84'><ows:LowerCorner>NaN 37</ows:LowerCorner><ows:UpperCorner>-121 39</ows:UpperCorner></ows:BoundingBox>")]
    [InlineData("<BoundingBox xmlns='urn:lookalike' crs='urn:ogc:def:crs:OGC:1.3:CRS84'><LowerCorner>-123 37</LowerCorner><UpperCorner>-121 39</UpperCorner></BoundingBox>")]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_MalformedBoundingBox_ReturnsOwsException(string box)
    {
        using var body = new StringContent(BoundingBoxExecute(box), Encoding.UTF8, "application/xml");
        using var response = await _conformanceFixture.Client.PostAsync("/wps", body);
        var xml = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, xml);
        XNamespace ows = "http://www.opengis.net/ows/2.0";
        var exception = XDocument.Parse(xml).Descendants(ows + "Exception").Single();
        exception.Attribute("exceptionCode")!.Value.Should().Be("InvalidParameterValue");
        exception.Attribute("locator")!.Value.Should().Be("boundingBoxInput");
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_ComplexBoundingBoxLookalike_RemainsComplex()
    {
        const string box = "<BoundingBox xmlns='urn:lookalike'><LowerCorner>uninterpreted text</LowerCorner></BoundingBox>";
        var request = BoundingBoxExecute(box).Replace("boundingBoxInput", "complexInput", StringComparison.Ordinal)
            .Replace("boundingBoxOutput", "complexOutput", StringComparison.Ordinal);
        using var body = new StringContent(request, Encoding.UTF8, "application/xml");
        using var response = await _conformanceFixture.Client.PostAsync("/wps", body);
        var xml = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        XNamespace lookalike = "urn:lookalike";
        XDocument.Parse(xml).Descendants(lookalike + "LowerCorner").Single().Value.Should().Be("uninterpreted text");
    }

    private static string BoundingBoxExecute(string box) =>
        $"<wps:Execute service='WPS' version='2.0.0' mode='sync' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='boundingBoxInput'><wps:Data>{box}</wps:Data></wps:Input><wps:Output id='boundingBoxOutput' transmission='value'/></wps:Execute>";

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_Ets11Alias_UsesSameInertEchoBehavior()
    {
        var description = await _conformanceFixture.Client.GetStringAsync("/wps?service=WPS&request=DescribeProcess&version=2.0.0&identifier=org.n52.javaps.test.EchoProcess");
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='raw' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>org.n52.javaps.test.EchoProcess</ows:Identifier><wps:Input id='literalInput'><wps:Data><wps:LiteralValue>ets-alias</wps:LiteralValue></wps:Data></wps:Input><wps:Output id='literalOutput' transmission='value'/></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await _conformanceFixture.Client.PostAsync("/wps", requestContent);
        var content = await response.Content.ReadAsStringAsync();

        description.Should().Contain("<ows:Identifier>org.n52.javaps.test.EchoProcess</ows:Identifier>");
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Be("ets-alias");
    }

    [IntegrationTest]
    [Operation(Operations.JobStatus)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_AsyncResultAndReference_AreImmediateAndDereferenceable()
    {
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='async' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='literalInput'><wps:Data><wps:LiteralValue>async-aloha</wps:LiteralValue></wps:Data></wps:Input><wps:Output id='literalOutput' transmission='reference'/></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var execute = await _conformanceFixture.Client.PostAsync("/wps", requestContent);
        var executeXml = await execute.Content.ReadAsStringAsync();
        var jobId = System.Xml.Linq.XDocument.Parse(executeXml).Descendants(System.Xml.Linq.XName.Get("JobID", "http://www.opengis.net/wps/2.0")).Single().Value;
        var status = await _conformanceFixture.Client.GetStringAsync($"/wps?service=WPS&request=GetStatus&version=2.0.0&jobId={jobId}");
        var result = await _conformanceFixture.Client.GetStringAsync($"/wps?service=WPS&request=GetResult&version=2.0.0&jobId={jobId}");
        var resultDocument = System.Xml.Linq.XDocument.Parse(result);
        System.Xml.Linq.XNamespace xlink = "http://www.w3.org/1999/xlink";
        var href = resultDocument.Descendants(System.Xml.Linq.XName.Get("Reference", "http://www.opengis.net/wps/2.0")).Single().Attribute(xlink + "href")!.Value;
        var referenced = await _conformanceFixture.Client.GetStringAsync(href);

        status.Should().Contain("<wps:Status>Succeeded</wps:Status>");
        result.Should().Contain("<ows:Identifier>literalOutput</ows:Identifier>");
        referenced.Should().Be("async-aloha");
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_ReferenceToPrivateNetwork_IsRejected()
    {
        await using var fixture = CreateConformanceFixture(allowedHosts: ["localhost"]);
        await fixture.InitializeAsync();
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0' xmlns:xlink='http://www.w3.org/1999/xlink'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='literalInput'><wps:Reference mimeType='text/plain' xlink:href='https://localhost/private'/></wps:Input><wps:Output id='literalOutput' transmission='value'/></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wps", requestContent);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("public HTTPS URL");
    }

    [IntegrationTheory]
    [InlineData("<wps:Output id='literalOutput' transmission='value'/><wps:Output id='literalOutput' transmission='value'/>")]
    [InlineData("<wps:Output id='literalOutput' transmission='invalid'/>")]
    [InlineData("<wps:Output id='complexOutput' transmission='value'/>")]
    [Operation(Operations.ContractTesting)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_InvalidOutputContract_ReturnsOwsException(string outputs)
    {
        var body = $"<wps:Execute service='WPS' version='2.0.0' mode='sync' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='literalInput'><wps:Data><wps:LiteralValue>aloha</wps:LiteralValue></wps:Data></wps:Input>{outputs}</wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await _conformanceFixture.Client.PostAsync("/wps", requestContent);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport").And.Contain("locator=\"output\"");
    }

    [IntegrationTheory]
    [InlineData("invalidOutput", "value", "sync", "document", "output")]
    [InlineData("literalOutput", "invalid", "sync", "document", "output")]
    [InlineData("literalOutput", "value", "auto", "document", "mode")]
    [InlineData("literalOutput", "value", "sync", "invalid", "response")]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_InvalidContract_DoesNotResolveReference(
        string outputId,
        string transmission,
        string mode,
        string responseForm,
        string locator)
    {
        using var client = await _invalidContractHost.CreateClientAsync();
        var body = $"<wps:Execute service='WPS' version='2.0.0' mode='{mode}' response='{responseForm}' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0' xmlns:xlink='http://www.w3.org/1999/xlink'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='literalInput'><wps:Reference mimeType='text/plain' xlink:href='https://does-not-resolve.invalid/value'/></wps:Input><wps:Output id='{outputId}' transmission='{transmission}'/></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await client.PostAsync("/wps", requestContent);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain($"locator=\"{locator}\"");
        content.Should().NotContain("could not be resolved");
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_UnresolvableReference_ReturnsOwsException()
    {
        await using var fixture = CreateConformanceFixture(allowedHosts: ["does-not-resolve.invalid"]);
        await fixture.InitializeAsync();
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0' xmlns:xlink='http://www.w3.org/1999/xlink'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='literalInput'><wps:Reference mimeType='text/plain' xlink:href='https://does-not-resolve.invalid/value'/></wps:Input><wps:Output id='literalOutput' transmission='value'/></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wps", requestContent);
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport").And.Contain("could not be resolved");
    }

    [IntegrationTheory]
    [InlineData("sync", "document", "value")]
    [InlineData("auto", "document", "value")]
    [InlineData("async", "raw", "value")]
    [InlineData("async", "document", "reference")]
    [Operation(Operations.ContractTesting)]
    [Endpoint("POST /wps")]
    public async Task CanonicalExecute_UnsupportedContract_IsRejectedBeforeSubmission(string mode, string responseForm, string transmission)
    {
        using var client = await _canonicalRejectionHost.CreateClientAsync();
        var jobs = _canonicalRejectionHost.Jobs;
        jobs.ClearReceivedCalls();
        var body = $"<wps:Execute service='WPS' version='2.0.0' mode='{mode}' response='{responseForm}' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>canonical.test</ows:Identifier><wps:Output id='result' transmission='{transmission}'/></wps:Execute>";

        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await client.PostAsync("/wps", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await jobs.DidNotReceive().SubmitJobAsync(
            Arg.Any<AnalysisPlan>(),
            Arg.Any<string?>(),
            Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(),
            Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    [Endpoint("GET /wps")]
    [Endpoint("GET /wps/conformance/results/{token}")]
    public async Task ConformanceEcho_ConfiguredPublicBaseUrl_IsUsedForLinks()
    {
        await using var fixture = CreateConformanceFixture(publicBaseUrl: "https://cite.example.test/root");
        await fixture.InitializeAsync();

        var capabilities = await fixture.Client.GetStringAsync("/wps?service=WPS&request=GetCapabilities&version=2.0.0");
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='literalInput'><wps:Data><wps:LiteralValue>aloha</wps:LiteralValue></wps:Data></wps:Input><wps:Output id='literalOutput' transmission='reference'/></wps:Execute>";
        using var requestContent = new StringContent(body, Encoding.UTF8, "application/xml");
        var result = await fixture.Client.PostAsync("/wps", requestContent);
        var resultXml = await result.Content.ReadAsStringAsync();

        capabilities.Should().Contain("https://cite.example.test/root/wps");
        resultXml.Should().Contain("https://cite.example.test/root/wps/conformance/results/");
        capabilities.Should().NotContain("http://localhost/wps");
        const string marker = "/wps/conformance/results/";
        var markerIndex = resultXml.IndexOf(marker, StringComparison.Ordinal);
        markerIndex.Should().BeGreaterThanOrEqualTo(0, resultXml);
        var tokenStart = markerIndex + marker.Length;
        var tokenEnd = resultXml.IndexOfAny(['"', '<', '&'], tokenStart);
        tokenEnd.Should().BeGreaterThan(tokenStart, resultXml);
        var token = resultXml[tokenStart..tokenEnd];
        var reference = await fixture.Client.GetAsync($"/wps/conformance/results/{token}");
        reference.StatusCode.Should().Be(HttpStatusCode.OK);
        (await reference.Content.ReadAsStringAsync()).Should().Be("aloha");
        Honua.Protocols.Ogc.Classic.Wps20.Wps20ConformanceEcho.MaxConcurrentReferenceFetches.Should().Be(4);
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("GET /wps")]
    public async Task ConformanceEcho_NoPublicBaseUrl_EmitsRelativeLinksAndIgnoresHost()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/wps?service=WPS&request=GetCapabilities&version=2.0.0");
        request.Headers.Host = "hostile.example.test";

        var response = await _conformanceFixture.Client.SendAsync(request);
        var capabilities = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, capabilities);
        capabilities.Should().Contain("xlink:href=\"/wps\"");
        capabilities.Should().NotContain("hostile.example.test").And.NotContain("http://localhost/wps");
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    [Endpoint("GET /wps/conformance/results/{token}")]
    public async Task ConformanceEcho_UnlistedMediaType_IsServedAsOctetStreamAttachment()
    {
        const string rawBody = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='raw' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data mimeType='text/html'>&lt;div&gt;sample&lt;/div&gt;</wps:Data></wps:Input><wps:Output id='complexOutput' transmission='value'/></wps:Execute>";
        using var rawContent = new StringContent(rawBody, Encoding.UTF8, "application/xml");
        using var rawResponse = await _conformanceFixture.Client.PostAsync("/wps", rawContent);

        rawResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        rawResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        rawResponse.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        rawResponse.Headers.TryGetValues("X-Content-Type-Options", out var rawNoSniff).Should().BeTrue();
        rawNoSniff.Should().Contain("nosniff");

        const string refBody = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data mimeType='text/html'>&lt;div&gt;sample&lt;/div&gt;</wps:Data></wps:Input><wps:Output id='complexOutput' transmission='reference'/></wps:Execute>";
        using var refContent = new StringContent(refBody, Encoding.UTF8, "application/xml");
        using var refExecResponse = await _conformanceFixture.Client.PostAsync("/wps", refContent);
        var resultXml = await refExecResponse.Content.ReadAsStringAsync();
        refExecResponse.StatusCode.Should().Be(HttpStatusCode.OK, resultXml);
        refExecResponse.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        XNamespace xlink = "http://www.w3.org/1999/xlink";
        var referenceElement = XDocument.Parse(resultXml).Descendants(wps + "Reference").Single();
        referenceElement.Attribute("mimeType")!.Value.Should().Be("application/octet-stream");
        var href = referenceElement.Attribute(xlink + "href")!.Value;

        using var derefResponse = await _conformanceFixture.Client.GetAsync(href);
        derefResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        derefResponse.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
        derefResponse.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        derefResponse.Headers.TryGetValues("X-Content-Type-Options", out var refNoSniff).Should().BeTrue();
        refNoSniff.Should().Contain("nosniff");
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("POST /wps")]
    public async Task ConformanceEcho_AllowedMediaType_IsPreservedWithAttachmentHeaders()
    {
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='sync' response='raw' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data mimeType='application/xml'><sample>ok</sample></wps:Data></wps:Input><wps:Output id='complexOutput' transmission='value'/></wps:Execute>";
        using var content = new StringContent(body, Encoding.UTF8, "application/xml");
        using var response = await _conformanceFixture.Client.PostAsync("/wps", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Headers.TryGetValues("X-Content-Type-Options", out var noSniff).Should().BeTrue();
        noSniff.Should().Contain("nosniff");
    }

    [IntegrationTest]
    [Operation(Operations.JobResults)]
    [Endpoint("GET /wps")]
    [InterfaceOperation(TestProtocols.Wps202, "GetResult")]
    public async Task ConformanceEcho_AsyncDocumentResult_IsServedAsAttachment()
    {
        const string body = "<wps:Execute service='WPS' version='2.0.0' mode='async' response='document' xmlns:wps='http://www.opengis.net/wps/2.0' xmlns:ows='http://www.opengis.net/ows/2.0'><ows:Identifier>honua.cite.echo</ows:Identifier><wps:Input id='complexInput'><wps:Data mimeType='text/xml'><sample>ok</sample></wps:Data></wps:Input><wps:Output id='complexOutput' transmission='value'/></wps:Execute>";
        using var content = new StringContent(body, Encoding.UTF8, "application/xml");
        using var executeResponse = await _conformanceFixture.Client.PostAsync("/wps", content);
        XNamespace wps = "http://www.opengis.net/wps/2.0";
        var statusInfo = XDocument.Parse(await executeResponse.Content.ReadAsStringAsync());
        var jobId = statusInfo.Descendants(wps + "JobID").Single().Value;

        using var response = await _conformanceFixture.Client.GetAsync($"/wps?service=WPS&request=GetResult&version=2.0.0&jobId={jobId}");

        var xml = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, xml);
        XDocument.Parse(xml).Descendants("sample").Single().Value.Should().Be("ok");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
    }

    private static WebAppFixture CreateConformanceFixture(
        string? environment = null,
        string? publicBaseUrl = null,
        params string[] allowedHosts) =>
        new WebAppFixture().ConfigureWebHost(builder =>
        {
            if (environment is not null)
            {
                builder.UseEnvironment(environment);
            }
            builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HONUA_WPS_CITE_ECHO_PROCESS_ENABLED"] = "true",
                ["HONUA_CITE_WPS20_ECHO_PROCESS_ID"] = "honua.cite.echo",
                ["Wps20:ConformanceReferenceAllowedHosts:0"] = allowedHosts.FirstOrDefault() ?? "raw.githubusercontent.com",
                ["Wps20:PublicBaseUrl"] = publicBaseUrl,
                ["PUBLIC_BASE_URL"] = publicBaseUrl
            }));
        });
}
