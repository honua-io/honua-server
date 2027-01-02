// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit.Receipts;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Infrastructure.Security;

// Shared Idempotency-Key guard for HTTP write endpoints that return a small JSON response.
// Replaying the same key with the same request fingerprint returns the recorded status, headers,
// and body instead of applying the write a second time; reusing it for a different request, or
// while the first attempt is still running, returns 409 Conflict.
internal static partial class HttpWriteIdempotency
{
    internal const string HeaderName = "Idempotency-Key";
    internal const string DifferentRequestMessage = "This Idempotency-Key was already used for a different request.";
    internal const string InProgressMessage = "A request with this Idempotency-Key is still running. Retry after it completes.";

    private const int MaxKeyLength = 200;
    private const int HashBufferSize = 8192;
    private static readonly TimeSpan ReservationGrace = TimeSpan.FromSeconds(30);
    private static readonly string[] PreservedHeaders = ["Location", "ETag", "Content-Crs"];

    public static bool HasHeader(HttpContext context)
        => context.Request.Headers.ContainsKey(HeaderName);

    public static async Task RunAsync(
        HttpContext context,
        HttpIdempotentWrite write,
        CancellationToken cancellationToken)
    {
        if (!context.Request.Headers.TryGetValue(HeaderName, out var values))
        {
            await write.ExecuteAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var caller = IdempotencyCaller.Resolve(context);
        var refusal = ValidateKey(values) ?? (caller is null ? IdempotencyCaller.UnbindableCallerMessage : null);
        if (refusal is not null)
        {
            await StandardErrorHelpers.CreateBadRequest(context, refusal).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        var scope = new WriteIdempotencyScope
        {
            Write = write,
            Key = string.Concat(write.ScopePrefix, ":", caller!.Fingerprint(), ":", values[0]!.Trim()),
            Fingerprint = await write.ComputeFingerprintAsync(cancellationToken).ConfigureAwait(false),
            Store = new IdempotencyPayloadStore(context.RequestServices.GetRequiredService<IIdempotencyReservationStore>()),
            Logger = context.RequestServices.GetRequiredService<ILogger<HttpWriteIdempotencyLog>>(),
        };
        var run = new ReservedIdempotencyRun
        {
            Store = scope.Store,
            Key = scope.Key,
            Window = ReservationWindow(context),
            LogUnavailable = scope.LogUnavailable,
            ReplayAsync = stored => ReplayAsync(context, scope, stored),
            AnswerInProgressAsync = () => StandardErrorHelpers.CreateConflict(context, InProgressMessage).ExecuteAsync(context),
            CaptureAsync = () => CaptureAsync(context, scope.Write.ExecuteAsync, cancellationToken),
            RecordOrReleaseAsync = (reservation, body) => RecordOrReleaseAsync(context, scope, new CapturedWrite(reservation, body)),
        };
        await RunReservedAsync(context, run, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> HashUploadAsync(
        string metadata,
        IFormFile file,
        CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var metadataBytes = Encoding.UTF8.GetBytes(metadata);
        hash.AppendData(metadataBytes);
        hash.AppendData([(byte)'\n']);

        await using var stream = file.OpenReadStream();
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        var buffer = new byte[HashBufferSize];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer.AsSpan(0, read));
        }

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static string HashBytes(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> payload)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(prefix);
        hash.AppendData([(byte)'\n']);
        hash.AppendData(payload);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static async Task RunReservedAsync(
        HttpContext context,
        ReservedIdempotencyRun run,
        CancellationToken cancellationToken)
    {
        if (await run.Store.TryGetAsync(run.Key, run.LogUnavailable, cancellationToken).ConfigureAwait(false) is { } stored)
        {
            await run.ReplayAsync(stored).ConfigureAwait(false);
            return;
        }

        var token = await run.Store
            .TryReserveAsync(new IdempotencyReservationRequest(run.Key, run.Window), run.LogUnavailable, cancellationToken)
            .ConfigureAwait(false);
        if (token is null)
        {
            await AnswerLostReservationAsync(run, cancellationToken).ConfigureAwait(false);
            return;
        }

        var reservation = new IdempotencyReservation(run.Key, token);
        byte[] body;
        try
        {
            body = await run.CaptureAsync().ConfigureAwait(false);
        }
        catch
        {
            await run.Store.ReleaseAsync(reservation, run.LogUnavailable).ConfigureAwait(false);
            throw;
        }

        await run.RecordOrReleaseAsync(reservation, body).ConfigureAwait(false);
        await context.Response.Body.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AnswerLostReservationAsync(
        ReservedIdempotencyRun run,
        CancellationToken cancellationToken)
    {
        if (await run.Store.TryGetAsync(run.Key, run.LogUnavailable, cancellationToken).ConfigureAwait(false) is { } stored)
        {
            await run.ReplayAsync(stored).ConfigureAwait(false);
            return;
        }

        await run.AnswerInProgressAsync().ConfigureAwait(false);
    }

    private static async Task RecordOrReleaseAsync(
        HttpContext context,
        WriteIdempotencyScope scope,
        CapturedWrite captured)
    {
        // The write may be stored, so the key stays taken until its reservation ends and a repeat is not stored twice.
        if (UnreachableDatabase.WriteMayBeStored(context))
        {
            return;
        }

        if (context.Response.StatusCode is < 200 or > 299)
        {
            await scope.Store.ReleaseAsync(captured.Reservation, scope.LogUnavailable).ConfigureAwait(false);
            return;
        }

        var headers = CaptureHeaders(context.Response.Headers);
        var receipt = new HttpWriteIdempotencyReceipt
        {
            Fingerprint = scope.Fingerprint,
            StatusCode = context.Response.StatusCode,
            ContentType = context.Response.ContentType,
            Headers = headers,
            Body = captured.Body,
        };
        var payload = JsonSerializer.SerializeToUtf8Bytes(receipt, HttpWriteIdempotencyJsonContext.Default.HttpWriteIdempotencyReceipt);
        await scope.Store
            .SetIfAbsentOrOwnedAsync(new IdempotencyReceiptWrite(captured.Reservation, payload), scope.LogUnavailable, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static Dictionary<string, string>? CaptureHeaders(IHeaderDictionary responseHeaders)
    {
        Dictionary<string, string>? captured = null;
        foreach (var header in PreservedHeaders)
        {
            if (responseHeaders.TryGetValue(header, out var value) && !StringValues.IsNullOrEmpty(value))
            {
                captured ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                captured[header] = value.ToString();
            }
        }

        return captured;
    }

    private static async Task<byte[]> CaptureAsync(
        HttpContext context,
        Func<CancellationToken, Task> executeAsync,
        CancellationToken cancellationToken)
    {
        var originalBody = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await executeAsync(cancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    private static async Task ReplayAsync(
        HttpContext context,
        WriteIdempotencyScope scope,
        byte[] stored)
    {
        var receipt = JsonSerializer.Deserialize(stored, HttpWriteIdempotencyJsonContext.Default.HttpWriteIdempotencyReceipt);
        if (receipt is null || !string.Equals(receipt.Fingerprint, scope.Fingerprint, StringComparison.Ordinal))
        {
            await StandardErrorHelpers.CreateConflict(context, DifferentRequestMessage).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = receipt.StatusCode;
        context.Response.ContentType = receipt.ContentType;
        if (receipt.Headers is not null)
        {
            foreach (var (name, value) in receipt.Headers)
            {
                context.Response.Headers[name] = value;
            }
        }

        await context.Response.Body.WriteAsync(receipt.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private static string? ValidateKey(StringValues values)
    {
        var key = values.Count == 1 ? values[0]?.Trim() : null;
        return values.Count != 1 ? $"{HeaderName} header must be supplied once."
            : string.IsNullOrEmpty(key) ? $"{HeaderName} header must not be empty."
            : key.Length > MaxKeyLength ? $"{HeaderName} header must be at most {MaxKeyLength} characters."
            : key.Any(char.IsControl) ? $"{HeaderName} header must not contain control characters."
            : null;
    }

    private static TimeSpan ReservationWindow(HttpContext context)
    {
        var requestTimeout = context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value.Connections.RequestTimeout ?? TimeSpan.Zero;
        var window = requestTimeout + ReservationGrace;
        return window > IdempotencyPayloadStore.ReservationWindow ? window : IdempotencyPayloadStore.ReservationWindow;
    }

    internal static string BuildUploadMetadata(AttachmentUploadMetadata upload)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{upload.LayerId}\n{upload.FeatureId}\n{upload.File.FileName}\n{upload.File.ContentType}\n{upload.Keywords ?? string.Empty}");

    [LoggerMessage(EventId = 3399, Level = LogLevel.Warning, Message = "HTTP write idempotency store unavailable for {Scope}; the request runs without deduplication.")]
    private static partial void StoreUnavailable(ILogger logger, string scope, Exception exception);

    internal sealed class HttpWriteIdempotencyLog;

    private sealed record CapturedWrite(IdempotencyReservation Reservation, byte[] Body);

    private sealed class WriteIdempotencyScope
    {
        public required HttpIdempotentWrite Write { get; init; }
        public required string Key { get; init; }
        public required string Fingerprint { get; init; }
        public required IdempotencyPayloadStore Store { get; init; }
        public required ILogger Logger { get; init; }

        public void LogUnavailable(Exception exception) => StoreUnavailable(Logger, Write.ScopePrefix, exception);
    }
}

internal sealed class ReservedIdempotencyRun
{
    public required IdempotencyPayloadStore Store { get; init; }
    public required string Key { get; init; }
    public required TimeSpan Window { get; init; }
    public required Action<Exception> LogUnavailable { get; init; }
    public required Func<byte[], Task> ReplayAsync { get; init; }
    public required Func<Task> AnswerInProgressAsync { get; init; }
    public required Func<Task<byte[]>> CaptureAsync { get; init; }
    public required Func<IdempotencyReservation, byte[], Task> RecordOrReleaseAsync { get; init; }
}

internal sealed class AttachmentUploadMetadata
{
    public required int LayerId { get; init; }
    public required long FeatureId { get; init; }
    public required IFormFile File { get; init; }
    public string? Keywords { get; init; }
}

internal sealed record HttpIdempotentWrite(
    string ScopePrefix,
    Func<CancellationToken, Task<string>> ComputeFingerprintAsync,
    Func<CancellationToken, Task> ExecuteAsync);

internal sealed record HttpWriteIdempotencyReceipt
{
    public required string Fingerprint { get; init; }
    public required int StatusCode { get; init; }
    public string? ContentType { get; init; }
    public Dictionary<string, string>? Headers { get; init; }
    public required byte[] Body { get; init; }
}

[JsonSerializable(typeof(HttpWriteIdempotencyReceipt))]
internal sealed partial class HttpWriteIdempotencyJsonContext : JsonSerializerContext;
