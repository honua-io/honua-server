// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Honua.Core.Features.WorkflowPackages.Domain;

namespace Honua.Geoprocessing.Cli.Publish;

internal sealed class GpPublishHttpException(string message) : Exception(message);

internal sealed record GpPublishResult
{
    public required WorkflowPackage Package { get; init; }

    public WorkflowPackageVersion? Version { get; init; }

    public WorkflowPackageValidationResult? Validation { get; init; }

    public WorkflowDryRunResult? DryRun { get; init; }

    public WorkflowPublication? Publication { get; init; }
}

internal sealed class WorkflowPackagePublishClient
{
    private const string ApiKeyHeader = "X-API-Key";
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    private readonly HttpClient _http;

    public WorkflowPackagePublishClient(HttpClient http, string? apiKey = null, string? bearerToken = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));

        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        else if (!string.IsNullOrWhiteSpace(apiKey))
        {
            _http.DefaultRequestHeaders.Remove(ApiKeyHeader);
            _http.DefaultRequestHeaders.Add(ApiKeyHeader, apiKey);
        }
    }

    internal const string BasePath = "/api/v1/console/workflow-packages";

    public async Task<GpPublishResult> SaveVersionAndPublishAsync(
        SaveWorkflowPackageRequestDto request,
        bool validate,
        bool dryRun,
        bool publish,
        PublishWorkflowPackageRequestDto? publishRequest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var package = await SavePackageAsync(request, cancellationToken).ConfigureAwait(false);
        var version = await CreateVersionAsync(package.PackageId, cancellationToken).ConfigureAwait(false);

        WorkflowPackageValidationResult? validation = null;
        if (validate)
        {
            validation = await ValidateVersionAsync(package.PackageId, version.Version, cancellationToken)
                .ConfigureAwait(false);
        }

        WorkflowDryRunResult? dryRunResult = null;
        if (dryRun)
        {
            dryRunResult = await DryRunVersionAsync(package.PackageId, version.Version, cancellationToken)
                .ConfigureAwait(false);
        }

        WorkflowPublication? publication = null;
        if (publish)
        {
            ArgumentNullException.ThrowIfNull(publishRequest);
            publication = await PublishVersionAsync(
                    package.PackageId,
                    version.Version,
                    publishRequest,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return new GpPublishResult
        {
            Package = package,
            Version = version,
            Validation = validation,
            DryRun = dryRunResult,
            Publication = publication
        };
    }

    public async Task<GpPublishResult> DryRunOnlyAsync(
        SaveWorkflowPackageRequestDto request,
        CancellationToken cancellationToken = default)
        => await SaveVersionAndPublishAsync(
                request,
                validate: true,
                dryRun: true,
                publish: false,
                publishRequest: null,
                cancellationToken)
            .ConfigureAwait(false);

    private async Task<WorkflowPackage> SavePackageAsync(
        SaveWorkflowPackageRequestDto request,
        CancellationToken cancellationToken)
    {
        using var content = JsonContent.Create(request, options: GpPublishJson.Options);
        return await PostAndReadDataAsync<WorkflowPackage>(
                new PostDataRequest(BasePath, content, "save package"),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private Task<WorkflowPackageVersion> CreateVersionAsync(string packageId, CancellationToken cancellationToken)
        => PostAndReadDataAsync<WorkflowPackageVersion>(
            new PostDataRequest(
                $"{BasePath}/{Uri.EscapeDataString(packageId)}/versions",
                Content: null,
                "create version"),
            cancellationToken);

    private Task<WorkflowPackageValidationResult> ValidateVersionAsync(
        string packageId,
        int version,
        CancellationToken cancellationToken)
        => PostAndReadDataAsync<WorkflowPackageValidationResult>(
            new PostDataRequest(
                $"{BasePath}/{Uri.EscapeDataString(packageId)}/versions/{version}/validate",
                Content: null,
                "validate version"),
            cancellationToken);

    private Task<WorkflowDryRunResult> DryRunVersionAsync(
        string packageId,
        int version,
        CancellationToken cancellationToken)
        => PostAndReadDataAsync<WorkflowDryRunResult>(
            new PostDataRequest(
                $"{BasePath}/{Uri.EscapeDataString(packageId)}/versions/{version}/dry-run",
                Content: null,
                "dry-run version"),
            cancellationToken);

    private async Task<WorkflowPublication> PublishVersionAsync(
        string packageId,
        int version,
        PublishWorkflowPackageRequestDto request,
        CancellationToken cancellationToken)
    {
        var path = $"{BasePath}/{Uri.EscapeDataString(packageId)}/versions/{version}/publish";
        using var content = JsonContent.Create(request, options: GpPublishJson.Options);
        return await PostAndReadDataAsync<WorkflowPublication>(
                new PostDataRequest(path, content, "publish version"),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed record PostDataRequest(string Path, HttpContent? Content, string Operation);

    private async Task<T> PostAndReadDataAsync<T>(
        PostDataRequest request,
        CancellationToken cancellationToken)
    {
        // ResponseHeadersRead ends HttpClient.Timeout when headers arrive, so keep a
        // linked deadline active through response-body consumption.
        using var timeoutCts = CreateRequestTimeoutCts(cancellationToken);
        var effectiveToken = timeoutCts?.Token ?? cancellationToken;
        try
        {
            using var response = await PostBoundedAsync(request.Path, request.Content, effectiveToken).ConfigureAwait(false);
            return await ReadDataAsync<T>(response, request.Operation, effectiveToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
            when (timeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested)
        {
            throw new TaskCanceledException(
                $"The request timed out while attempting to {request.Operation}.",
                new TimeoutException(ex.Message, ex),
                ex.CancellationToken);
        }
    }

    private CancellationTokenSource? CreateRequestTimeoutCts(CancellationToken cancellationToken)
    {
        var timeout = _http.Timeout;
        if (timeout == Timeout.InfiniteTimeSpan)
        {
            return null;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);
        return cts;
    }

    private async Task<HttpResponseMessage> PostBoundedAsync(
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        // Prevent request disposal from disposing caller-owned content passed via `using var content`.
        request.Content = null;
        return response;
    }

    private static async Task<T> ReadDataAsync<T>(
        HttpResponseMessage response,
        string operation,
        CancellationToken cancellationToken)
    {
        var body = await ReadBoundedStringAsync(response.Content, operation, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var detail = ExtractMessage(body) ?? body;
            throw new GpPublishHttpException(
                $"Failed to {operation}: {(int)response.StatusCode} {response.StatusCode}. {Trim(detail)}");
        }

        ApiResponseDto<T>? envelope;
        try
        {
            envelope = System.Text.Json.JsonSerializer.Deserialize<ApiResponseDto<T>>(body, GpPublishJson.Options);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new GpPublishHttpException($"Failed to {operation}: could not parse server response ({ex.Message}).");
        }

        if (envelope is null || !envelope.Success || envelope.Data is null)
        {
            throw new GpPublishHttpException(
                $"Failed to {operation}: server reported failure. {Trim(envelope?.Message)}");
        }

        return envelope.Data;
    }

    private static async Task<string> ReadBoundedStringAsync(
        HttpContent content,
        string operation,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } contentLength && contentLength > MaxResponseBytes)
        {
            throw new GpPublishHttpException(
                $"Failed to {operation}: server response exceeded the {MaxResponseBytes}-byte size limit.");
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            }

            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new GpPublishHttpException(
                    $"Failed to {operation}: server response exceeded the {MaxResponseBytes}-byte size limit.");
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static string? ExtractMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (root.TryGetProperty("message", out var message) &&
                    message.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return message.GetString();
                }

                if (root.TryGetProperty("detail", out var detail) &&
                    detail.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    return detail.GetString();
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Non-JSON error body (e.g. a plain 401 challenge); fall through to raw text.
        }

        return null;
    }

    private static string Trim(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var collapsed = value.Trim();
        return collapsed.Length <= 400 ? collapsed : collapsed[..397] + "...";
    }
}
