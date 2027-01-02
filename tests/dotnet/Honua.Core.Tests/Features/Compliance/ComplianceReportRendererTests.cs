// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.Compliance.Domain;
using Honua.Core.Features.Compliance.Services;

namespace Honua.Core.Tests.Features.Compliance;

public sealed class ComplianceReportRendererTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Csv_Renderer_ProducesBomPrefixedUtf8WithHeader()
    {
        var snapshot = BuildSampleSnapshot();
        var renderer = new CsvComplianceReportRenderer();

        var artifact = renderer.Render(snapshot);

        artifact.Format.Should().Be(ComplianceReportFormat.Csv);
        artifact.ContentType.Should().Be("text/csv; charset=utf-8");
        artifact.FileExtension.Should().Be("csv");
        artifact.Content.Length.Should().BeGreaterThan(3);

        var bom = new byte[] { 0xEF, 0xBB, 0xBF };
        artifact.Content.Take(3).Should().BeEquivalentTo(bom);

        var body = Encoding.UTF8.GetString(artifact.Content);
        body.Should().Contain("Framework,ControlId,Title,Status,CollectedAt,Source,Claim,Detail");
        body.Should().Contain("Soc2");
        body.Should().Contain("FedRamp");

        // RFC 4180 §2: line terminator must be CRLF, independent of host OS.
        var crlfCount = CountOccurrences(body, "\r\n");
        var lfCount = body.Count(c => c == '\n');
        crlfCount.Should().BeGreaterThan(0, "the CSV must use CRLF line terminators");
        lfCount.Should().Be(crlfCount,
            "every LF must be paired with a preceding CR — no bare LFs are allowed");
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Csv_Renderer_EscapesQuotesAndCommas()
    {
        var snapshot = new ComplianceSnapshot
        {
            GeneratedAt = DateTimeOffset.Parse("2026-05-22T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            ServerVersion = "test",
            Encryption = SampleEncryption(),
            Residency = SampleResidency(),
            Summary = new ComplianceReadinessSummary
            {
                Implemented = 0,
                PartiallyImplemented = 0,
                NotImplemented = 0,
                NotApplicable = 0,
                Unknown = 1,
                ReadinessPercent = 0,
            },
            Controls = new List<ComplianceControlEvidenceRow>
            {
                new()
                {
                    Control = new ComplianceControl
                    {
                        ControlId = "test.control",
                        Framework = ComplianceFramework.Soc2,
                        Title = "Title, with comma and \"quote\"",
                        Description = "desc",
                    },
                    Status = ComplianceControlStatus.Unknown,
                    Evidence = new List<ComplianceEvidence>
                    {
                        new()
                        {
                            ControlId = "test.control",
                            CollectedAt = DateTimeOffset.UtcNow,
                            Source = "test",
                            Claim = "Claim with \"embedded\" quotes",
                            Status = ComplianceControlStatus.Unknown,
                            Detail = "multi\nline",
                        },
                    },
                    Gaps = Array.Empty<string>(),
                },
            },
        };

        var artifact = new CsvComplianceReportRenderer().Render(snapshot);
        var body = Encoding.UTF8.GetString(artifact.Content);

        body.Should().Contain("\"Title, with comma and \"\"quote\"\"\"");
        body.Should().Contain("\"Claim with \"\"embedded\"\" quotes\"");
        body.Should().Contain("\"multi\nline\"");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Pdf_Renderer_ProducesValidPdfHeaderAndTrailer()
    {
        var snapshot = BuildSampleSnapshot();
        var renderer = new PdfComplianceReportRenderer();

        var artifact = renderer.Render(snapshot);

        artifact.Format.Should().Be(ComplianceReportFormat.Pdf);
        artifact.ContentType.Should().Be("application/pdf");
        artifact.FileExtension.Should().Be("pdf");

        var body = Encoding.ASCII.GetString(artifact.Content);
        body.Should().StartWith("%PDF-1.4");
        body.Should().Contain("%%EOF");
        body.Should().Contain("/Type /Catalog");
        body.Should().Contain("/Type /Pages");
        body.Should().Contain("Helvetica");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Pdf_Renderer_IncludesAllControlIds()
    {
        var snapshot = BuildSampleSnapshot();
        var renderer = new PdfComplianceReportRenderer();

        var artifact = renderer.Render(snapshot);
        var body = Encoding.ASCII.GetString(artifact.Content);

        foreach (var row in snapshot.Controls)
        {
            body.Should().Contain(row.Control.ControlId, $"PDF must surface control id {row.Control.ControlId}");
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Pdf_Renderer_EscapesParensInText()
    {
        var snapshot = new ComplianceSnapshot
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            ServerVersion = "test (build 1)",
            Encryption = SampleEncryption(),
            Residency = SampleResidency(),
            Summary = new ComplianceReadinessSummary
            {
                Implemented = 0,
                PartiallyImplemented = 0,
                NotImplemented = 0,
                NotApplicable = 0,
                Unknown = 0,
                ReadinessPercent = 0,
            },
            Controls = Array.Empty<ComplianceControlEvidenceRow>(),
        };

        var artifact = new PdfComplianceReportRenderer().Render(snapshot);
        var body = Encoding.ASCII.GetString(artifact.Content);

        // The literal "(build 1)" must be backslash-escaped inside the PDF text object.
        body.Should().Contain("\\(build 1\\)");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Pdf_Renderer_NormalizesUnicodeDashesToAsciiInsteadOfQuestionMarks()
    {
        var artifact = new PdfComplianceReportRenderer().Render(BuildUnicodeDashSnapshot());
        var body = Encoding.ASCII.GetString(artifact.Content);
        var streamStart = body.IndexOf("BT\n", StringComparison.Ordinal);
        var streamEnd = body.IndexOf("ET\n", streamStart, StringComparison.Ordinal);
        streamStart.Should().BeGreaterThan(0);
        streamEnd.Should().BeGreaterThan(streamStart);
        var textStream = body[streamStart..streamEnd];

        textStream.Should().Contain("[Soc2] soc2.cc6.1 - Logical access controls");
        textStream.Should().Contain("Access scope - internal-external");
        textStream.Should().Contain("Audit log retention - pending verification");
        textStream.Should().Contain("window 30-90 days");
        textStream.Should().Contain("Dependency gate - evidence missing");
        textStream.Should().NotContain("?");
    }

    private static ComplianceSnapshot BuildUnicodeDashSnapshot()
    {
        var now = DateTimeOffset.Parse("2026-05-22T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var control = new ComplianceControl
        {
            ControlId = "soc2.cc6.1",
            Framework = ComplianceFramework.Soc2,
            Title = "Logical access controls",
            Description = "Access scope \u2013 internal\u2014external",
        };
        var evidence = new ComplianceEvidence
        {
            ControlId = "soc2.cc6.1",
            CollectedAt = now,
            Source = "dependency-gate",
            Claim = "Audit log retention \u2014 pending verification",
            Status = ComplianceControlStatus.PartiallyImplemented,
            Detail = "window 30\u201390 days",
        };
        return new ComplianceSnapshot
        {
            GeneratedAt = now,
            ServerVersion = "0.1.0-test",
            Encryption = SampleEncryption(),
            Residency = SampleResidency(),
            Summary = SinglePartialSummary(),
            Controls =
            [
                new ComplianceControlEvidenceRow
                {
                    Control = control,
                    Status = ComplianceControlStatus.PartiallyImplemented,
                    Evidence = [evidence],
                    Gaps = ["Dependency gate \u2014 evidence missing"],
                },
            ],
        };
    }

    private static ComplianceReadinessSummary SinglePartialSummary() => new()
    {
        Implemented = 0,
        PartiallyImplemented = 1,
        NotImplemented = 0,
        NotApplicable = 0,
        Unknown = 0,
        ReadinessPercent = 0,
    };

    private static ComplianceSnapshot BuildSampleSnapshot()
    {
        var now = DateTimeOffset.Parse("2026-05-22T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        return new ComplianceSnapshot
        {
            GeneratedAt = now,
            ServerVersion = "0.1.0-test",
            Encryption = SampleEncryption(),
            Residency = SampleResidency(),
            Summary = new ComplianceReadinessSummary
            {
                Implemented = 1,
                PartiallyImplemented = 1,
                NotImplemented = 0,
                NotApplicable = 0,
                Unknown = 0,
                ReadinessPercent = 50,
            },
            Controls = new List<ComplianceControlEvidenceRow>
            {
                new()
                {
                    Control = new ComplianceControl
                    {
                        ControlId = "soc2.cc6.1",
                        Framework = ComplianceFramework.Soc2,
                        Title = "Access controls",
                        Description = "test",
                    },
                    Status = ComplianceControlStatus.Implemented,
                    Evidence = new List<ComplianceEvidence>
                    {
                        new()
                        {
                            ControlId = "soc2.cc6.1",
                            CollectedAt = now,
                            Source = "dependency-gate",
                            Claim = "dependencies satisfied",
                            Status = ComplianceControlStatus.Implemented,
                            Detail = string.Empty,
                        },
                    },
                    Gaps = Array.Empty<string>(),
                },
                new()
                {
                    Control = new ComplianceControl
                    {
                        ControlId = "fedramp.sc-28",
                        Framework = ComplianceFramework.FedRamp,
                        Title = "Encryption at rest",
                        Description = "test",
                    },
                    Status = ComplianceControlStatus.PartiallyImplemented,
                    Evidence = new List<ComplianceEvidence>
                    {
                        new()
                        {
                            ControlId = "fedramp.sc-28",
                            CollectedAt = now,
                            Source = "encryption-posture",
                            Claim = "FIPS unverified",
                            Status = ComplianceControlStatus.PartiallyImplemented,
                            Detail = "fips-source=unverified",
                        },
                    },
                    Gaps = new List<string> { "FIPS 140-2 mode is not attested" },
                },
            },
        };
    }

    private static EncryptionPosture SampleEncryption() => new()
    {
        FipsMode = false,
        FipsSource = "unverified",
        Algorithms = new List<string> { "aes-256-gcm" },
        ActiveKeyVersion = 1,
        RetainedKeyVersions = 1,
    };

    private static DataResidencyPolicy SampleResidency() => new()
    {
        Enforced = false,
        PrimaryRegion = "unspecified",
        AllowedRegions = Array.Empty<string>(),
    };
}
