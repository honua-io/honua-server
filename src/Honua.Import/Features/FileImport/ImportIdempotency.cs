// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit.Receipts;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Honua.Import.FileImport;

// A retried import with the same Idempotency-Key returns the first answer instead of appending the
// rows again. The key is scoped to the caller and the import route; reusing it for a different
// request, or while the first is still running, is a conflict.
internal static partial class ImportIdempotency
{
    internal const string HeaderName = "Idempotency-Key";
    internal const string DifferentRequestMessage = "This Idempotency-Key was already used for a different import request.";
    internal const string InProgressMessage = "An import with this Idempotency-Key is still running. Retry after it completes.";

    private const int MaxKeyLength = 200;
    private const string KeyPrefix = "import:idem:";
    private static readonly TimeSpan ReservationGrace = TimeSpan.FromSeconds(30);

    public static async Task RunAsync(HttpContext context, ImportIdempotentCall call, CancellationToken cancellationToken)
    {
        if (!context.Request.Headers.TryGetValue(HeaderName, out var values))
        {
            await call.Execute(null).ConfigureAwait(false);
            return;
        }

        var caller = IdempotencyCaller.Resolve(context);
        var refusal = ValidateKey(values) ?? (caller is null ? IdempotencyCaller.UnbindableCallerMessage : null);
        if (refusal is not null)
        {
            await AdminResponseWriter.WriteErrorAsync(context, refusal, StatusCodes.Status400BadRequest).ConfigureAwait(false);
            return;
        }

        var scope = new ImportIdempotencyScope
        {
            Call = call,
            Key = string.Concat(KeyPrefix, call.Operation, ":", caller!.Fingerprint(), ":", values[0]!.Trim()),
            Fingerprint = await call.ComputeFingerprint().ConfigureAwait(false),
            Store = new IdempotencyPayloadStore(context.RequestServices.GetRequiredService<IIdempotencyReservationStore>()),
            Logger = context.RequestServices.GetRequiredService<ILogger<ImportIdempotencyLog>>(),
        };
        await RunReservedAsync(context, scope, cancellationToken).ConfigureAwait(false);
    }

    private static async Task RunReservedAsync(HttpContext context, ImportIdempotencyScope scope, CancellationToken cancellationToken)
    {
        if (await scope.Store.TryGetAsync(scope.Key, scope.LogUnavailable, cancellationToken).ConfigureAwait(false) is { } stored)
        {
            await ReplayAsync(context, scope, stored).ConfigureAwait(false);
            return;
        }

        var token = await scope.Store
            .TryReserveAsync(new IdempotencyReservationRequest(scope.Key, ReservationWindow(context)), scope.LogUnavailable, cancellationToken)
            .ConfigureAwait(false);
        if (token is null)
        {
            await AnswerLostReservationAsync(context, scope, cancellationToken).ConfigureAwait(false);
            return;
        }

        var reservation = new IdempotencyReservation(scope.Key, token);
        byte[] body;
        try
        {
            body = await CaptureAsync(context, scope).ConfigureAwait(false);
        }
        catch
        {
            await scope.Store.ReleaseAsync(reservation, scope.LogUnavailable).ConfigureAwait(false);
            throw;
        }

        await RecordOrReleaseAsync(context, scope, new CapturedImport(reservation, body)).ConfigureAwait(false);
        await context.Response.Body.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    // The first request may have finished between the lookup and the reservation attempt.
    private static async Task AnswerLostReservationAsync(HttpContext context, ImportIdempotencyScope scope, CancellationToken cancellationToken)
    {
        if (await scope.Store.TryGetAsync(scope.Key, scope.LogUnavailable, cancellationToken).ConfigureAwait(false) is { } stored)
        {
            await ReplayAsync(context, scope, stored).ConfigureAwait(false);
            return;
        }

        await AdminResponseWriter.WriteErrorAsync(context, InProgressMessage, StatusCodes.Status409Conflict).ConfigureAwait(false);
    }

    // Only a successful answer is kept; after a refusal or failure the key is free for a corrected retry.
    private static async Task RecordOrReleaseAsync(HttpContext context, ImportIdempotencyScope scope, CapturedImport captured)
    {
        if (context.Response.StatusCode is < 200 or > 299)
        {
            await scope.Store.ReleaseAsync(captured.Reservation, scope.LogUnavailable).ConfigureAwait(false);
            return;
        }

        var receipt = new ImportIdempotencyReceipt
        {
            Fingerprint = scope.Fingerprint,
            StatusCode = context.Response.StatusCode,
            ContentType = context.Response.ContentType,
            Body = captured.Body,
        };
        var payload = JsonSerializer.SerializeToUtf8Bytes(receipt, ImportIdempotencyJsonContext.Default.ImportIdempotencyReceipt);
        await scope.Store
            .SetIfAbsentOrOwnedAsync(new IdempotencyReceiptWrite(captured.Reservation, payload), scope.LogUnavailable, CancellationToken.None)
            .ConfigureAwait(false);
    }

    // The import writes into a buffer so its answer can be stored before it is sent. A failure
    // restores the real body first, so the endpoint's own error handling still answers.
    private static async Task<byte[]> CaptureAsync(HttpContext context, ImportIdempotencyScope scope)
    {
        var responseBody = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await scope.Call.Execute(scope.RequestId).ConfigureAwait(false);
            return buffer.ToArray();
        }
        finally
        {
            context.Response.Body = responseBody;
        }
    }

    // Call once an import has committed or been queued: what remains finishes even when the client has gone, so the stored answer
    // is complete and a retry replays it instead of importing again.
    internal static void FinishDespiteDisconnect(HttpContext context) => context.RequestAborted = CancellationToken.None;

    private static async Task ReplayAsync(HttpContext context, ImportIdempotencyScope scope, byte[] stored)
    {
        var receipt = JsonSerializer.Deserialize(stored, ImportIdempotencyJsonContext.Default.ImportIdempotencyReceipt);
        if (receipt is null || !string.Equals(receipt.Fingerprint, scope.Fingerprint, StringComparison.Ordinal))
        {
            await AdminResponseWriter.WriteErrorAsync(context, DifferentRequestMessage, StatusCodes.Status409Conflict).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = receipt.StatusCode;
        context.Response.ContentType = receipt.ContentType;
        await context.Response.Body.WriteAsync(receipt.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private static string? ValidateKey(Microsoft.Extensions.Primitives.StringValues values)
    {
        var key = values.Count == 1 ? values[0]?.Trim() : null;
        return values.Count != 1 ? $"{HeaderName} header must be supplied once."
            : string.IsNullOrEmpty(key) ? $"{HeaderName} header must not be empty."
            : key.Length > MaxKeyLength ? $"{HeaderName} header must be at most {MaxKeyLength} characters."
            : key.Any(char.IsControl) ? $"{HeaderName} header must not contain control characters."
            : null;
    }

    // The key stays reserved for the whole request, so a retry cannot start a second import while
    // the first is still running under a long request timeout.
    private static TimeSpan ReservationWindow(HttpContext context)
    {
        var requestTimeout = context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value.Connections.RequestTimeout ?? TimeSpan.Zero;
        var window = requestTimeout + ReservationGrace;
        return window > IdempotencyPayloadStore.ReservationWindow ? window : IdempotencyPayloadStore.ReservationWindow;
    }

    [LoggerMessage(EventId = 3390, Level = LogLevel.Warning, Message = "Import idempotency store unavailable for {Operation}; the request runs without deduplication.")]
    private static partial void StoreUnavailable(ILogger logger, string operation, Exception exception);

    internal sealed class ImportIdempotencyLog;

    private sealed record CapturedImport(IdempotencyReservation Reservation, byte[] Body);

    private sealed record ImportIdempotencyScope
    {
        public required ImportIdempotentCall Call { get; init; }
        public required string Key { get; init; }
        public required string Fingerprint { get; init; }
        public required IdempotencyPayloadStore Store { get; init; }
        public required ILogger Logger { get; init; }

        // The same for a retry of the same request under the same key, even after the stored answer was lost.
        public string RequestId => $"request:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Key}\n{Fingerprint}")))}";

        public void LogUnavailable(Exception exception) => StoreUnavailable(Logger, Call.Operation, exception);
    }
}

internal sealed record ImportIdempotentCall
{
    public required string Operation { get; init; }
    public required Func<Task<string>> ComputeFingerprint { get; init; }
    // Receives the identity a retry of this request shares, or null when the caller sent no key.
    public required Func<string?, Task> Execute { get; init; }
}

internal sealed record ImportIdempotencyReceipt
{
    public required string Fingerprint { get; init; }
    public required int StatusCode { get; init; }
    public string? ContentType { get; init; }
    public required byte[] Body { get; init; }
}

[JsonSerializable(typeof(ImportIdempotencyReceipt))]
internal sealed partial class ImportIdempotencyJsonContext : JsonSerializerContext;
