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

        using var http = context.CreateHttpClient(options);
        using var request = BuildRequest(options);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            context.Error.WriteLine(
                $"error   : export failed: {(int)response.StatusCode} {response.StatusCode}. {DescribeProblem(body)}");
            return 1;
        }

        var document = ParseBundle(body, context.Error);
        if (document is null)
        {
            return 1;
        }

        await File.WriteAllTextAsync(options.OutputPath, body, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        WriteSummary(context.Output, options, document, response);
        return 0;
    }

    internal static GpExportBundleOptions ParseOptions(string[] args)
    {
        if (args.Length == 0 || args[0].StartsWith('-'))
        {
            throw new GpCliUsageException("Missing <jobId>. " + Usage);
        }

        var jobId = args[0];
        var parsed = new ParsedArguments();
        for (var i = 1; i < args.Length; i++)
        {
            parsed.Apply(args, ref i);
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

    private static void WriteSummary(
        TextWriter output,
        GpExportBundleOptions options,
        GpDiagnosticBundleDocument document,
        HttpResponseMessage response)
    {
        output.WriteLine($"job          : {options.JobId}");
        output.WriteLine($"bundle       : {options.OutputPath}");
        output.WriteLine($"schema       : {document.SchemaVersion}");
        output.WriteLine($"gp evidence  : {(document.Evidence is null ? "absent" : "present")}");
        output.WriteLine($"input data   : {(options.InputIds.Count == 0 ? "not included" : string.Join(", ", options.InputIds))}");
        if (response.Headers.TryGetValues(CorrelationHeader, out var correlation))
        {
            output.WriteLine($"correlation  : {string.Join(",", correlation)}");
        }

        output.WriteLine($"next         : honua-gp-devkit reproduce {options.OutputPath}");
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

        public void Apply(string[] args, ref int index)
        {
            switch (args[index])
            {
                case "--metadata-only":
                    MetadataOnly = true;
                    break;
                case "--input-id":
                    InputIds.Add(NextValue(args, ref index));
                    break;
                case "--output" or "-o":
                    OutputPath = NextValue(args, ref index);
                    break;
                case "--server" or "-s":
                    Server = NextValue(args, ref index);
                    break;
                case "--api-key" or "-k":
                    ApiKey = NextValue(args, ref index);
                    break;
                case "--bearer" or "--token":
                    BearerToken = NextValue(args, ref index);
                    break;
                default:
                    throw new GpCliUsageException($"Unknown option '{args[index]}'. " + Usage);
            }
        }

        private static string NextValue(string[] args, ref int index)
        {
            var option = args[index];
            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
            {
                throw new GpCliUsageException($"{option} requires a value. " + Usage);
            }

            index++;
            return args[index];
        }
    }
}
