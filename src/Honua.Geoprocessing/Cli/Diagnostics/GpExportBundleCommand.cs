// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Geoprocessing.Diagnostics;

namespace Honua.Geoprocessing.Cli;

internal sealed record GpExportBundleOptions
{
    public required string JobId { get; init; }

    public string Server { get; init; } = "http://localhost:8080";

    public string? ApiKey { get; init; }

    public string? BearerToken { get; init; }

    public IReadOnlyList<string> InputIds { get; init; } = [];

    public required string OutputPath { get; init; }
}

internal sealed record GpExportBundleContext(
    Func<GpExportBundleOptions, HttpClient> CreateHttpClient,
    TextWriter Output,
    TextWriter Error);

internal sealed record ExportedBundle
{
    public required GpExportBundleOptions Options { get; init; }

    public required GpDiagnosticBundleDocument Document { get; init; }

    public required string Body { get; init; }

    public string? CorrelationId { get; init; }
}

// Exports one job's diagnostic bundle so `reproduce` can run it locally. Input data is
// included only when the caller names each input; the server records who authorized it.
internal static class GpExportBundleCommand
{
    internal const string Usage =
        "Usage: honua gp export-bundle <jobId> (--metadata-only | --input-id <id> [--input-id <id> ...]) "
        + "[--output <file>] [--server <url>] [--api-key <key>] [--bearer <token>]";

    private const string ApiKeyHeader = "X-API-Key";
    private const string CorrelationHeader = "X-Correlation-Id";
    private const int MaxErrorDetailLength = 300;
    private const int MaxBundleBytes = GpDiagnosticBundleDocument.MaxDocumentBytes;
    private const int MaxErrorResponseBytes = 64 * 1024;

    public static async Task<int> RunAsync(
        string[] args,
        GpExportBundleContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);

        var options = ParseOptions(args);
        if (File.Exists(options.OutputPath))
        {
            context.Error.WriteLine($"error   : {options.OutputPath} already exists; pass --output <file> to choose another path.");
            return 1;
        }

        var exported = await FetchBundleAsync(context, options, cancellationToken).ConfigureAwait(false);
        if (exported is null)
        {
            return 1;
        }

        if (!await TryWriteNewFileAsync(options.OutputPath, exported.Body, cancellationToken).ConfigureAwait(false))
        {
            context.Error.WriteLine($"error   : {options.OutputPath} appeared during the export; nothing was overwritten.");
            return 1;
        }

        WriteSummary(context.Output, exported);
        return 0;
    }

    private static async Task<ExportedBundle?> FetchBundleAsync(
        GpExportBundleContext context,
        GpExportBundleOptions options,
        CancellationToken cancellationToken)
    {
        using var http = context.CreateHttpClient(options);
        using var request = BuildRequest(options);
        using var timeoutCts = CreateTimeoutTokenSource(http.Timeout, cancellationToken);

        try
        {
            var token = timeoutCts.Token;
            using var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                await ReportErrorResponseAsync(response, context.Error, token).ConfigureAwait(false);
                return null;
            }

            var body = await ReadBundleBodyAsync(response, context.Error, token).ConfigureAwait(false);
            if (body is null)
            {
                return null;
            }

            var document = ParseBundle(body, context.Error);
            var correlationId = response.Headers.TryGetValues(CorrelationHeader, out var values) ? string.Join(",", values) : null;
            return document is null
                ? null
                : new ExportedBundle { Options = options, Document = document, Body = body, CorrelationId = correlationId };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            context.Error.WriteLine("error   : export failed: timed out reading the response.");
            return null;
        }
    }

    private static CancellationTokenSource CreateTimeoutTokenSource(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan && timeout > TimeSpan.Zero)
        {
            timeoutCts.CancelAfter(timeout);
        }

        return timeoutCts;
    }

    private static async Task ReportErrorResponseAsync(
        HttpResponseMessage response,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        await using var errorStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var (errorBytes, truncated) = await GpDiagnosticBundleDocument
            .ReadBoundedAsync(errorStream, MaxErrorResponseBytes, cancellationToken)
            .ConfigureAwait(false);
        var detail = DescribeProblem(GpDiagnosticBundleDocument.DecodeUtf8(errorBytes));
        if (truncated && !detail.EndsWith("...", StringComparison.Ordinal))
        {
            detail += "...";
        }

        error.WriteLine($"error   : export failed: {(int)response.StatusCode} {response.StatusCode}. {detail}");
    }

    private static async Task<string?> ReadBundleBodyAsync(
        HttpResponseMessage response,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > MaxBundleBytes)
        {
            error.WriteLine($"error   : export failed: response exceeded the {MaxBundleBytes}-byte size limit.");
            return null;
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var (bytes, bodyTruncated) = await GpDiagnosticBundleDocument
            .ReadBoundedAsync(responseStream, MaxBundleBytes, cancellationToken)
            .ConfigureAwait(false);
        if (bodyTruncated)
        {
            error.WriteLine($"error   : export failed: response exceeded the {MaxBundleBytes}-byte size limit.");
            return null;
        }

        return GpDiagnosticBundleDocument.DecodeUtf8(bytes);
    }

    internal static GpExportBundleOptions ParseOptions(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            throw new GpCliUsageException("Missing <jobId>. " + Usage);
        }

        var jobId = args[0];
        var parsed = new ParsedArguments();
        var remaining = new Queue<string>(args[1..]);
        while (remaining.Count > 0)
        {
            parsed.Apply(remaining.Dequeue(), remaining);
        }

        var includesInputData = parsed.InputIds.Count > 0;
        if (parsed.MetadataOnly == includesInputData)
        {
            throw new GpCliUsageException(
                "Choose the input data explicitly: --metadata-only, or one --input-id per input to include. " + Usage);
        }

        return new GpExportBundleOptions
        {
            JobId = jobId,
            Server = parsed.Server,
            ApiKey = parsed.ApiKey,
            BearerToken = parsed.BearerToken,
            InputIds = parsed.InputIds,
            OutputPath = parsed.OutputPath ?? DefaultOutputPath(jobId),
        };
    }

    internal static string DefaultOutputPath(string jobId)
    {
        var safe = new StringBuilder(jobId.Length);
        foreach (var ch in jobId)
        {
            safe.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return $"job-{safe}-diagnostic-bundle.json";
    }

    private static HttpRequestMessage BuildRequest(GpExportBundleOptions options)
    {
        var body = new JsonObject { ["includeInputData"] = options.InputIds.Count > 0 };
        if (options.InputIds.Count > 0)
        {
            body["inputIds"] = new JsonArray(options.InputIds.Select(static id => (JsonNode?)JsonValue.Create(id)).ToArray());
        }

        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/admin/jobs/{Uri.EscapeDataString(options.JobId)}/diagnostics/bundle")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(options.BearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.BearerToken);
        }
        else if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            request.Headers.Add(ApiKeyHeader, options.ApiKey);
        }

        return request;
    }

    private static GpDiagnosticBundleDocument? ParseBundle(string body, TextWriter error)
    {
        try
        {
            return GpDiagnosticBundleDocument.Parse(body);
        }
        catch (GpDiagnosticBundleException ex)
        {
            error.WriteLine("error   : the server did not return a diagnostic bundle: " + ex.Message);
            return null;
        }
    }

    private static async Task<bool> TryWriteNewFileAsync(string path, string body, CancellationToken cancellationToken)
    {
        var created = false;
        try
        {
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using (stream.ConfigureAwait(false))
            {
                created = true;
                await stream.WriteAsync(new UTF8Encoding(false).GetBytes(body), cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (IOException) when (!created && File.Exists(path))
        {
            return false;
        }
    }

    private static void WriteSummary(TextWriter output, ExportedBundle exported)
    {
        var options = exported.Options;
        output.WriteLine($"job          : {options.JobId}");
        output.WriteLine($"bundle       : {options.OutputPath}");
        output.WriteLine($"schema       : {exported.Document.SchemaVersion}");
        output.WriteLine($"gp evidence  : {(exported.Document.Evidence is null ? "absent" : "present")}");
        foreach (var line in DescribeInputs(exported.Document.Evidence?.InputExport))
        {
            output.WriteLine(line);
        }

        if (exported.CorrelationId is not null)
        {
            output.WriteLine($"correlation  : {exported.CorrelationId}");
        }

        output.WriteLine($"next         : honua-gp-devkit reproduce {options.OutputPath}");
    }

    // Reports what the bundle holds, not what was asked for: the server exports an input it
    // cannot read as unavailable rather than refusing the whole bundle.
    internal static IEnumerable<string> DescribeInputs(GpDiagnosticInputExport? export)
    {
        var included = export?.Included ?? [];
        var present = included.Where(input => input.ContentIncluded).Select(input => input.Id).ToArray();
        yield return $"input data   : {(present.Length == 0 ? "not included" : string.Join(", ", present))}";
        foreach (var missing in included.Where(input => !input.ContentIncluded))
        {
            yield return $"unavailable  : {missing.Id} ({missing.UnavailableReason ?? "no reason given"})";
        }
    }

    private static string DescribeProblem(string body)
    {
        try
        {
            using var problem = JsonDocument.Parse(body);
            if (problem.RootElement.ValueKind == JsonValueKind.Object
                && (problem.RootElement.TryGetProperty("detail", out var text)
                    || problem.RootElement.TryGetProperty("title", out text))
                && text.ValueKind == JsonValueKind.String)
            {
                return Truncate(text.GetString() ?? string.Empty);
            }
        }
        catch (JsonException)
        {
            // Not a problem document; the raw body is the best detail available.
        }

        return Truncate(body);
    }

    private static string Truncate(string text)
        => text.Length <= MaxErrorDetailLength ? text : text[..MaxErrorDetailLength] + "...";

    private sealed class ParsedArguments
    {
        public string Server { get; private set; } = "http://localhost:8080";

        public string? ApiKey { get; private set; } = Environment.GetEnvironmentVariable("HONUA_ADMIN_PASSWORD");

        public string? BearerToken { get; private set; }

        public string? OutputPath { get; private set; }

        public bool MetadataOnly { get; private set; }

        public List<string> InputIds { get; } = [];

        public void Apply(string option, Queue<string> remaining)
        {
            switch (option)
            {
                case "--metadata-only":
                    MetadataOnly = true;
                    break;
                case "--input-id":
                    InputIds.Add(NextValue(option, remaining));
                    break;
                case "--output" or "-o":
                    OutputPath = NextValue(option, remaining);
                    break;
                case "--server" or "-s":
                    Server = NextValue(option, remaining);
                    break;
                case "--api-key" or "-k":
                    ApiKey = NextValue(option, remaining);
                    break;
                case "--bearer" or "--token":
                    BearerToken = NextValue(option, remaining);
                    break;
                default:
                    throw new GpCliUsageException($"Unknown option '{option}'. " + Usage);
            }
        }

        private static string NextValue(string option, Queue<string> remaining)
            => remaining.TryDequeue(out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : throw new GpCliUsageException($"{option} requires a value. " + Usage);
    }
}
