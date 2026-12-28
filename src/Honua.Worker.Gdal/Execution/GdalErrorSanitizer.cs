// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Worker.Gdal.Execution;

internal static partial class GdalErrorSanitizer
{
    private const string EndpointPlaceholder = "<endpoint>";
    private static string[] _configuredHosts = [];

    [GeneratedRegex(@"(?:https?|s3|gs|az|abfs)://[^\s""'<>]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?i)(?<![>\w])/vsi[a-z0-9_]+/[^\s""'<>|]+", RegexOptions.CultureInvariant)]
    private static partial Regex VsiRegex();

    [GeneratedRegex(@"(?i)\b(?:AccountKey|SharedAccessSignature)=[^;\s]+", RegexOptions.CultureInvariant)]
    private static partial Regex StorageSecretRegex();

    [GeneratedRegex(
        @"(?i)\b(?:[a-z0-9-]+\.)+(?:internal|local|amazonaws\.com|blob\.core\.windows\.net)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex EndpointHostRegex();

    [GeneratedRegex(
        @"^\s*File\s+""[^""]*"",\s*line\s+\d+\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PythonFrameRegex();

    [GeneratedRegex(
        @"^\s*at\s+[A-Za-z0-9_.+<>`]+\([^)]*\)",
        RegexOptions.CultureInvariant)]
    private static partial Regex ManagedFrameRegex();

    [GeneratedRegex(
        @"^\s*#\d+\s+0x[0-9a-fA-F]+\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex NativeFrameRegex();

    public static void UseConfiguredEndpoints(AwsS3Options? s3, AzureBlobOptions? azure)
        => _configuredHosts = ExtractHosts(s3, azure);

    public static string Sanitize(string stderr, string workspace, IReadOnlyList<string>? endpointHosts = null)
    {
        var redacted = WorkspacePathSanitizer.SanitizeForClient(stderr, workspace, int.MaxValue);
        if (redacted.Length == 0)
        {
            return string.Empty;
        }

        redacted = VsiRegex().Replace(redacted, WorkspacePathSanitizer.PathPlaceholder);
        redacted = UrlRegex().Replace(redacted, EndpointPlaceholder);
        redacted = StorageSecretRegex().Replace(redacted, "<redacted>");
        redacted = EndpointHostRegex().Replace(redacted, EndpointPlaceholder);
        redacted = RedactHosts(redacted, _configuredHosts);
        redacted = RedactHosts(redacted, endpointHosts);
        redacted = StripStackTraces(redacted);

        return redacted.Length <= WorkspacePathSanitizer.DefaultMaxLength
            ? redacted
            : redacted[..WorkspacePathSanitizer.DefaultMaxLength] + "…";
    }

    private static string StripStackTraces(string text)
    {
        var lines = text.Split('\n');
        var kept = new List<string>(lines.Length);
        var skipPythonSourceLine = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (IsPythonFrameLine(line))
            {
                skipPythonSourceLine = true;
                continue;
            }

            if (skipPythonSourceLine && line.StartsWith("    ", StringComparison.Ordinal))
            {
                skipPythonSourceLine = false;
                continue;
            }

            skipPythonSourceLine = false;
            if (!IsStackTraceLine(line))
            {
                kept.Add(line);
            }
        }

        var filtered = string.Join('\n', kept).Trim();
        return filtered.Length == 0 ? "Native process terminated abnormally." : filtered;
    }

    private static bool IsPythonFrameLine(string line)
        => PythonFrameRegex().IsMatch(line);

    private static bool IsStackTraceLine(string line)
        => line.TrimStart().StartsWith("Traceback (most recent call last):", StringComparison.OrdinalIgnoreCase)
            || ManagedFrameRegex().IsMatch(line)
            || NativeFrameRegex().IsMatch(line);

    public static string TruncateForLog(string stderr)
        => WorkspacePathSanitizer.TruncateForLog(stderr);

    private static string RedactHosts(string text, IReadOnlyList<string>? hosts)
    {
        if (hosts is null || hosts.Count == 0 || text.Length == 0)
        {
            return text;
        }

        foreach (var host in hosts)
        {
            if (string.IsNullOrWhiteSpace(host) || host.Length < 4)
            {
                continue;
            }

            text = text.Replace(host, EndpointPlaceholder, StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    private static string[] ExtractHosts(AwsS3Options? s3, AzureBlobOptions? azure)
    {
        var hosts = new List<string>();
        AddUriHost(hosts, s3?.ServiceUrl);
        AddAzureHosts(hosts, azure?.ConnectionString);
        return hosts.ToArray();
    }

    private static void AddUriHost(List<string> hosts, string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(uri.Host))
        {
            hosts.Add(uri.Host);
        }
    }

    private static void AddAzureHosts(List<string> hosts, string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        string? account = null;
        string? suffix = null;
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = part[..separator].Trim();
            var value = part[(separator + 1)..].Trim();
            if (key.Equals("BlobEndpoint", StringComparison.OrdinalIgnoreCase))
            {
                AddUriHost(hosts, value);
            }
            else if (key.Equals("AccountName", StringComparison.OrdinalIgnoreCase))
            {
                account = value;
            }
            else if (key.Equals("EndpointSuffix", StringComparison.OrdinalIgnoreCase))
            {
                suffix = value;
            }
        }

        if (!string.IsNullOrWhiteSpace(account) && !string.IsNullOrWhiteSpace(suffix))
        {
            hosts.Add(account + "." + suffix);
        }
    }
}
