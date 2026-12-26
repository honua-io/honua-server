// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Caching;
using Honua.Protocols.Scene.Models;
using Honua.Scene;
using Honua.Scene.Assets;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.Scene;

// The signature binds the scene id rather than each asset path, because one Cesium session requests thousands of tiles under that scene.
internal sealed class SceneAccessEnvelopeService
{
    private const long MaxClockSkewSeconds = 60;
    private static readonly IReadOnlyList<string> AllowedMethods = new[] { "GET", "HEAD" };

    private static readonly IReadOnlyList<SceneAccessCredentialTransport> DefaultTransports =
    [
        new SceneAccessCredentialTransport(
            Kind: "header",
            Name: BypassOutputCacheOnSceneAccessTokenPolicy.TokenHeader,
            ValueTemplate: "{token}",
            Preferred: true),
        new SceneAccessCredentialTransport(
            Kind: "query",
            Name: BypassOutputCacheOnSceneAccessTokenPolicy.TokenQueryParameter,
            ValueTemplate: "{token}",
            Preferred: false)
    ];

    private readonly TimeProvider _timeProvider;
    private readonly IOptionsMonitor<SceneAccessSigningOptions> _optionsMonitor;

    public SceneAccessEnvelopeService(
        IOptionsMonitor<SceneAccessSigningOptions> optionsMonitor,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(optionsMonitor);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _optionsMonitor = optionsMonitor;
        _timeProvider = timeProvider;
    }

    private sealed class SigningOptionsSnapshot
    {
        public required byte[] PrimaryKey { get; init; }
        public string? PrimaryKeyId { get; init; }
        public byte[]? SecondaryKey { get; init; }
        public string? SecondaryKeyId { get; init; }
        public required TimeSpan Ttl { get; init; }
        public required double RefreshFraction { get; init; }
    }

    private SigningOptionsSnapshot GetCurrentOptions()
    {
        var value = _optionsMonitor.CurrentValue;
        ValidateSigningBounds(value);
        var primaryKey = ReadSigningKeyBytes(value.SigningKey, "SigningKey");
        var secondaryKey = string.IsNullOrEmpty(value.SecondarySigningKey)
            ? null
            : ReadSigningKeyBytes(value.SecondarySigningKey, "SecondarySigningKey");

        return new SigningOptionsSnapshot
        {
            PrimaryKey = primaryKey,
            PrimaryKeyId = NormalizeKeyId(value.KeyId),
            SecondaryKey = secondaryKey,
            SecondaryKeyId = NormalizeKeyId(value.SecondaryKeyId),
            Ttl = TimeSpan.FromMinutes(value.TokenTtlMinutes),
            RefreshFraction = value.RefreshAfterFractionOfTtl,
        };
    }

    private static void ValidateSigningBounds(SceneAccessSigningOptions value)
    {
        if (string.IsNullOrEmpty(value.SigningKey))
        {
            throw new InvalidOperationException(
                "Honua:SceneAccessSigning:SigningKey is required to issue scene access envelopes.");
        }

        if (value.TokenTtlMinutes < SceneAccessSigningOptions.MinTokenTtlMinutes
            || value.TokenTtlMinutes > SceneAccessSigningOptions.MaxTokenTtlMinutes)
        {
            throw new InvalidOperationException(
                $"Honua:SceneAccessSigning:TokenTtlMinutes must be between "
                + $"{SceneAccessSigningOptions.MinTokenTtlMinutes} and "
                + $"{SceneAccessSigningOptions.MaxTokenTtlMinutes} minutes.");
        }

        if (double.IsNaN(value.RefreshAfterFractionOfTtl)
            || value.RefreshAfterFractionOfTtl < 0.0
            || value.RefreshAfterFractionOfTtl > 1.0)
        {
            throw new InvalidOperationException(
                "Honua:SceneAccessSigning:RefreshAfterFractionOfTtl must be between 0.0 and 1.0.");
        }
    }

    private static byte[] ReadSigningKeyBytes(string key, string optionName)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        if (bytes.Length < SceneAccessSigningOptions.MinimumSigningKeyBytes)
        {
            throw new InvalidOperationException(
                $"Honua:SceneAccessSigning:{optionName} must be at least "
                + $"{SceneAccessSigningOptions.MinimumSigningKeyBytes} UTF-8 bytes.");
        }

        return bytes;
    }

    private static string? NormalizeKeyId(string? keyId)
        => string.IsNullOrWhiteSpace(keyId) ? null : keyId.Trim();

    public SceneAccessEnvelope Issue(string sceneId)
        => Issue(new SceneAccessIssueRequest { SceneId = sceneId });

    public SceneAccessEnvelope Issue(string sceneId, string? baseUrl)
        => Issue(new SceneAccessIssueRequest { SceneId = sceneId, BaseUrl = baseUrl });

    public SceneAccessEnvelope Issue(string sceneId, AccessPolicy? accessPolicy, string? baseUrl = null)
        => Issue(new SceneAccessIssueRequest { SceneId = sceneId, AccessPolicy = accessPolicy, BaseUrl = baseUrl });

    public SceneAccessEnvelope Issue(SceneAccessIssueRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.SceneId);

        var current = GetCurrentOptions();

        var now = _timeProvider.GetUtcNow();
        var expiresAt = now + current.Ttl;
        var refreshAfter = now + (current.Ttl * current.RefreshFraction);
        var signatureInput = new EnvelopeSignatureInput
        {
            SceneId = request.SceneId,
            ExpiresAtUnixSeconds = expiresAt.ToUnixTimeSeconds(),
            PolicyFingerprint = ComputePolicyFingerprint(request.AccessPolicy),
            KeyId = current.PrimaryKeyId,
            PrincipalFingerprint = ComputePrincipalFingerprint(request.Principal),
        };
        var token = SignToken(signatureInput, current.PrimaryKey);
        var assetScopes = BuildAssetScopes(request.SceneId, request.BaseUrl);

        return new SceneAccessEnvelope(
            SceneId: request.SceneId,
            Token: token,
            ExpiresAt: expiresAt,
            RefreshAfter: refreshAfter,
            AllowedMethods: AllowedMethods,
            ContractVersion: SceneAccessEnvelope.CurrentContractVersion,
            Transports: DefaultTransports,
            AssetScopes: assetScopes);
    }

    private static IReadOnlyList<SceneAccessAssetScope>? BuildAssetScopes(string sceneId, string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        return
        [
            new SceneAccessAssetScope(
                Scheme: uri.Scheme.ToLowerInvariant(),
                Host: uri.IdnHost.ToLowerInvariant(),
                Port: uri.Port,
                PathPrefix: string.Concat(uri.AbsolutePath.TrimEnd('/'), SceneUrls.SceneAssetPathPrefix(sceneId)))
        ];
    }

    public EnvelopeValidationResult Validate(string rawToken, string requestedSceneId)
        => Validate(new SceneAccessValidationRequest { RawToken = rawToken, RequestedSceneId = requestedSceneId });

    public EnvelopeValidationResult Validate(string rawToken, string requestedSceneId, AccessPolicy? currentAccessPolicy)
        => Validate(new SceneAccessValidationRequest
        {
            RawToken = rawToken,
            RequestedSceneId = requestedSceneId,
            CurrentAccessPolicy = currentAccessPolicy,
        });

    public EnvelopeValidationResult Validate(SceneAccessValidationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Validate current signing options up front so misconfiguration always raises
        // InvalidOperationException (mapped to 500 on issuance and 401 on asset reads).
        var current = GetCurrentOptions();

        if (string.IsNullOrEmpty(request.RawToken) || string.IsNullOrEmpty(request.RequestedSceneId))
        {
            return EnvelopeValidationResult.Tampered;
        }

        if (ParseEnvelope(request.RawToken) is not { } parsed)
        {
            return EnvelopeValidationResult.Tampered;
        }

        // Verify HMAC before checking expiry or scene id so we never reveal
        // anything about a forged payload via a status-code oracle.
        var expectedPolicyFingerprint = ComputePolicyFingerprint(request.CurrentAccessPolicy);
        var expectedPrincipalFingerprint = ComputePrincipalFingerprint(request.CurrentPrincipal);
        var signatureInput = new EnvelopeSignatureInput
        {
            SceneId = parsed.Payload.SceneId,
            ExpiresAtUnixSeconds = parsed.Payload.ExpiresAtUnixSeconds,
            PolicyFingerprint = expectedPolicyFingerprint,
            KeyId = parsed.Payload.KeyId,
            PrincipalFingerprint = parsed.Payload.PrincipalFingerprint,
        };

        if (!VerifyWithConfiguredKeys(signatureInput, parsed.ProvidedHash, current))
        {
            return EnvelopeValidationResult.Tampered;
        }

        if (!string.Equals(parsed.Payload.PolicyFingerprint, expectedPolicyFingerprint, StringComparison.Ordinal))
        {
            return EnvelopeValidationResult.Tampered;
        }

        // When a token is bound to a specific caller identity, reject replays presented
        // alongside a different authenticated identity while still allowing delegated
        // token-only tile requests (e.g. CesiumJS sub-resource fetches).
        if (parsed.Payload.PrincipalFingerprint is not null
            && expectedPrincipalFingerprint is not null
            && !string.Equals(parsed.Payload.PrincipalFingerprint, expectedPrincipalFingerprint, StringComparison.Ordinal))
        {
            return EnvelopeValidationResult.Tampered;
        }

        var nowSeconds = _timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (parsed.Payload.ExpiresAtUnixSeconds <= nowSeconds
            || parsed.Payload.ExpiresAtUnixSeconds - nowSeconds > (SceneAccessSigningOptions.MaxTokenTtlMinutes * 60L) + MaxClockSkewSeconds)
        {
            return EnvelopeValidationResult.Expired;
        }

        if (!string.Equals(parsed.Payload.SceneId, request.RequestedSceneId, StringComparison.Ordinal))
        {
            return EnvelopeValidationResult.WrongScene;
        }

        return EnvelopeValidationResult.Allowed;
    }

    private static bool VerifyWithConfiguredKeys(
        EnvelopeSignatureInput input,
        byte[] providedHash,
        SigningOptionsSnapshot options)
    {
        Span<byte> expectedHash = stackalloc byte[32];
        var primaryMatches = options.PrimaryKeyId is null
            || input.KeyId is null
            || string.Equals(input.KeyId, options.PrimaryKeyId, StringComparison.Ordinal);
        if (primaryMatches
            && TryComputeHash(input, options.PrimaryKey, expectedHash)
            && CryptographicOperations.FixedTimeEquals(expectedHash, providedHash))
        {
            return true;
        }

        if (options.SecondaryKey is not { } secondaryKey)
        {
            return false;
        }

        var secondaryMatches = options.SecondaryKeyId is null
            || input.KeyId is null
            || string.Equals(input.KeyId, options.SecondaryKeyId, StringComparison.Ordinal);
        return secondaryMatches
            && TryComputeHash(input, secondaryKey, expectedHash)
            && CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
    }

    private readonly record struct ParsedEnvelope(
        SceneAccessTokenPayload Payload,
        byte[] ProvidedHash);

    private static ParsedEnvelope? ParseEnvelope(string rawToken)
    {
        // Split at the last '.' so the base64url payload (which never
        // contains '.') is preserved exactly.
        var separatorIndex = rawToken.LastIndexOf('.');
        if (separatorIndex <= 0 || separatorIndex >= rawToken.Length - 1)
        {
            return null;
        }

        var payload = DeserializePayload(rawToken.AsSpan(0, separatorIndex));
        if (payload is null)
        {
            return null;
        }

        return TryDecodeHexLower(rawToken.AsSpan(separatorIndex + 1), out var providedHash)
            ? new ParsedEnvelope(payload, providedHash)
            : null;
    }

    private static SceneAccessTokenPayload? DeserializePayload(ReadOnlySpan<char> payloadSegment)
    {
        if (!TryDecodeBase64Url(payloadSegment, out var payloadBytes))
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize(
                payloadBytes,
                SceneAccessEnvelopeJsonContext.Default.SceneAccessTokenPayload);
            return payload is null || string.IsNullOrEmpty(payload.SceneId) ? null : payload;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string SignToken(EnvelopeSignatureInput signatureInput, byte[] signingKey)
    {
        var payload = new SceneAccessTokenPayload
        {
            SceneId = signatureInput.SceneId,
            ExpiresAtUnixSeconds = signatureInput.ExpiresAtUnixSeconds,
            PolicyFingerprint = signatureInput.PolicyFingerprint,
            KeyId = signatureInput.KeyId,
            PrincipalFingerprint = signatureInput.PrincipalFingerprint,
        };
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(
            payload,
            SceneAccessEnvelopeJsonContext.Default.SceneAccessTokenPayload);

        var encodedPayload = EncodeBase64Url(payloadBytes);

        Span<byte> hash = stackalloc byte[32];
        if (!TryComputeHash(signatureInput, signingKey, hash))
        {
            throw new InvalidOperationException("Failed to compute scene access envelope HMAC.");
        }

        return string.Create(
            encodedPayload.Length + 1 + (hash.Length * 2),
            (encodedPayload, hash: hash.ToArray()),
            static (span, state) =>
            {
                state.encodedPayload.AsSpan().CopyTo(span);
                span[state.encodedPayload.Length] = '.';
                WriteHexLower(state.hash, span[(state.encodedPayload.Length + 1)..]);
            });
    }

    private sealed class EnvelopeSignatureInput
    {
        public required string SceneId { get; init; }
        public required long ExpiresAtUnixSeconds { get; init; }
        public required string PolicyFingerprint { get; init; }
        public string? KeyId { get; init; }
        public string? PrincipalFingerprint { get; init; }
    }

    private static bool TryComputeHash(
        EnvelopeSignatureInput input,
        byte[] signingKey,
        Span<byte> destination)
    {
        // Canonical signing string:
        // "{sceneId}\n{expires}\n{policyFingerprint}" plus optional "\n{kid}\n{principalFingerprint}".
        var includeBinding = input.KeyId is not null || input.PrincipalFingerprint is not null;
        var extra = includeBinding
            ? 1 + Encoding.UTF8.GetByteCount(input.KeyId ?? string.Empty)
                + 1 + Encoding.UTF8.GetByteCount(input.PrincipalFingerprint ?? string.Empty)
            : 0;
        var maxLength = Encoding.UTF8.GetByteCount(input.SceneId) + 1 + 20 + 1
            + Encoding.UTF8.GetByteCount(input.PolicyFingerprint) + extra;
        Span<byte> messageBuffer = maxLength <= 512
            ? stackalloc byte[512]
            : new byte[maxLength];

        var written = Encoding.UTF8.GetBytes(input.SceneId, messageBuffer);
        messageBuffer[written++] = (byte)'\n';

        if (!Utf8Formatter.TryFormat(input.ExpiresAtUnixSeconds, messageBuffer[written..], out var expiresWritten))
        {
            return false;
        }

        written += expiresWritten;
        messageBuffer[written++] = (byte)'\n';
        written += Encoding.UTF8.GetBytes(input.PolicyFingerprint, messageBuffer[written..]);

        if (includeBinding)
        {
            messageBuffer[written++] = (byte)'\n';
            written += Encoding.UTF8.GetBytes(input.KeyId ?? string.Empty, messageBuffer[written..]);
            messageBuffer[written++] = (byte)'\n';
            written += Encoding.UTF8.GetBytes(input.PrincipalFingerprint ?? string.Empty, messageBuffer[written..]);
        }

        return HMACSHA256.TryHashData(signingKey, messageBuffer[..written], destination, out _);
    }

    private static string? ComputePrincipalFingerprint(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var subject = principal.FindFirst("sub")?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst("api_key_id")?.Value
            ?? principal.Identity.Name;
        if (string.IsNullOrWhiteSpace(subject))
        {
            return null;
        }

        var authType = principal.Identity.AuthenticationType ?? string.Empty;
        var canonical = string.Concat(authType, "\n", subject);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string ComputePolicyFingerprint(AccessPolicy? policy)
    {
        if (policy is null)
        {
            return Convert.ToHexStringLower(SHA256.HashData("null"u8));
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("allowAnonymous", policy.AllowAnonymous);
            writer.WriteBoolean("allowAnonymousWrite", policy.AllowAnonymousWrite);
            WriteSortedStringArray(writer, "allowedRoles", policy.AllowedRoles);
            WriteSortedStringArray(writer, "allowedWriteRoles", policy.AllowedWriteRoles);
            if (policy.AdditionalProperties is { Count: > 0 } extra)
            {
                writer.WritePropertyName("additionalProperties");
                writer.WriteStartObject();
                foreach (var entry in extra.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(entry.Key);
                    WriteCanonicalJson(writer, entry.Value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray()));
    }

    private static void WriteSortedStringArray(Utf8JsonWriter writer, string propertyName, string[]? values)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteStartArray();
        if (values is { Length: > 0 })
        {
            foreach (var value in values
                .Where(static item => item is not null)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static item => item, StringComparer.Ordinal))
            {
                writer.WriteStringValue(value);
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteCanonicalJson(Utf8JsonWriter writer, JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonicalJson(writer, property.Value);
            }

            writer.WriteEndObject();
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
            {
                WriteCanonicalJson(writer, item);
            }

            writer.WriteEndArray();
            return;
        }

        element.WriteTo(writer);
    }

    private static string EncodeBase64Url(ReadOnlySpan<byte> bytes)
    {
        var base64 = Convert.ToBase64String(bytes);
        // Strip '=' padding and translate '+' / '/' for URL-safe encoding.
        var trimmedLength = base64.Length;
        while (trimmedLength > 0 && base64[trimmedLength - 1] == '=')
        {
            trimmedLength--;
        }

        return string.Create(trimmedLength, base64, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                var c = source[i];
                span[i] = c switch
                {
                    '+' => '-',
                    '/' => '_',
                    _ => c
                };
            }
        });
    }

    private static bool TryDecodeBase64Url(ReadOnlySpan<char> input, out byte[] decoded)
    {
        decoded = [];
        if (input.IsEmpty)
        {
            return false;
        }

        var paddedLength = input.Length + ((4 - (input.Length % 4)) % 4);
        Span<char> buffer = paddedLength <= 1024 ? stackalloc char[paddedLength] : new char[paddedLength];
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            buffer[i] = c switch
            {
                '-' => '+',
                '_' => '/',
                _ => c
            };
        }
        for (var i = input.Length; i < paddedLength; i++)
        {
            buffer[i] = '=';
        }

        var output = new byte[(paddedLength / 4) * 3];
        if (!Convert.TryFromBase64Chars(buffer, output, out var written))
        {
            return false;
        }

        if (written == output.Length)
        {
            decoded = output;
            return true;
        }

        decoded = output.AsSpan(0, written).ToArray();
        return true;
    }

    private static bool TryDecodeHexLower(ReadOnlySpan<char> input, out byte[] decoded)
    {
        decoded = [];
        if (input.IsEmpty || (input.Length % 2) != 0)
        {
            return false;
        }

        var output = new byte[input.Length / 2];
        for (var i = 0; i < output.Length; i++)
        {
            if (!TryParseHexNibble(input[i * 2], out var high) ||
                !TryParseHexNibble(input[(i * 2) + 1], out var low))
            {
                return false;
            }

            output[i] = (byte)((high << 4) | low);
        }

        decoded = output;
        return true;
    }

    private static bool TryParseHexNibble(char c, out int value)
    {
        switch (c)
        {
            case >= '0' and <= '9':
                value = c - '0';
                return true;
            case >= 'a' and <= 'f':
                value = 10 + (c - 'a');
                return true;
            case >= 'A' and <= 'F':
                value = 10 + (c - 'A');
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static void WriteHexLower(ReadOnlySpan<byte> bytes, Span<char> destination)
    {
        const string Hex = "0123456789abcdef";
        for (var i = 0; i < bytes.Length; i++)
        {
            destination[i * 2] = Hex[bytes[i] >> 4];
            destination[(i * 2) + 1] = Hex[bytes[i] & 0xF];
        }
    }
}

internal sealed class SceneAccessIssueRequest
{
    public required string SceneId { get; init; }
    public AccessPolicy? AccessPolicy { get; init; }
    public string? BaseUrl { get; init; }
    public ClaimsPrincipal? Principal { get; init; }
}

internal sealed class SceneAccessValidationRequest
{
    public required string RawToken { get; init; }
    public required string RequestedSceneId { get; init; }
    public AccessPolicy? CurrentAccessPolicy { get; init; }
    public ClaimsPrincipal? CurrentPrincipal { get; init; }
}
