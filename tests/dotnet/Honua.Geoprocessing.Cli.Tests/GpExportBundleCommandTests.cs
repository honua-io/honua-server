// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Geoprocessing.Diagnostics;
using Xunit;

namespace Honua.Geoprocessing.Cli.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GpExportBundleCommandTests : IDisposable
{
    private const string BundlePath = "/diagnostics/bundle";

    private const string BundleJson = """
        {
          "schemaVersion": "1.0",
          "contentClassification": "internal",
          "consent": { "redactionAcknowledged": false, "shareWithSupport": false },
          "envelopes": [ { "method": "GET", "normalizedPath": "/api/v1/jobs/{id}" } ]
        }
        """;

    private readonly string _root = Path.Join(Path.GetTempPath(), "honua-gp-export-" + Guid.NewGuid().ToString("N"));

    public GpExportBundleCommandTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_MetadataOnly_RequestsNoInputDataAndWritesBundle()
    {
        var output = Path.Join(_root, "bundle.json");

        var result = await RunAsync(
            ["job-42", "--metadata-only", "--output", output, "--api-key", "ops-key"],
            handler => handler.Respond(BundlePath, HttpStatusCode.OK, BundleJson));

        result.Exit.Should().Be(0, result.Err);
        var request = result.Handler!.Requests.Should().ContainSingle().Subject;
        request.Method.Should().Be("POST");
        request.Path.Should().Be("/api/v1/admin/jobs/job-42/diagnostics/bundle");
        request.ApiKeyHeader.Should().Be("ops-key");
        using (var body = JsonDocument.Parse(request.Body!))
        {
            body.RootElement.GetProperty("includeInputData").GetBoolean().Should().BeFalse();
            body.RootElement.TryGetProperty("inputIds", out _).Should().BeFalse();
        }

        (await File.ReadAllTextAsync(output)).Should().Be(BundleJson);
        result.Out.Should().Contain("gp evidence  : absent").And.Contain("input data   : not included");
    }

    [Fact]
    public async Task RunAsync_NamedInputs_RequestsExactlyThoseInputs()
    {
        var output = Path.Join(_root, "bundle.json");

        var result = await RunAsync(
            ["job-42", "--input-id", "parcels", "--input-id", "zones", "--output", output, "--bearer", "token-1"],
            handler => handler.Respond(BundlePath, HttpStatusCode.OK, BundleJson));

        result.Exit.Should().Be(0, result.Err);
        var request = result.Handler!.Requests.Should().ContainSingle().Subject;
        request.AuthorizationHeader.Should().Be("Bearer token-1");
        request.ApiKeyHeader.Should().BeNull();
        using var body = JsonDocument.Parse(request.Body!);
        body.RootElement.GetProperty("includeInputData").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("inputIds").EnumerateArray().Select(id => id.GetString())
            .Should().Equal("parcels", "zones");
    }

    [Fact]
    public void DescribeInputs_InputWithoutBytes_ReportsItUnavailableNotIncluded()
    {
        var export = new GpDiagnosticInputExport
        {
            Included =
            [
                new GpDiagnosticIncludedInput { Id = "parcels", ContentIncluded = true },
                new GpDiagnosticIncludedInput { Id = "zones", UnavailableReason = "resource reference" },
            ],
        };

        GpExportBundleCommand.DescribeInputs(export).Should().Equal(
            "input data   : parcels",
            "unavailable  : zones (resource reference)");
    }

    [Fact]
    public void DescribeInputs_NoInputExport_ReportsNotIncluded()
        => GpExportBundleCommand.DescribeInputs(null).Should().Equal("input data   : not included");

    [Theory]
    [InlineData("job-42")]
    [InlineData("job-42 --metadata-only --input-id parcels")]
    public void ParseOptions_InputChoiceMissingOrAmbiguous_Refuses(string commandLine)
    {
        var parse = () => GpExportBundleCommand.ParseOptions(commandLine.Split(' '));

        parse.Should().Throw<GpCliUsageException>().WithMessage("*--metadata-only*--input-id*");
    }

    [Fact]
    public async Task RunAsync_ServerRefusesInputExport_ReportsProblemAndWritesNothing()
    {
        var output = Path.Join(_root, "bundle.json");

        var result = await RunAsync(
            ["job-42", "--input-id", "parcels", "--output", output],
            handler => handler.Respond(
                BundlePath,
                HttpStatusCode.Forbidden,
                """{"title":"Forbidden","detail":"Input data export requires execute permission."}"""));

        result.Exit.Should().Be(1);
        result.Err.Should().Contain("403").And.Contain("Input data export requires execute permission.");
        File.Exists(output).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_ResponseIsNotABundle_WritesNothing()
    {
        var output = Path.Join(_root, "bundle.json");

        var result = await RunAsync(
            ["job-42", "--metadata-only", "--output", output],
            handler => handler.Respond(BundlePath, HttpStatusCode.OK, "[]"));

        result.Exit.Should().Be(1);
        result.Err.Should().Contain("did not return a diagnostic bundle");
        File.Exists(output).Should().BeFalse();
    }

    [Fact]
    public async Task RunAsync_OutputExists_RefusesWithoutCallingServer()
    {
        var output = Path.Join(_root, "bundle.json");
        await File.WriteAllTextAsync(output, "keep");

        var result = await RunAsync(["job-42", "--metadata-only", "--output", output], _ => { });

        result.Exit.Should().Be(1);
        result.Handler.Should().BeNull();
        (await File.ReadAllTextAsync(output)).Should().Be("keep");
    }

    [Fact]
    public void DefaultOutputPath_UnsafeJobId_KeepsFileNameSafe()
        => GpExportBundleCommand.DefaultOutputPath("../job 7").Should().Be("job-___job_7-diagnostic-bundle.json");

    private static async Task<ExportResult> RunAsync(string[] args, Action<RecordingHttpMessageHandler> configure)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        RecordingHttpMessageHandler? handler = null;

        HttpClient Factory(GpExportBundleOptions options)
        {
            handler = new RecordingHttpMessageHandler();
            configure(handler);
            return new HttpClient(handler) { BaseAddress = new Uri(options.Server) };
        }

        var exit = await GpExportBundleCommand.RunAsync(args, new GpExportBundleContext(Factory, output, error));
        return new ExportResult { Exit = exit, Out = output.ToString(), Err = error.ToString(), Handler = handler };
    }

    private sealed record ExportResult
    {
        public required int Exit { get; init; }

        public required string Out { get; init; }

        public required string Err { get; init; }

        public RecordingHttpMessageHandler? Handler { get; init; }
    }
}
