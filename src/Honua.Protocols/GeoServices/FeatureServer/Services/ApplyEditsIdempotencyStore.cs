// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Core.Features.Edit.Receipts;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

// Concurrent applyEdits calls with the same key race on a set-if-absent reservation, and the loser returns 409 instead of committing a second copy.
internal interface IApplyEditsIdempotencyStore
{
    Task<ApplyEditsReplay?> TryGetAsync(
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
}

// The key is scoped to the caller, service, and layer so one caller's key cannot replay another caller's response.
// The request fingerprint is stored with the receipt, not in the key, so a reused key with different edits is refused instead of applied.
internal readonly record struct ApplyEditsIdempotencyScope(
    string ServiceId,
    int LayerId,
    IdempotencyCaller Caller,
    string IdempotencyKey,
    string RequestFingerprint);

internal sealed record ApplyEditsReplay(ApplyEditsResponse Response, bool MatchesRequest);

internal sealed class DistributedApplyEditsIdempotencyStore : IApplyEditsIdempotencyStore
{
    private const string KeyPrefix = "featureserver:applyedits:idem:";

    private const byte ReceiptFormat = 0x02;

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
    {
        _payloads = new IdempotencyPayloadStore(reservations);
        _reservationWindow = reservationWindow is { } window && window > IdempotencyPayloadStore.ReservationWindow
            ? window
            : IdempotencyPayloadStore.ReservationWindow;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }


    public async Task<ApplyEditsReplay?> TryGetAsync(
        ApplyEditsIdempotencyScope scope,
        CancellationToken cancellationToken = default)
    {
        var payload = await _payloads.TryGetAsync(BuildKey(scope), ex => LogUnavailable(scope, ex), cancellationToken)
            .ConfigureAwait(false);
        if (payload is null || Decode(payload) is not { } receipt)
        {
            return null;
        }

        var matchesRequest = string.Equals(receipt.Fingerprint, scope.RequestFingerprint, StringComparison.Ordinal);
        return new ApplyEditsReplay(receipt.Response, matchesRequest);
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
        => [ReceiptFormat, .. Convert.FromHexString(requestFingerprint), .. JsonSerializer.SerializeToUtf8Bytes(response, FeatureServerJsonContext.Default.ApplyEditsResponse)];

    // A payload in any other format is unreadable; the key stays occupied, so the request is refused rather than applied twice.
    private static (string Fingerprint, ApplyEditsResponse Response)? Decode(byte[] payload)
    {
        if (payload.Length <= FingerprintLength + 1 || payload[0] != ReceiptFormat)
        {
            return null;
        }

        try
        {
            var response = JsonSerializer.Deserialize(payload.AsSpan(FingerprintLength + 1), FeatureServerJsonContext.Default.ApplyEditsResponse);
            return response is null
                ? null
                : (Convert.ToHexStringLower(payload.AsSpan(1, FingerprintLength)), response);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// A retry of the same request has the same fingerprint; any change to the edits or the inputs that shape the write does not.
internal static class ApplyEditsRequestFingerprint
{
    public static string Of(ApplyEditsRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("request");
            JsonSerializer.Serialize(writer, request, FeatureServerJsonContext.Default.ApplyEditsRequest);
            writer.WriteString("inSR", request.InSr);
            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }

    public static string Of(IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (name, values) in parameters.OrderBy(static pair => pair.Key.ToUpperInvariant(), StringComparer.Ordinal))
            {
                writer.WriteStartArray(name.ToUpperInvariant());
                foreach (var value in values)
                {
                    writer.WriteStringValue(value);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan));
    }
}

// A caller that derives the edits on the server supplies the fingerprint of its own request, because a retry re-derives edits from rows the first attempt already changed.
internal readonly record struct ApplyEditsIdempotencyChoice(string? Key, string? RequestFingerprint = null);

internal static class ApplyEditsIdempotency
{
    public const string HeaderName = "Idempotency-Key";

    public const int MaxKeyLength = 200;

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
