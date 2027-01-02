// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Features.Edit.Receipts;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// Concurrent applyEdits calls with the same key race on a set-if-absent reservation, and the loser returns 409 instead of committing a second copy.
internal interface IApplyEditsIdempotencyStore
{
    Task<ApplyEditsReceipt?> TryGetAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default);

    // The reservation token is unique to this reservation, so a request whose window lapsed cannot delete the reservation that belongs to someone else.
    Task<string?> TryReserveAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default);

    // The receipt is written only while this request still owns the key, and a store failure is reported as not recorded so it cannot fail an edit that already committed.
    Task<bool> SetAsync(
        ApplyEditsIdempotencyScope scope,
        string reservationToken,
        ApplyEditsResponse response,
        CancellationToken cancellationToken = default);

    // Release runs only for a known no-write, compares and deletes this token alone, and takes no cancellation token so a cancelled owner can still free its key; an ambiguous post-dispatch failure stays held because the rows may have committed.
    Task ReleaseAsync(ApplyEditsIdempotencyScope scope, string reservationToken);

    // Null when this store has no receipt that can be committed together with an edit.
    EditReceiptClaim? ClaimReceipt(ApplyEditsIdempotencyScope scope, string reservationToken) => null;

    Task<CalculateIdempotencyReceipt?> TryGetCalculateAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
        => Task.FromResult<CalculateIdempotencyReceipt?>(null);

    Task<bool> SetCalculateAsync(
        ApplyEditsIdempotencyScope scope,
        string reservationToken,
        CalculateResponse response,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    Task<ServiceApplyEditsReceipt?> TryGetServiceEditsAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
        => Task.FromResult<ServiceApplyEditsReceipt?>(null);

    Task<bool> SetServiceEditsAsync(
        ApplyEditsIdempotencyScope scope,
        string reservationToken,
        ServiceLayerEditResult[] response,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    Task<AppendIdempotencyReceipt?> TryGetAppendAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
        => Task.FromResult<AppendIdempotencyReceipt?>(null);

    Task<bool> SetAppendAsync(
        ApplyEditsIdempotencyScope scope,
        string reservationToken,
        AppendResponse response,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}

// The key is scoped to the caller, service, and layer so one caller's key cannot replay another caller's response.
// The request fingerprint is stored with the receipt, not in the key, so a reused key with different edits is refused instead of applied.
internal readonly record struct ApplyEditsIdempotencyScope(
    string ServiceId,
    int LayerId,
    IdempotencyCaller Caller,
    ApplyEditsRequestIdentity Request)
{
    public string IdempotencyKey => Request.IdempotencyKey;

    public string RequestFingerprint => Request.Fingerprint;
}

internal readonly record struct ApplyEditsRequestIdentity(string IdempotencyKey, string Fingerprint);

internal sealed record ApplyEditsReceipt(ApplyEditsResponse Response, string RequestFingerprint)
{
    public bool IsFor(ApplyEditsIdempotencyScope scope)
        => string.Equals(RequestFingerprint, scope.RequestFingerprint, StringComparison.Ordinal);
}

internal sealed record CalculateIdempotencyReceipt(CalculateResponse Response, string RequestFingerprint)
{
    public bool IsFor(ApplyEditsIdempotencyScope scope)
        => string.Equals(RequestFingerprint, scope.RequestFingerprint, StringComparison.Ordinal);
}

internal sealed record ServiceApplyEditsReceipt(ServiceLayerEditResult[] Response, string RequestFingerprint)
{
    public bool IsFor(ApplyEditsIdempotencyScope scope)
        => string.Equals(RequestFingerprint, scope.RequestFingerprint, StringComparison.Ordinal);
}

internal sealed record AppendIdempotencyReceipt(AppendResponse Response, string RequestFingerprint)
{
    public bool IsFor(ApplyEditsIdempotencyScope scope)
        => string.Equals(RequestFingerprint, scope.RequestFingerprint, StringComparison.Ordinal);
}

internal sealed class DistributedApplyEditsIdempotencyStore : IApplyEditsIdempotencyStore
{
    private const string KeyPrefix = "featureserver:applyedits:idem:";

    private const byte ReceiptFormat = 0x02;

    private const byte CalculateReceiptFormat = 0x03;

    private const byte ServiceApplyEditsReceiptFormat = 0x04;

    private const byte AppendReceiptFormat = 0x05;

    private const int FingerprintLength = 32;

    internal static readonly TimeSpan DedupeWindow = IdempotencyPayloadStore.DedupeWindow;

    // A configured request timeout can stretch the reservation past the default window.
    internal static readonly TimeSpan ReservationWindow = IdempotencyPayloadStore.ReservationWindow;

    // The grace margin covers work that still finishes after the request timeout token fires.
    private static readonly TimeSpan ReservationGrace = TimeSpan.FromSeconds(30);

    private readonly IdempotencyPayloadStore _payloads;
    private readonly TimeSpan _reservationWindow;
    private readonly ILogger<DistributedApplyEditsIdempotencyStore> _logger;

    public DistributedApplyEditsIdempotencyStore(
        IIdempotencyReservationStore reservations,
        ILogger<DistributedApplyEditsIdempotencyStore> logger,
        TimeSpan? reservationWindow = null)
        : this(new IdempotencyPayloadStore(reservations), logger, reservationWindow)
    {
    }

    public DistributedApplyEditsIdempotencyStore(
        IdempotencyPayloadStore payloads,
        ILogger<DistributedApplyEditsIdempotencyStore> logger,
        TimeSpan? reservationWindow = null)
    {
        _payloads = payloads;
        _reservationWindow = reservationWindow is { } window && window > IdempotencyPayloadStore.ReservationWindow
            ? window
            : IdempotencyPayloadStore.ReservationWindow;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public EditReceiptClaim ClaimReceipt(ApplyEditsIdempotencyScope scope, string reservationToken)
        => new(_payloads, new IdempotencyReservation(BuildKey(scope), reservationToken))
        {
            RequestFingerprint = scope.RequestFingerprint,
            OnStoreUnavailable = ex => LogUnavailable(scope, ex)
        };

    public async Task<ApplyEditsReceipt?> TryGetAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
    {
        var payload = await _payloads.TryGetAsync(BuildKey(scope), ex => LogUnavailable(scope, ex), cancellationToken)
            .ConfigureAwait(false);
        return payload is null ? null : Decode(payload);
    }

    // The reservation window is the timeout plus the grace margin and is never shorter than the default, because an expired reservation during the edit would let a retry run concurrently.
    internal static TimeSpan ReservationWindowFor(TimeSpan requestTimeout)
    {
        var window = requestTimeout + ReservationGrace;
        return window > IdempotencyPayloadStore.ReservationWindow ? window : IdempotencyPayloadStore.ReservationWindow;
    }

    public Task<string?> TryReserveAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
        => _payloads.TryReserveAsync(new IdempotencyReservationRequest(BuildKey(scope), _reservationWindow), ex => LogUnavailable(scope, ex), cancellationToken);

    public Task<bool> SetAsync(
        ApplyEditsIdempotencyScope scope,
        string reservationToken,
        ApplyEditsResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrEmpty(reservationToken);
        return _payloads.SetIfAbsentOrOwnedAsync(
            new IdempotencyReceiptWrite(new IdempotencyReservation(BuildKey(scope), reservationToken), Encode(scope.RequestFingerprint, response)),
            ex => LogUnavailable(scope, ex),
            cancellationToken);
    }

    public Task ReleaseAsync(ApplyEditsIdempotencyScope scope, string reservationToken)
        => _payloads.ReleaseAsync(new IdempotencyReservation(BuildKey(scope), reservationToken), ex => LogUnavailable(scope, ex));

    public async Task<CalculateIdempotencyReceipt?> TryGetCalculateAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
    {
        var payload = await _payloads.TryGetAsync(BuildKey(scope), ex => LogUnavailable(scope, ex), cancellationToken)
            .ConfigureAwait(false);
        return payload is null
            ? null
            : DecodePayload(
                payload,
                CalculateReceiptFormat,
                FeatureServerJsonContext.Default.CalculateResponse,
                static (response, fingerprint) => new CalculateIdempotencyReceipt(response, fingerprint),
                static () => new CalculateIdempotencyReceipt(new CalculateResponse(), string.Empty));
    }

    public Task<bool> SetCalculateAsync(
        ApplyEditsIdempotencyScope scope,
        string reservationToken,
        CalculateResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrEmpty(reservationToken);
        return _payloads.SetIfAbsentOrOwnedAsync(
            new IdempotencyReceiptWrite(
                new IdempotencyReservation(BuildKey(scope), reservationToken),
                EncodeCalculate(scope.RequestFingerprint, response)),
            ex => LogUnavailable(scope, ex),
            cancellationToken);
    }

    public async Task<ServiceApplyEditsReceipt?> TryGetServiceEditsAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
    {
        var payload = await _payloads.TryGetAsync(BuildKey(scope), ex => LogUnavailable(scope, ex), cancellationToken)
            .ConfigureAwait(false);
        return payload is null
            ? null
            : DecodePayload(
                payload,
                ServiceApplyEditsReceiptFormat,
                FeatureServerJsonContext.Default.ServiceLayerEditResultArray,
                static (response, fingerprint) => new ServiceApplyEditsReceipt(response, fingerprint),
                static () => new ServiceApplyEditsReceipt([], string.Empty));
    }

    public Task<bool> SetServiceEditsAsync(
        ApplyEditsIdempotencyScope scope,
        string reservationToken,
        ServiceLayerEditResult[] response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrEmpty(reservationToken);
        return _payloads.SetIfAbsentOrOwnedAsync(
            new IdempotencyReceiptWrite(
                new IdempotencyReservation(BuildKey(scope), reservationToken),
                EncodeServiceEdits(scope.RequestFingerprint, response)),
            ex => LogUnavailable(scope, ex),
            cancellationToken);
    }

    public async Task<AppendIdempotencyReceipt?> TryGetAppendAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
    {
        var payload = await _payloads.TryGetAsync(BuildKey(scope), ex => LogUnavailable(scope, ex), cancellationToken)
            .ConfigureAwait(false);
        return payload is null
            ? null
            : DecodePayload(
                payload,
                AppendReceiptFormat,
                FeatureServerJsonContext.Default.AppendResponse,
                static (response, fingerprint) => new AppendIdempotencyReceipt(response, fingerprint),
                static () => new AppendIdempotencyReceipt(new AppendResponse(), string.Empty));
    }

    public Task<bool> SetAppendAsync(
        ApplyEditsIdempotencyScope scope,
        string reservationToken,
        AppendResponse response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrEmpty(reservationToken);
        return _payloads.SetIfAbsentOrOwnedAsync(
            new IdempotencyReceiptWrite(
                new IdempotencyReservation(BuildKey(scope), reservationToken),
                EncodeAppend(scope.RequestFingerprint, response)),
            ex => LogUnavailable(scope, ex),
            cancellationToken);
    }

    private void LogUnavailable(ApplyEditsIdempotencyScope scope, Exception exception)
        => FeatureServerLog.ApplyEditsIdempotencyStoreUnavailable(_logger, scope.ServiceId, scope.LayerId, exception);

    private static string BuildKey(ApplyEditsIdempotencyScope scope)
        => string.Concat(
            KeyPrefix,
            scope.ServiceId,
            ":",
            scope.LayerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ":",
            scope.Caller.Fingerprint(),
            ":",
            scope.IdempotencyKey);

    internal static byte[] Encode(string requestFingerprint, ApplyEditsResponse response)
        => EncodePayload(ReceiptFormat, requestFingerprint, response, FeatureServerJsonContext.Default.ApplyEditsResponse);

    internal static byte[] EncodeCalculate(string requestFingerprint, CalculateResponse response)
        => EncodePayload(CalculateReceiptFormat, requestFingerprint, response, FeatureServerJsonContext.Default.CalculateResponse);

    internal static byte[] EncodeServiceEdits(string requestFingerprint, ServiceLayerEditResult[] response)
        => EncodePayload(ServiceApplyEditsReceiptFormat, requestFingerprint, response, FeatureServerJsonContext.Default.ServiceLayerEditResultArray);

    internal static byte[] EncodeAppend(string requestFingerprint, AppendResponse response)
        => EncodePayload(AppendReceiptFormat, requestFingerprint, response, FeatureServerJsonContext.Default.AppendResponse);

    private static byte[] EncodePayload<T>(byte format, string requestFingerprint, T response, JsonTypeInfo<T> typeInfo)
        => [format, .. Convert.FromHexString(requestFingerprint), .. JsonSerializer.SerializeToUtf8Bytes(response, typeInfo)];

    // A payload in any other format is unreadable; the key stays occupied, so the request is refused rather than applied twice.
    private static ApplyEditsReceipt? Decode(byte[] payload)
        => DecodePayload(
            payload,
            ReceiptFormat,
            FeatureServerJsonContext.Default.ApplyEditsResponse,
            static (response, fingerprint) => new ApplyEditsReceipt(response, fingerprint),
            static () => new ApplyEditsReceipt(new ApplyEditsResponse(), string.Empty));

    private static bool IsKnownReceiptFormat(byte format)
        => format is ReceiptFormat or CalculateReceiptFormat or ServiceApplyEditsReceiptFormat or AppendReceiptFormat;

    private static TReceipt? DecodePayload<T, TReceipt>(
        byte[] payload,
        byte expectedFormat,
        JsonTypeInfo<T> typeInfo,
        Func<T, string, TReceipt> createReceipt,
        Func<TReceipt> createCrossFormatMismatch)
        where T : class
        where TReceipt : class
    {
        if (payload.Length <= FingerprintLength + 1 || !IsKnownReceiptFormat(payload[0]))
        {
            return null;
        }

        if (payload[0] != expectedFormat)
        {
            return createCrossFormatMismatch();
        }

        try
        {
            var response = JsonSerializer.Deserialize(payload.AsSpan(FingerprintLength + 1), typeInfo);
            return response is null
                ? null
                : createReceipt(response, Convert.ToHexStringLower(payload.AsSpan(1, FingerprintLength)));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// A caller that derives the edits on the server supplies the fingerprint of its own request, because a retry re-derives edits from rows the first attempt already changed.
internal readonly record struct ApplyEditsIdempotencyChoice(string? Key, string? RequestFingerprint = null)
{
    // Supplied by a caller that holds its own key for these edits.
    public EditWriteOutcome? WriteOutcome { get; init; }
}

// A mutable holder, not a return value, records that rows may already be committed when rollbackOnFailure=false throws, and that signal decides whether the idempotency reservation is released.
internal sealed class EditWriteOutcome
{
    public bool MayHaveCommitted { get; set; }

    public bool StoppedByUnavailableDatabase { get; set; }

    // Set when the edits were refused because another request holds or has used the key.
    public bool KeyConflict { get; set; }

    // Supplied by a caller that holds its own key: its answer is committed together with these edits.
    public EditReceipt? Receipt { get; set; }
}

internal static class ApplyEditsIdempotency
{
    public const string HeaderName = "Idempotency-Key";

    public const int MaxKeyLength = 200;

    public const string ReusedKeyConflictMessage =
        "The Idempotency-Key was already used for a different request. Send new edits with a new Idempotency-Key.";

    public const string ConcurrentRequestConflictMessage =
        "An earlier request with the same Idempotency-Key is still being processed, or its outcome is not known. Retry after a brief delay; if the conflict stays, query the layer before you send the edits with a new key.";

    public static bool TryResolveKey(HttpContext httpContext, out string? key, out string? error)
    {
        key = null;
        error = null;

        if (!httpContext.Request.Headers.TryGetValue(HeaderName, out var values))
        {
            return true;
        }

        return TryValidateKey(values.Count > 0 ? values[0] : null, $"{HeaderName} header", out key, out error);
    }

    // Binds the header key to the client's request when the server derives the edits from it, so a retry that derives different edits still replays.
    public static ApplyEditsIdempotencyChoice? ForDerivedEdits(HttpContext httpContext, Func<string> clientRequestFingerprint)
        => TryResolveKey(httpContext, out var key, out _) && key is not null
            ? new ApplyEditsIdempotencyChoice(key, clientRequestFingerprint())
            : null;

    public static bool TryValidateKey(string? raw, string label, out string? key, out string? error)
    {
        key = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"{label} must not be empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxKeyLength)
        {
            error = $"{label} must be at most {MaxKeyLength} characters.";
            return false;
        }

        if (trimmed.Any(char.IsControl))
        {
            error = $"{label} must not contain control characters.";
            return false;
        }

        key = trimmed;
        return true;
    }
}
