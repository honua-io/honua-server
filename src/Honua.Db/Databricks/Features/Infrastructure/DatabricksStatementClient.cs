// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Databricks.Features.FeatureStore.Services;
using Honua.Db.Databricks.Features.Security;
using Microsoft.Extensions.Options;

namespace Honua.Db.Databricks.Features.Infrastructure;

internal sealed record DatabricksResultSet(
    IReadOnlyList<string> Columns,
    IReadOnlyList<JsonElement[]> Rows,
    IReadOnlyList<string?>? ColumnTypes = null);

internal readonly record struct DatabricksConnectionTarget(
    DataConnection? Connection,
    string? RequiredConnectionId = null);

internal sealed class DatabricksStatementClient
{
    private const string SubmitPath = "/api/2.0/sql/statements/";
    private const string StatusPathPrefix = "/api/2.0/sql/statements/";
    private const int ShortCancelWaitSeconds = 5;
    private const int InitialPollDelayMilliseconds = 50;
    internal const long MaxResponseContentBytes = 64L * 1024 * 1024;

    private enum SubmitWaitMode
    {
        Asynchronous,
        CancelOnWait,
    }

    private sealed record ExecutionTarget
    {
        public required Uri WorkspaceBaseUri { get; init; }
        public required string WarehouseId { get; init; }
        public required string Token { get; init; }
        public string? Catalog { get; init; }
        public string? Schema { get; init; }
    }

    private readonly HttpClient _httpClient;
    private readonly DatabricksOptions _options;
    private readonly ISecureConnectionResolver? _connectionResolver;

    internal long MaxResponseBytes { get; init; } = MaxResponseContentBytes;

    public DatabricksStatementClient(
        HttpClient httpClient,
        IOptions<DatabricksOptions> options,
        ISecureConnectionResolver? connectionResolver = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _connectionResolver = connectionResolver;
    }

    public Task<DatabricksResultSet> ExecuteAsync(DatabricksSqlStatement statement, CancellationToken cancellationToken)
        => ExecuteAsync(statement, default(DatabricksConnectionTarget), cancellationToken);

    public Task<DatabricksResultSet> ExecuteAsync(
        DatabricksSqlStatement statement,
        DataConnection? dataConnection,
        CancellationToken cancellationToken)
        => ExecuteAsync(statement, new DatabricksConnectionTarget(dataConnection), cancellationToken);

    public async Task<DatabricksResultSet> ExecuteAsync(
        DatabricksSqlStatement statement,
        DatabricksConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(statement);

        var target = await ResolveExecutionTargetAsync(connectionTarget, cancellationToken).ConfigureAwait(false);

        // The deadline is set before submission so the submit call counts toward CommandTimeoutSeconds.
        // An asynchronous submit returns the statement id at once, so a caller abort can always cancel
        // the statement. Only a budget equal to the API's 5s minimum wait lets the server wait and cancel.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(_options.CommandTimeoutSeconds);
        var waitMode = _options.CommandTimeoutSeconds == ShortCancelWaitSeconds
            ? SubmitWaitMode.CancelOnWait
            : SubmitWaitMode.Asynchronous;
        var request = BuildStatementRequest(statement, target, waitMode);

        var response = await PostAsync(request, target, cancellationToken).ConfigureAwait(false);
        var statementId = string.Equals(response.Status?.State, "CANCELED", StringComparison.OrdinalIgnoreCase)
            ? null
            : response.StatementId;
        try
        {
            response = await AwaitCompletionAsync(
                response,
                new CompletionWait(target, deadline, waitMode),
                cancellationToken).ConfigureAwait(false);
            statementId = response.StatementId ?? statementId;

            var (columns, columnTypes) = ResolveSchema(response);
            var rows = await CollectRowsAsync(response, target, cancellationToken).ConfigureAwait(false);
            return new DatabricksResultSet(columns, rows, columnTypes);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            if (!string.IsNullOrWhiteSpace(statementId))
            {
                await CancelStatementAsync(statementId, target).ConfigureAwait(false);
            }

            throw;
        }
    }

    private static DatabricksStatementRequest BuildStatementRequest(
        DatabricksSqlStatement statement,
        ExecutionTarget target,
        SubmitWaitMode waitMode)
    {
        var cancelOnWait = waitMode == SubmitWaitMode.CancelOnWait;
        var waitTimeoutSeconds = cancelOnWait ? ShortCancelWaitSeconds : 0;
        return new DatabricksStatementRequest
        {
            Statement = statement.Sql,
            WarehouseId = target.WarehouseId,
            Catalog = target.Catalog,
            Schema = target.Schema,
            WaitTimeout = $"{waitTimeoutSeconds.ToString(CultureInfo.InvariantCulture)}s",
            OnWaitTimeout = cancelOnWait ? "CANCEL" : null,
            Parameters = statement.Parameters.Count == 0
                ? null
                : statement.Parameters
                    .Select(p => new DatabricksStatementParameter { Name = p.Name, Value = p.Value, Type = p.Type })
                    .ToList(),
        };
    }

    private async Task<ExecutionTarget> ResolveExecutionTargetAsync(
        DatabricksConnectionTarget connectionTarget,
        CancellationToken cancellationToken)
    {
        var dataConnection = connectionTarget.Connection;
        if (dataConnection is null)
        {
            if (!string.IsNullOrWhiteSpace(connectionTarget.RequiredConnectionId))
            {
                throw new InvalidOperationException(
                    $"The bound Databricks connection '{connectionTarget.RequiredConnectionId}' could not be resolved.");
            }

            return ResolveDefaultTarget();
        }

        if (!dataConnection.IsActive)
        {
            throw new InvalidOperationException("The bound Databricks connection is inactive.");
        }

        var connectionString = await ResolveBoundConnectionStringAsync(dataConnection, cancellationToken).ConfigureAwait(false);
        var (endpoint, warehouseId, token) = DatabricksConnectionDriver.ParseConnectionString(connectionString);
        return new ExecutionTarget
        {
            WorkspaceBaseUri = endpoint,
            WarehouseId = warehouseId,
            Token = token,
        };
    }

    private async Task<string> ResolveBoundConnectionStringAsync(
        DataConnection dataConnection,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(dataConnection.SecretRef)
            && (_connectionResolver is null || dataConnection.ConnectionId == Guid.Empty))
        {
            throw new InvalidOperationException(
                "Bound Databricks connection has a secret reference that cannot be resolved without ISecureConnectionResolver.");
        }

        if (dataConnection.ConnectionId != Guid.Empty && _connectionResolver is not null)
        {
            var connectionString = await _connectionResolver
                .ResolveConnectionStringAsync(dataConnection.ConnectionId, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    $"Bound Databricks connection '{dataConnection.ConnectionId}' could not be resolved to a connection string.");
            }

            return connectionString;
        }

        if (dataConnection.IsEncrypted || dataConnection.EncryptedConnectionString.Length > 0)
        {
            throw new InvalidOperationException(
                "Bound Databricks connection has encrypted credentials that cannot be resolved without ISecureConnectionResolver.");
        }

        if (!string.IsNullOrWhiteSpace(dataConnection.ConnectionString))
        {
            return dataConnection.ConnectionString;
        }

        throw new InvalidOperationException(
            $"Bound Databricks connection '{dataConnection.Name}' could not be resolved to workspace credentials.");
    }

    private ExecutionTarget ResolveDefaultTarget()
    {
        var baseUri = _httpClient.BaseAddress;
        if (baseUri is null && Uri.TryCreate(_options.Host, UriKind.Absolute, out var configuredHost))
        {
            baseUri = configuredHost;
        }

        if (baseUri is null)
        {
            throw new InvalidOperationException("Databricks statement execution requires a configured workspace host.");
        }

        return new ExecutionTarget
        {
            WorkspaceBaseUri = baseUri,
            WarehouseId = _options.WarehouseId,
            Token = _options.Token,
            Catalog = _options.Catalog,
            Schema = _options.Schema,
        };
    }

    private async Task CancelStatementAsync(string statementId, ExecutionTarget target)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var message = new HttpRequestMessage(
                HttpMethod.Post,
                new Uri(target.WorkspaceBaseUri, StatusPathPrefix + Uri.EscapeDataString(statementId) + "/cancel"));
            ApplyAuthorization(message, target);
            using var httpResponse = await _httpClient
                .SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // Cancellation is best-effort. The caller still observes the original timeout or abort.
        }
        catch (OperationCanceledException)
        {
            // The cancel call has its own timeout and must not replace the original failure.
        }
        catch (InvalidOperationException)
        {
            // A non-success cancel response is ignored; the original failure is rethrown.
        }
    }

    private async Task<DatabricksStatementResponse> PostAsync(
        DatabricksStatementRequest request,
        ExecutionTarget target,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(target.WorkspaceBaseUri, SubmitPath))
        {
            Content = JsonContent.Create(request, DatabricksJsonContext.Default.DatabricksStatementRequest),
        };
        ApplyAuthorization(message, target);

        using var httpResponse = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return await ReadResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct CompletionWait(ExecutionTarget Target, DateTimeOffset Deadline, SubmitWaitMode WaitMode);

    private async Task<DatabricksStatementResponse> AwaitCompletionAsync(
        DatabricksStatementResponse response,
        CompletionWait wait,
        CancellationToken cancellationToken)
    {
        var current = response;
        var pollDelay = Math.Min(InitialPollDelayMilliseconds, _options.PollIntervalMilliseconds);

        while (!IsStatementSucceeded(current, wait, cancellationToken))
        {
            if (DateTimeOffset.UtcNow >= wait.Deadline)
            {
                throw new TimeoutException(
                    $"Databricks statement did not complete within {_options.CommandTimeoutSeconds}s.");
            }

            await Task.Delay(pollDelay, cancellationToken).ConfigureAwait(false);
            pollDelay = NextPollDelay(pollDelay, _options.PollIntervalMilliseconds);

            var statementId = current.StatementId
                ?? throw new InvalidOperationException("Databricks statement response did not include a statement id to poll.");
            current = await GetStatusAsync(statementId, wait.Target, cancellationToken).ConfigureAwait(false);
        }

        return current;
    }

    internal static int NextPollDelay(int currentDelayMilliseconds, int pollIntervalMilliseconds)
        => (int)Math.Min(currentDelayMilliseconds * 2L, pollIntervalMilliseconds);

    private bool IsStatementSucceeded(
        DatabricksStatementResponse current,
        CompletionWait wait,
        CancellationToken cancellationToken)
    {
        var state = current.Status?.State?.ToUpperInvariant();
        return state switch
        {
            "SUCCEEDED" => true,
            "PENDING" or "RUNNING" or null => false,
            "CANCELED" when wait.WaitMode == SubmitWaitMode.CancelOnWait && !cancellationToken.IsCancellationRequested =>
                throw new TimeoutException(
                    $"Databricks statement did not complete within {_options.CommandTimeoutSeconds}s."),
            "CANCELED" or "FAILED" or "CLOSED" => throw BuildError(current),
            _ => throw new InvalidOperationException($"Databricks statement returned unexpected state '{state}'."),
        };
    }

    private async Task<DatabricksStatementResponse> GetStatusAsync(
        string statementId,
        ExecutionTarget target,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(
            HttpMethod.Get,
            new Uri(target.WorkspaceBaseUri, StatusPathPrefix + Uri.EscapeDataString(statementId)));
        ApplyAuthorization(message, target);

        using var httpResponse = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        return await ReadResponseAsync(httpResponse, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<JsonElement[]>> CollectRowsAsync(
        DatabricksStatementResponse response,
        ExecutionTarget target,
        CancellationToken cancellationToken)
    {
        var rows = new List<JsonElement[]>();
        AppendRows(rows, response.Result);

        var seenLinks = new HashSet<string>(StringComparer.Ordinal);
        var nextLink = response.Result?.NextChunkInternalLink;
        while (!string.IsNullOrWhiteSpace(nextLink))
        {
            var chunkUri = ResolveChunkLink(nextLink, target.WorkspaceBaseUri);
            if (!seenLinks.Add(chunkUri.AbsoluteUri))
            {
                throw new InvalidOperationException("Databricks returned a repeated result chunk link.");
            }

            using var message = new HttpRequestMessage(HttpMethod.Get, chunkUri);
            ApplyAuthorization(message, target);

            using var httpResponse = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var chunk = await ReadResultChunkAsync(httpResponse, cancellationToken).ConfigureAwait(false);

            AppendRows(rows, chunk);
            nextLink = chunk.NextChunkInternalLink;
        }

        return rows;
    }

    // A chunk link is followed only on the resolved workspace origin, so the workspace token is
    // never attached to a request for another host or scheme.
    private static Uri ResolveChunkLink(string nextLink, Uri workspace)
    {
        var resolved = new Uri(workspace, nextLink);
        if (!string.IsNullOrEmpty(resolved.UserInfo)
            || Uri.Compare(workspace, resolved, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
        {
            throw new InvalidOperationException("Databricks returned a result chunk link outside the configured workspace host.");
        }

        return resolved;
    }

    private static void AppendRows(List<JsonElement[]> rows, DatabricksStatementResult? result)
    {
        if (result?.DataArray is { Length: > 0 } data)
        {
            rows.AddRange(data);
        }
    }

    private static (List<string> Columns, List<string?> ColumnTypes) ResolveSchema(DatabricksStatementResponse response)
    {
        var columns = response.Manifest?.Schema?.Columns;
        if (columns is not { Length: > 0 })
        {
            return ([], []);
        }

        var ordered = columns.OrderBy(static c => c.Position).ToArray();
        var names = new List<string>(ordered.Length);
        var types = new List<string?>(ordered.Length);
        foreach (var column in ordered)
        {
            names.Add(column.Name);
            types.Add(column.TypeName);
        }

        return (names, types);
    }

    private static void ApplyAuthorization(HttpRequestMessage message, ExecutionTarget target)
    {
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
    }

    private async Task<DatabricksStatementResponse> ReadResponseAsync(HttpResponseMessage httpResponse, CancellationToken cancellationToken)
    {
        var bytes = await ReadBoundedResponseBytesAsync(httpResponse, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
        var result = JsonSerializer.Deserialize(bytes, DatabricksJsonContext.Default.DatabricksStatementResponse);

        return result ?? throw new InvalidOperationException("Databricks Statement Execution API returned an empty response body.");
    }

    private async Task<DatabricksStatementResult> ReadResultChunkAsync(
        HttpResponseMessage httpResponse,
        CancellationToken cancellationToken)
    {
        // Databricks SQL Statement Execution API 2.0 /result/chunks/{chunk_index} returns a
        // top-level ResultData object (not wrapped in {"result": ...}). Tolerate a wrapped
        // envelope for compatibility with legacy stubs.
        var bytes = await ReadBoundedResponseBytesAsync(httpResponse, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("result", out var wrapped)
            && wrapped.ValueKind == JsonValueKind.Object)
        {
            return wrapped.Deserialize(DatabricksJsonContext.Default.DatabricksStatementResult)
                ?? throw new InvalidOperationException("Databricks Statement Execution API returned an empty result chunk.");
        }

        return root.Deserialize(DatabricksJsonContext.Default.DatabricksStatementResult)
            ?? throw new InvalidOperationException("Databricks Statement Execution API returned an empty result chunk.");
    }

    private static void EnsureSuccessAndWithinLimit(HttpResponseMessage httpResponse, long maxBytes)
    {
        if (!httpResponse.IsSuccessStatusCode)
        {
            // Surface only the HTTP status code; the upstream body may carry workspace
            // details, so it is not propagated to keep provider internals out of client errors.
            throw new InvalidOperationException(
                $"Databricks Statement Execution API returned HTTP {(int)httpResponse.StatusCode}.");
        }

        if (httpResponse.Content.Headers.ContentLength is { } declaredLength && declaredLength > maxBytes)
        {
            throw new InvalidOperationException(
                $"Databricks Statement Execution API response exceeds the {maxBytes}-byte limit.");
        }
    }

    private static async Task<byte[]> ReadBoundedResponseBytesAsync(
        HttpResponseMessage httpResponse,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        EnsureSuccessAndWithinLimit(httpResponse, maxBytes);
        await using var stream = await httpResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffered = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffered.Length + read > maxBytes)
                {
                    throw new InvalidOperationException(
                        $"Databricks Statement Execution API response exceeds the {maxBytes}-byte limit.");
                }

                buffered.Write(buffer, 0, read);
            }

            return buffered.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static InvalidOperationException BuildError(DatabricksStatementResponse response)
    {
        var error = response.Status?.Error;
        var code = string.IsNullOrWhiteSpace(error?.ErrorCode) ? response.Status?.State : error!.ErrorCode;
        var message = string.IsNullOrWhiteSpace(error?.Message) ? string.Empty : $": {error!.Message}";

        // Message is internal-facing; shared error mapping prevents leakage to HTTP clients.
        return new InvalidOperationException(
            string.Create(CultureInfo.InvariantCulture, $"Databricks statement failed ({code}){message}"));
    }
}

internal static class DatabricksServiceClientName
{
    public const string Default = "Honua.Databricks.Statements";

    public const string ResilienceServiceType = "databricks-sql";
}
