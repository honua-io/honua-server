// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Geoprocessing.Diagnostics;
using Honua.Server.Features.Admin.Jobs;

namespace Honua.Server.Tests.Features.Admin.Jobs;

[Trait("Tier", "Fast")]
public sealed class GpDiagnosticBundleExporterTests
{
    private const string ExistingBundle = """
        {
          "schemaVersion": "1.0",
          "contentClassification": "internal",
          "consent": { "redactionAcknowledged": true, "shareWithSupport": false },
          "envelopes": [ { "method": "GET", "normalizedPath": "/api/v1/admin/jobs/{id}/diagnostics" } ]
        }
        """;

    [Fact]
    public void Export_Projection_AttachesSanitizedEvidenceWithoutInputBytes()
    {
        var projection = Projection() with
        {
            Identity = Projection().Identity with
            {
                ResourceRefs = ["layer:parcels", "Host=db.internal;Username=app;Password=super-secret"],
            },
            Failure = Projection().Failure! with
            {
                Message = "gdalwarp failed at /var/lib/honua/work/in.tif Password=super-secret",
            },
        };

        var json = GpDiagnosticBundleExporter.Export(
            projection,
            new GpDiagnosticBundleExportOptions { BundleJson = ExistingBundle }).ToJson();

        json.Should().NotContain("super-secret");
        json.Should().NotContain("/var/lib/honua/work/in.tif");
        json.Should().NotContain("contentBase64");
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("schemaVersion").GetString().Should().Be("1.0");
        var evidence = document.RootElement.GetProperty("gpEvidence");
        evidence.GetProperty("schema").GetString().Should().Be(GpDiagnosticEvidence.SchemaId);
        evidence.GetProperty("jobId").GetString().Should().Be("job-7");
        evidence.GetProperty("runtime").GetProperty("serverVersion").GetString().Should().Be("2026.2.0-test");
        evidence.GetProperty("runtime").GetProperty("runtime").GetString().Should().Be("python");
        evidence.GetProperty("dependencies")[0].GetProperty("name").GetString().Should().Be("geometry.buffer");
        evidence.GetProperty("inputDataIncluded").GetBoolean().Should().BeFalse();
        var references = evidence.GetProperty("inputs").EnumerateArray()
            .Select(static item => item.GetProperty("reference").GetString())
            .ToArray();
        references.Should().Contain("layer:parcels");
        references.Should().NotContain(static item => item != null && item.Contains("super-secret", StringComparison.Ordinal));
    }

    [Fact]
    public void Export_WithoutExistingEnvelope_ConstructsValidSchemaV1Envelope()
    {
        var json = GpDiagnosticBundleExporter.Export(
            Projection(),
            new GpDiagnosticBundleExportOptions
            {
                ContentClassification = "internal",
                RedactionAcknowledged = true,
                ShareWithSupport = false,
                GrantedBy = "ada@honua.io",
            }).ToJson();

        var parsed = GpDiagnosticBundleDocument.Parse(json);
        parsed.SchemaVersion.Should().Be("1.0");
        parsed.Evidence.Should().NotBeNull();
        parsed.Evidence!.InputDataIncluded.Should().BeFalse();

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("consent").GetProperty("redactionAcknowledged").GetBoolean().Should().BeTrue();
        document.RootElement.GetProperty("consent").GetProperty("grantedBy").GetString().Should().Be("ada@honua.io");
        document.RootElement.GetProperty("envelopes")[0].GetProperty("normalizedPath").GetString()
            .Should().Be("/api/v1/admin/jobs/{jobId}/diagnostics");
    }

    [Fact]
    public void Export_InputExportRequestedWithoutAuthorization_RefusesWithoutLeakingBytes()
    {
        var options = new GpDiagnosticBundleExportOptions
        {
            BundleJson = ExistingBundle,
            InputExport = new GpDiagnosticInputExportRequest { IncludeInputData = true },
            Inputs =
            [
                new GpDiagnosticInputDraft
                {
                    Id = "parcels",
                    Content = "parcels-ok Password=super-secret"u8.ToArray(),
                },
            ],
        };

        var act = () => GpDiagnosticBundleExporter.Export(Projection(), options);

        var exception = act.Should().Throw<GpDiagnosticExportUnauthorizedException>().Which;
        exception.Message.Should().NotContain("super-secret");
        exception.Message.Should().NotContain("parcels-ok");
    }

    [Fact]
    public void Export_AuthorizedInputWithSecret_RedactsBytesAndRecordsAuthorizer()
    {
        var options = new GpDiagnosticBundleExportOptions
        {
            BundleJson = ExistingBundle,
            InputExport = new GpDiagnosticInputExportRequest
            {
                IncludeInputData = true,
                AuthorizedBy = "ada@honua.io",
                AuthorizedAt = new DateTimeOffset(2026, 12, 20, 2, 0, 0, TimeSpan.Zero),
                InputIds = ["source"],
            },
            Inputs =
            [
                new GpDiagnosticInputDraft
                {
                    Id = "source",
                    Content = "https://analyst:s3cret-token@db.internal/honua"u8.ToArray(),
                },
            ],
        };

        var json = GpDiagnosticBundleExporter.Export(Projection(), options).ToJson();

        json.Should().NotContain("s3cret-token");
        var parsed = GpDiagnosticBundleDocument.Parse(json);
        parsed.Evidence!.InputDataIncluded.Should().BeTrue();
        parsed.Evidence.InputExport!.AuthorizedBy.Should().Be("ada@honua.io");
        var included = parsed.Evidence.InputExport.Included.Should().ContainSingle().Subject;
        included.ContentIncluded.Should().BeTrue();
        included.RedactionApplied.Should().BeTrue();
        Encoding.UTF8.GetString(Convert.FromBase64String(included.ContentBase64!))
            .Should().NotContain("s3cret-token")
            .And.Contain(GpDiagnosticRedactor.RedactedConnection);
    }

    private static ConsoleJobDiagnostics Projection()
    {
        var now = new DateTimeOffset(2026, 10, 27, 18, 0, 0, TimeSpan.Zero);
        return new ConsoleJobDiagnostics
        {
            JobId = "job-7",
            CorrelationId = "corr-7",
            GeneratedAt = now,
            View = "operator",
            Identity = BuildIdentity(),
            Release = BuildRelease(),
            Lifecycle = BuildLifecycle(now),
            Attempt = BuildAttempt(),
            Worker = BuildWorker(),
            Failure = BuildFailure(),
            Steps = [],
            Events = BuildEvents(now),
            Artifacts = BuildArtifacts(),
            Evidence = BuildEvidence(),
            Links = BuildLinks(),
        };
    }

    private static ConsoleJobDiagnosticAttempt BuildAttempt()
        => new()
        {
            Number = 1,
            MaxAttempts = 1,
            Retry = new ConsoleJobDiagnosticRetry { Allowed = false, WouldRepeat = "would not retry" },
        };

    private static ConsoleJobDiagnosticWorker BuildWorker()
        => new()
        {
            HeartbeatIntervalSeconds = 30,
            HeartbeatTimeoutSeconds = 90,
            Liveness = "finished",
            LivenessReason = "job is Failed",
        };

    private static ConsoleJobDiagnosticFailure BuildFailure()
        => new()
        {
            Message = "gdalwarp failed",
            Classification = "execution_failed",
            Recovery = "fix the input",
        };

    private static ConsoleJobDiagnosticArtifacts BuildArtifacts()
        => new()
        {
            State = "none",
            Items = [],
            AvailableCount = 0,
            ExpiredCount = 0,
            UnavailableCount = 0,
        };

    private static ConsoleJobDiagnosticEvidence BuildEvidence()
        => new()
        {
            Missing = ["release.dependencyLockDigest: not recorded"],
            Truncated = [],
            Notes = [],
        };

    private static ConsoleJobDiagnosticIdentity BuildIdentity()
        => new()
        {
            Kind = "Geoprocessing",
            Backend = "local",
            TargetKind = "KubernetesJob",
            WorkloadName = "buffer",
            Priority = "Normal",
            ContractVersion = 1,
            ResourceRefs = [],
        };

    private static ConsoleJobDiagnosticRelease BuildRelease()
        => new()
        {
            State = "partial",
            ServerVersion = "2026.2.0-test",
            Runtime = "python",
            SourceRepository = "honua-io/honua-samples",
            SourceRef = "0123456789abcdef0123456789abcdef01234567",
            WorkerImage = "ghcr.io/honua-io/honua-gp-worker@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            ProcessDefinitions = ["geometry.buffer"],
            Missing = ["release.dependencyLockDigest"],
        };

    private static ConsoleJobDiagnosticLifecycle BuildLifecycle(DateTimeOffset now)
        => new()
        {
            Status = "Failed",
            Phase = "failed",
            CreatedAt = now,
            UpdatedAt = now,
            TimingSource = "measured",
        };

    private static ConsoleJobDiagnosticEvents BuildEvents(DateTimeOffset now)
        => new()
        {
            State = "available",
            Items = [new ConsoleJobLogEntry { Timestamp = now, Level = "error", Message = "native step failed" }],
            TotalCount = 1,
            Limit = 50,
            Truncated = false,
        };

    private static ConsoleJobLinks BuildLinks()
        => new()
        {
            Self = "/api/v1/admin/jobs/job-7",
            Logs = "/api/v1/admin/jobs/job-7/logs",
            Artifacts = "/api/v1/admin/jobs/job-7/artifacts",
            Actions = "/api/v1/admin/jobs/job-7/actions",
            Steps = "/api/v1/admin/jobs/job-7/steps",
            Diagnostics = "/api/v1/admin/jobs/job-7/diagnostics",
        };
}
