// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Honua.TestKit.Helpers;

/// <summary>
/// AOT-safe RFC 7519 JWT builder for tests supporting HS256 and RS256 signing without extra identity packages.
/// </summary>
public static class TestJwtTokenFactory
{
    public static string CreateHs256Token(
        string signingKey,
        string issuer,
        string audience,
        IReadOnlyDictionary<string, object?>? claims = null,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? expires = null,
        DateTimeOffset? issuedAt = null,
        string? keyId = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(signingKey);
        return CreateHs256Token(
            Encoding.UTF8.GetBytes(signingKey),
            issuer,
            audience,
            claims,
            notBefore,
            expires,
            issuedAt,
            keyId,
            timeProvider);
    }

    public static string CreateHs256Token(
        ReadOnlySpan<byte> signingKey,
        string issuer,
        string audience,
        IReadOnlyDictionary<string, object?>? claims = null,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? expires = null,
        DateTimeOffset? issuedAt = null,
        string? keyId = null,
        TimeProvider? timeProvider = null)
    {
        if (signingKey.IsEmpty)
        {
            throw new ArgumentException("Signing key must not be empty.", nameof(signingKey));
        }

        var unsignedToken = BuildUnsignedToken("HS256", issuer, audience, claims, notBefore, expires, issuedAt, keyId, timeProvider);
        var signature = HMACSHA256.HashData(signingKey, Encoding.ASCII.GetBytes(unsignedToken));
        return $"{unsignedToken}.{Base64UrlEncode(signature)}";
    }

    public static string CreateRs256Token(
        RSA rsaKey,
        string issuer,
        string audience,
        IReadOnlyDictionary<string, object?>? claims = null,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? expires = null,
        DateTimeOffset? issuedAt = null,
        string? keyId = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(rsaKey);

        var unsignedToken = BuildUnsignedToken("RS256", issuer, audience, claims, notBefore, expires, issuedAt, keyId, timeProvider);
        var signature = rsaKey.SignData(Encoding.ASCII.GetBytes(unsignedToken), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{unsignedToken}.{Base64UrlEncode(signature)}";
    }

    private static string BuildUnsignedToken(
        string algorithm,
        string issuer,
        string audience,
        IReadOnlyDictionary<string, object?>? claims,
        DateTimeOffset? notBefore,
        DateTimeOffset? expires,
        DateTimeOffset? issuedAt,
        string? keyId,
        TimeProvider? timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(audience);

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var nbf = (notBefore ?? now.AddMinutes(-1)).ToUnixTimeSeconds();
        var iat = (issuedAt ?? now).ToUnixTimeSeconds();
        var exp = (expires ?? now.AddMinutes(5)).ToUnixTimeSeconds();

        var headerBytes = WriteJsonObject(writer =>
        {
            writer.WriteString("alg", algorithm);
            writer.WriteString("typ", "JWT");
            if (!string.IsNullOrEmpty(keyId))
            {
                writer.WriteString("kid", keyId);
            }
        });

        var payloadBytes = WriteJsonObject(writer =>
        {
            writer.WriteString("iss", issuer);
            writer.WriteString("aud", audience);
            writer.WriteNumber("iat", iat);
            writer.WriteNumber("nbf", nbf);
            writer.WriteNumber("exp", exp);

            if (claims is null)
            {
                return;
            }

            foreach (var (key, value) in claims)
            {
                WriteClaimValue(writer, key, value);
            }
        });

        return $"{Base64UrlEncode(headerBytes)}.{Base64UrlEncode(payloadBytes)}";
    }

    private static byte[] WriteJsonObject(Action<Utf8JsonWriter> writeProperties)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static void WriteClaimValue(Utf8JsonWriter writer, string name, object? value)
    {
        writer.WritePropertyName(name);
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case IEnumerable<string> strings:
                writer.WriteStartArray();
                foreach (var item in strings)
                {
                    writer.WriteStringValue(item);
                }

                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    private static string Base64UrlEncode(ReadOnlySpan<byte> bytes) => Base64Url.EncodeToString(bytes);
}
