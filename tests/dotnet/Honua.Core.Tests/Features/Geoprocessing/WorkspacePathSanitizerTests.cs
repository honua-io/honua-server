// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Core.Tests.Features.Geoprocessing;

public sealed class WorkspacePathSanitizerTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("gdal --config AWS_SECRET_ACCESS_KEY secret-value", "secret-value")]
    [InlineData("PG:host=db password='two words'", "two words")]
    [InlineData("request Authorization: Bearer opaque-token", "opaque-token")]
    [InlineData("--api-key=opaque-value", "opaque-value")]
    public void SanitizeForClient_RedactsRecognizableCredentials(string text, string secret)
    {
        var sanitized = WorkspacePathSanitizer.SanitizeForClient(text, null);
        Assert.DoesNotContain(secret, sanitized);
        Assert.Contains("[REDACTED]", sanitized);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Sanitize_ReplacesWorkspacePath_WithStablePlaceholder()
    {
        const string workspace = "/tmp/honua-gdal-worker/job-abc-123";
        var stderr = $"ERROR 1: {workspace}/input.tif: No such file or directory";

        var sanitized = WorkspacePathSanitizer.Sanitize(stderr, workspace);

        Assert.DoesNotContain("/tmp/honua-gdal-worker", sanitized);
        Assert.DoesNotContain("job-abc-123", sanitized);
        Assert.Contains("<scratch>/input.tif", sanitized);
        Assert.Contains("No such file or directory", sanitized);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Sanitize_HandlesEmptyAndBlankText_WithoutThrowing()
    {
        Assert.Equal(string.Empty, WorkspacePathSanitizer.Sanitize("", "/scratch"));
        Assert.Equal(string.Empty, WorkspacePathSanitizer.Sanitize("   \n", "/scratch"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Sanitize_PassesThrough_WhenWorkspaceIsAbsent()
    {
        Assert.Equal("ERROR 1: bad input", WorkspacePathSanitizer.Sanitize("ERROR 1: bad input", ""));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Sanitize_TruncatesVeryLongText_WithEllipsis()
    {
        var stderr = new string('x', 1000);
        var sanitized = WorkspacePathSanitizer.Sanitize(stderr, "/scratch");
        Assert.True(sanitized.Length < stderr.Length);
        Assert.EndsWith("…", sanitized);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SanitizeForClient_RedactsKnownWorkspaceAndResidualAbsolutePaths()
    {
        const string workspace = "/tmp/honua-gdal-worker/op-42";
        var message = $"gdalwarp {workspace}/input.tif -> /var/lib/honua/scratch/op-42/out.tif (ok)";

        var sanitized = WorkspacePathSanitizer.SanitizeForClient(message, workspace);

        // Known workspace -> <scratch>
        Assert.DoesNotContain("honua-gdal-worker", sanitized);
        Assert.Contains("<scratch>/input.tif", sanitized);
        // Residual absolute path the worker did not pre-sanitize -> <path>
        Assert.DoesNotContain("/var/lib/honua", sanitized);
        Assert.Contains("<path>", sanitized);
        Assert.Contains("gdalwarp", sanitized);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SanitizeForClient_RedactsAbsolutePath_WhenWorkspaceUnknown()
    {
        const string message = "Reading from /tmp/honua-gdal-worker/op-77/dem.tif failed";

        var sanitized = WorkspacePathSanitizer.SanitizeForClient(message, workspace: null);

        Assert.DoesNotContain("/tmp/honua-gdal-worker", sanitized);
        Assert.DoesNotContain("op-77", sanitized);
        Assert.Contains("<path>", sanitized);
        Assert.Contains("failed", sanitized);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SanitizeForClient_RedactsWindowsAbsolutePath()
    {
        const string message = @"gdal_translate C:\honua\scratch\op-9\input.tif done";

        var sanitized = WorkspacePathSanitizer.SanitizeForClient(message, workspace: null);

        Assert.DoesNotContain(@"C:\honua", sanitized);
        Assert.DoesNotContain("op-9", sanitized);
        Assert.Contains("<path>", sanitized);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TruncateForLog_PreservesPaths_OnlyLengthCaps()
    {
        const string message = "ERROR /tmp/honua-gdal-worker/op-1/x.tif missing";

        var truncated = WorkspacePathSanitizer.TruncateForLog(message);

        // Operator log intentionally KEEPS the scratch path for diagnosis.
        Assert.Equal(message, truncated);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("{\"password\":\"prefix\\\"secret-value\",\"status\":\"running\"}")]
    [InlineData("{\"token\":\"secret-value\",\"status\":\"running\"}")]
    [InlineData("{'api-key':'secret-value','status':'running'}")]
    public void SanitizeForClient_RedactsQuotedCredentialKeys(string message)
    {
        var sanitized = WorkspacePathSanitizer.SanitizeForClient(message, workspace: null);

        Assert.DoesNotContain("secret-value", sanitized);
        Assert.Contains("[REDACTED]", sanitized);
        Assert.Contains("running", sanitized);
    }
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("password=\"secret-suffix")]
    [InlineData("password=\"prefix\\\"secret-suffix")]
    [InlineData("password=\"secret-suffix\\")]
    [InlineData("token='secret-suffix")]
    public void SanitizeForClient_RedactsTruncatedQuotedCredentials(string message)
    {
        var sanitized = WorkspacePathSanitizer.SanitizeForClient(message, workspace: null);

        Assert.DoesNotContain("secret-suffix", sanitized);
        Assert.Contains("[REDACTED]", sanitized);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void SanitizeForClient_LongNonCredentialToken_DoesNotTimeOutOrRedact()
    {
        var message = "ToolError: " + new string('x', 10_000);

        var sanitized = WorkspacePathSanitizer.SanitizeForClient(message, workspace: null);

        Assert.NotEqual("[REDACTED]", sanitized);
        Assert.StartsWith("ToolError: xxxx", sanitized, StringComparison.Ordinal);
        Assert.Equal(WorkspacePathSanitizer.DefaultMaxLength + 1, sanitized.Length);
        Assert.EndsWith("…", sanitized, StringComparison.Ordinal);
    }

}
