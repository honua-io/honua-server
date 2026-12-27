// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Geoprocessing;
using Honua.Protocols.Ogc.Classic.Wps20;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wps20;

public sealed class Wps20ExceptionMappingTests
{
    [UnitTest]
    public async Task GetResult_PreconditionFailed_ReturnsResultNotReadyXml()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.GetJobResultsAsync(Arg.Any<string>(), Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns<Task<AnalysisResultPackage>>(_ => throw new GeoprocessingPreconditionFailedException("Job 'job-1' has not reached a terminal state."));

        var context = await DispatchAsync(jobs, "job-1");

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        context.Response.ContentType.Should().Contain("xml");
        var body = await ReadBodyAsync(context);
        body.Should().Contain("exceptionCode=\"ResultNotReady\"");
        body.Should().Contain("job-1");
        body.Should().NotContain("NoApplicableCode");
    }

    [UnitTest]
    public async Task GetResult_Admission_ReturnsServerBusyWithRetryAfter()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.GetJobResultsAsync(Arg.Any<string>(), Arg.Any<System.Security.Claims.ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns<Task<AnalysisResultPackage>>(_ => throw new GeoprocessingAdmissionException(
                ExecutionAdmissionOutcome.Throttled,
                ExecutionAdmissionDimension.Rate,
                "admission.rate",
                "The runtime is busy.",
                retryAfterSeconds: 9));

        var context = await DispatchAsync(jobs, "job-busy");

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers["Honua-Retryable"].ToString().Should().Be("true");
        context.Response.Headers.RetryAfter.ToString().Should().Be("9");
        var body = await ReadBodyAsync(context);
        body.Should().Contain("exceptionCode=\"ServerBusy\"");
        body.Should().NotContain("NoApplicableCode");
        context.Response.ContentType.Should().Contain("xml");
    }

    [UnitTest]
    public async Task Execute_NonJobCallableProcess_ReturnsNoSuchProcess404()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        var catalog = new BuiltInProcessCatalog();

        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/xml";
        var xml = """
            <wps:Execute xmlns:wps="http://www.opengis.net/wps/2.0" xmlns:ows="http://www.opengis.net/ows/2.0"
                         service="WPS" version="2.0.0" response="document" mode="async">
              <ows:Identifier>source.postgis</ows:Identifier>
            </wps:Execute>
            """;
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        context.Response.Body = new MemoryStream();

        var options = Substitute.For<IOptionsMonitor<Wps20Options>>();
        options.CurrentValue.Returns(new Wps20Options());
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(Environments.Production);
        using var echo = new Wps20ConformanceEcho(options, environment);

        var result = await Wps20Endpoint.DispatchAsync(
            context,
            catalog,
            jobs,
            echo,
            NullLogger<Wps20Endpoint.Wps20EndpointLog>.Instance);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        var body = await ReadBodyAsync(context);
        body.Should().Contain("exceptionCode=\"NoSuchProcess\"");
    }

    [UnitTest]
    public async Task PostXml_DeeplyNestedDocument_Returns400()
    {
        var depth = RemoteXmlDocumentParser.DefaultMaxElementDepth + 20;
        var xml = "<wps:Execute xmlns:wps=\"http://www.opengis.net/wps/2.0\" xmlns:ows=\"http://www.opengis.net/ows/2.0\" service=\"WPS\" version=\"2.0.0\" response=\"document\" mode=\"async\">" +
                  "<ows:Identifier>echo</ows:Identifier><wps:Input id=\"a\"><wps:Data>" +
                  string.Concat(Enumerable.Repeat("<x>", depth)) +
                  "v" +
                  string.Concat(Enumerable.Repeat("</x>", depth)) +
                  "</wps:Data></wps:Input></wps:Execute>";

        var context = await DispatchPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task PostXml_ExceedingOneMegabyteBodyLimit_Returns413()
    {
        var padding = new string('a', 1_048_577);
        var xml = $"<wps:GetCapabilities xmlns:wps=\"http://www.opengis.net/wps/2.0\" service=\"WPS\"><!--{padding}--></wps:GetCapabilities>";

        var context = await DispatchPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [UnitTest]
    public async Task PostXml_Utf8BomPayload_ParsesCleanly()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <wps:GetCapabilities xmlns:wps="http://www.opengis.net/wps/2.0" service="WPS"/>
            """;
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(xml)).ToArray();

        var context = await DispatchPostXmlBytesAsync(bytes);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await ReadBodyAsync(context)).Should().Contain("Capabilities");
    }

    [UnitTest]
    public async Task PostXml_Utf16Payload_ParsesCleanly()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <wps:GetCapabilities xmlns:wps="http://www.opengis.net/wps/2.0" service="WPS"/>
            """;
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(xml)).ToArray();

        var context = await DispatchPostXmlBytesAsync(bytes);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await ReadBodyAsync(context)).Should().Contain("Capabilities");
    }

    [UnitTest]
    public async Task PostXml_ExcessiveNamespaceDeclarations_Returns400()
    {
        var nsCount = BoundedDepthXmlReader.DefaultMaxNamespaceDeclarations + 20;
        var declarations = string.Concat(Enumerable.Range(0, nsCount).Select(i => $" xmlns:n{i}=\"urn:test:{i}\""));
        var xml = $"<wps:Execute xmlns:wps=\"http://www.opengis.net/wps/2.0\" xmlns:ows=\"http://www.opengis.net/ows/2.0\"{declarations} service=\"WPS\" version=\"2.0.0\" response=\"document\" mode=\"sync\">" +
                  "<ows:Identifier>echo</ows:Identifier><wps:Input id=\"complexInput\"><wps:Data><a/><b/></wps:Data></wps:Input></wps:Execute>";

        var context = await DispatchPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task PostXml_ManyChildElementsUnderAncestorNamespaces_DoesNotExpandQuadraticNamespaces()
    {
        var declarations = string.Concat(Enumerable.Range(0, 120).Select(i => $" xmlns:n{i}=\"urn:decoy:{i}\""));
        var children = string.Concat(Enumerable.Repeat("<x/>", 2_000));
        var xml = $"<wps:Execute xmlns:wps=\"http://www.opengis.net/wps/2.0\" xmlns:ows=\"http://www.opengis.net/ows/2.0\"{declarations} service=\"WPS\" version=\"2.0.0\" response=\"document\" mode=\"sync\">" +
                  $"<ows:Identifier>source.postgis</ows:Identifier><wps:Input id=\"complexInput\"><wps:Data>{children}</wps:Data></wps:Input></wps:Execute>";

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var context = await DispatchPostXmlAsync(xml);
        watch.Stop();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [UnitTest]
    public async Task WfsPostXml_ExceedingOneMegabyteLimit_Returns413()
    {
        var padding = new string('a', (int)Honua.Protocols.Ogc.Classic.Wfs20.Wfs20DispatcherEndpoint.MaxXmlRequestBodyBytes + 1);
        var xml = $"<wfs:GetCapabilities xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" service=\"WFS\"><!--{padding}--></wfs:GetCapabilities>";

        var context = await DispatchWfsPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
    }

    [UnitTest]
    public async Task WfsPostXml_ExcessiveNamespaceDeclarations_Returns400()
    {
        var nsCount = BoundedDepthXmlReader.DefaultMaxNamespaceDeclarations + 20;
        var declarations = string.Concat(Enumerable.Range(0, nsCount).Select(i => $" xmlns:n{i}=\"urn:test:{i}\""));
        var xml = $"<wfs:GetFeature xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" xmlns:fes=\"http://www.opengis.net/fes/2.0\"{declarations} service=\"WFS\" version=\"2.0.0\">" +
                  "<wfs:Query typeNames=\"test\"><fes:Filter/></wfs:Query></wfs:GetFeature>";

        var context = await DispatchWfsPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task WfsPostXml_AnonymousTransactionOverElementLimit_Returns413NamingTheLimit()
    {
        var elements = string.Concat(Enumerable.Repeat("<x/>", BoundedDepthXmlReader.DefaultMaxElementCount));
        var xml = $"<wfs:Transaction xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" service=\"WFS\" version=\"2.0.0\">{elements}</wfs:Transaction>";

        var context = await DispatchWfsPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        (await reader.ReadToEndAsync()).Should()
            .Contain($"element count exceeds the maximum allowed count of {BoundedDepthXmlReader.DefaultMaxElementCount}");
    }

    [UnitTest]
    public async Task WfsPostXml_ManyTypeNamesInOneQuery_AllocatesInProportionToTheText()
    {
        var declarations = string.Join(' ', Enumerable.Range(0, 200).Select(static index => $"xmlns:p{index}='urn:{index}'"));
        var typeNames = string.Join(' ', Enumerable.Range(0, 10_000).Select(static index => $"p1:t{index}"));
        var xml = $"<UnrecognizedOne {declarations}><Query typeNames='{typeNames}'/></UnrecognizedOne>";
        await DispatchWfsPostXmlAsync(xml);
        var before = GC.GetAllocatedBytesForCurrentThread();

        await DispatchWfsPostXmlAsync(xml);

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeInRange(xml.Length, 30_000_000);
    }

    [UnitTest]
    public void WfsTypeNames_PrefixesOfOneElement_AreReadOnce()
    {
        var attributes = string.Join(' ', Enumerable.Range(0, 1_000).Select(static index => $"a{index}=''"));
        var element = System.Xml.Linq.XElement.Parse($"<Query {attributes} xmlns:p='urn:one'/>");
        var namespaceOfPrefix = Honua.Protocols.Ogc.Classic.Wfs20.WfsTypeNameBinding.InScopeOf(element);
        namespaceOfPrefix("p").Should().Be("urn:one");
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var lookup = 0; lookup < 1_000; lookup++)
        {
            namespaceOfPrefix("p");
        }

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(100_000);
    }

    [UnitTheory]
    [InlineData("<UnknownOp/>", "wfs.unsupported")]
    [InlineData("<wfs:DescribeFeatureType xmlns:wfs=\"http://www.opengis.net/wfs/2.0\"/>", "wfs.describefeaturetype")]
    public async Task WfsPostXml_SetsBoundedTelemetryOperationTag(string xml, string expectedOperation)
    {
        var context = await DispatchWfsPostXmlAsync(xml);

        context.Items[Honua.Infrastructure.Middleware.RequestTelemetryClassifier.OperationItemKey]
            .Should().Be(expectedOperation);
    }

    [UnitTest]
    public async Task WfsPostXml_OversizedUnknownOperationName_MapsTelemetryTagToUnsupported()
    {
        var oversizedOperation = new string('a', 1_000);

        var context = await DispatchWfsPostXmlAsync($"<{oversizedOperation}/>");

        context.Items[Honua.Infrastructure.Middleware.RequestTelemetryClassifier.OperationItemKey]
            .Should().Be("wfs.unsupported");
    }

    [UnitTest]
    public async Task WfsGet_OversizedUnknownOperationName_MapsTelemetryTagToUnsupported()
    {
        var oversizedOperation = new string('a', 10_000);
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/wfs";
        context.Request.QueryString = new QueryString($"?service=WFS&version=2.0.0&request={oversizedOperation}");
        context.Response.Body = new MemoryStream();

        var result = await Honua.Protocols.Ogc.Classic.Wfs20.Wfs20DispatcherEndpoint.HandleWfsRequest(
            context,
            null!,
            NullLogger<Honua.Protocols.Ogc.Classic.Wfs20.Wfs20Endpoints.Wfs20EndpointsLog>.Instance);
        await result.ExecuteAsync(context);

        context.Items[Honua.Infrastructure.Middleware.RequestTelemetryClassifier.OperationItemKey]
            .Should().Be("wfs.unsupported");
    }

    private static async Task<DefaultHttpContext> DispatchWfsPostXmlAsync(string xml)
    {
        var bytes = Encoding.UTF8.GetBytes(xml);
        await using var services = new ServiceCollection()
            .AddLogging()
            .Configure<Honua.Core.Configuration.LimitsOptions>(_ => { })
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();

        var result = await Honua.Protocols.Ogc.Classic.Wfs20.Wfs20DispatcherEndpoint.HandleWfsRequest(
            context,
            null!,
            NullLogger<Honua.Protocols.Ogc.Classic.Wfs20.Wfs20Endpoints.Wfs20EndpointsLog>.Instance);
        await result.ExecuteAsync(context);
        return context;
    }

    private static Task<DefaultHttpContext> DispatchPostXmlAsync(string xml)
        => DispatchPostXmlBytesAsync(Encoding.UTF8.GetBytes(xml));

    private static async Task<DefaultHttpContext> DispatchPostXmlBytesAsync(byte[] bytes)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();

        var options = Substitute.For<IOptionsMonitor<Wps20Options>>();
        options.CurrentValue.Returns(new Wps20Options());
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(Environments.Production);
        using var echo = new Wps20ConformanceEcho(options, environment);

        var result = await Wps20Endpoint.DispatchAsync(
            context,
            new BuiltInProcessCatalog(),
            Substitute.For<IGeoprocessingJobService>(),
            echo,
            NullLogger<Wps20Endpoint.Wps20EndpointLog>.Instance);
        await result.ExecuteAsync(context);
        return context;
    }

    private static async Task<DefaultHttpContext> DispatchAsync(IGeoprocessingJobService jobs, string jobId)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Get;
        context.Request.QueryString = new QueryString(
            $"?service=WPS&version=2.0.0&request=GetResult&jobId={jobId}");
        context.Response.Body = new MemoryStream();

        var options = Substitute.For<IOptionsMonitor<Wps20Options>>();
        options.CurrentValue.Returns(new Wps20Options());
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(Environments.Production);
        using var echo = new Wps20ConformanceEcho(options, environment);

        var result = await Wps20Endpoint.DispatchAsync(
            context,
            Substitute.For<IProcessCatalog>(),
            jobs,
            echo,
            NullLogger<Wps20Endpoint.Wps20EndpointLog>.Instance);
        await result.ExecuteAsync(context);
        return context;
    }

    private static async Task<string> ReadBodyAsync(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    [UnitTest]
    public async Task ExecuteEcho_TextOnlyComplexInput_EscapesXmlContent()
    {
        var xml = """
            <wps:Execute xmlns:wps="http://www.opengis.net/wps/2.0" xmlns:ows="http://www.opengis.net/ows/2.0"
                         service="WPS" version="2.0.0" response="document" mode="sync">
              <ows:Identifier>honua:conformance:echo</ows:Identifier>
              <wps:Input id="complexInput">
                <wps:Data mimeType="text/plain">&lt;/wps:Data&gt;&lt;injected/&gt;</wps:Data>
              </wps:Input>
            </wps:Execute>
            """;

        var context = await DispatchEchoPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = await ReadBodyAsync(context);
        body.Should().NotContain("<injected/>");
        body.Should().Contain("&lt;injected/&gt;");
    }

    [UnitTest]
    public async Task ExecuteEcho_TextOnlyBoundingBoxInput_ReturnsInvalidParameterValue400()
    {
        var xml = """
            <wps:Execute xmlns:wps="http://www.opengis.net/wps/2.0" xmlns:ows="http://www.opengis.net/ows/2.0"
                         service="WPS" version="2.0.0" response="document" mode="sync">
              <ows:Identifier>honua:conformance:echo</ows:Identifier>
              <wps:Input id="boundingBoxInput">
                <wps:Data>hello &amp; world</wps:Data>
              </wps:Input>
            </wps:Execute>
            """;

        var context = await DispatchEchoPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = await ReadBodyAsync(context);
        body.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [UnitTest]
    public async Task DescribeProcess_RepeatedIdentifier_EmitsSingleOffering()
    {
        var repeated = string.Join(',', Enumerable.Repeat("honua:conformance:echo", 100));
        var xml = $"""
            <wps:DescribeProcess xmlns:wps="http://www.opengis.net/wps/2.0" xmlns:ows="http://www.opengis.net/ows/2.0"
                                 service="WPS" version="2.0.0">
              <ows:Identifier>{repeated}</ows:Identifier>
            </wps:DescribeProcess>
            """;

        var context = await DispatchEchoPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var body = await ReadBodyAsync(context);
        body.Split("<wps:ProcessOffering ").Length.Should().Be(2);
    }

    [UnitTest]
    public async Task DescribeProcess_MoreUniqueIdentifiersThanCatalog_ReturnsBadRequest()
    {
        var ids = string.Join(',', Enumerable.Range(0, 200).Select(static i => $"missing.process.{i}"));
        var xml = $"""
            <wps:DescribeProcess xmlns:wps="http://www.opengis.net/wps/2.0" xmlns:ows="http://www.opengis.net/ows/2.0"
                                 service="WPS" version="2.0.0">
              <ows:Identifier>{ids}</ows:Identifier>
            </wps:DescribeProcess>
            """;

        var context = await DispatchEchoPostXmlAsync(xml);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await ReadBodyAsync(context)).Should().Contain("unique process identifiers");
    }

    private static async Task<DefaultHttpContext> DispatchEchoPostXmlAsync(string xml)
    {
        var bytes = Encoding.UTF8.GetBytes(xml);
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();

        var options = Substitute.For<IOptionsMonitor<Wps20Options>>();
        options.CurrentValue.Returns(new Wps20Options
        {
            EnableConformanceEcho = true,
            ConformanceEchoProcessId = "honua:conformance:echo"
        });
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Test");
        using var echo = new Wps20ConformanceEcho(options, environment);

        var result = await Wps20Endpoint.DispatchAsync(
            context,
            new BuiltInProcessCatalog(),
            Substitute.For<IGeoprocessingJobService>(),
            echo,
            NullLogger<Wps20Endpoint.Wps20EndpointLog>.Instance);
        await result.ExecuteAsync(context);
        return context;
    }
}
