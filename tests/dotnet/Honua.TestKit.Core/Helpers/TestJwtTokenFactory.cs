// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Honua.TestKit.Helpers;

public sealed record TestJwtDescriptor
{
    public required string Issuer { get; init; }

    public required string Audience { get; init; }

    public IReadOnlyDictionary<string, object?>? Claims { get; init; }

    public DateTimeOffset? NotBefore { get; init; }

    public DateTimeOffset? Expires { get; init; }

    public DateTimeOffset? IssuedAt { get; init; }

    public string? KeyId { get; init; }

    public TimeProvider? TimeProvider { get; init; }
}

public static class TestJwtTokenFactory
{
    public static string CreateHs256Token(string signingKey, TestJwtDescriptor descriptor)
    {
        ArgumentException.ThrowIfNullOrEmpty(signingKey);
        return CreateHs256Token(Encoding.UTF8.GetBytes(signingKey), descriptor);
    }

    public static string CreateHs256Token(ReadOnlySpan<byte> signingKey, TestJwtDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (signingKey.IsEmpty)
        {
            throw new ArgumentException("Signing key must not be empty.", nameof(signingKey));
        }

        var unsignedToken = BuildUnsignedToken("HS256", descriptor);
        var signature = HMACSHA256.HashData(signingKey, Encoding.ASCII.GetBytes(unsignedToken));
        return $"{unsignedToken}.{Base64UrlEncode(signature)}";
    }

    public static string CreateRs256Token(RSA rsaKey, TestJwtDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(rsaKey);
        ArgumentNullException.ThrowIfNull(descriptor);

        var unsignedToken = BuildUnsignedToken("RS256", descriptor);
        var signature = rsaKey.SignData(Encoding.ASCII.GetBytes(unsignedToken), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{unsignedToken}.{Base64UrlEncode(signature)}";
    }

    private static string BuildUnsignedToken(string algorithm, TestJwtDescriptor descriptor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Audience);

        return $"{EncodeHeader(algorithm, descriptor.KeyId)}.{EncodePayload(descriptor)}";
    }

    private static string EncodeHeader(string algorithm, string? keyId)
    {
        var bytes = WriteJsonObject(writer =>
        {
            writer.WriteString("alg", algorithm);
            writer.WriteString("typ", "JWT");
            if (!string.IsNullOrEmpty(keyId))
            {
                writer.WriteString("kid", keyId);
            }
        });
        return Base64UrlEncode(bytes);
    }

    private static string EncodePayload(TestJwtDescriptor descriptor)
    {
        var now = (descriptor.TimeProvider ?? TimeProvider.System).GetUtcNow();
        var nbf = (descriptor.NotBefore ?? now.AddMinutes(-1)).ToUnixTimeSeconds();
        var iat = (descriptor.IssuedAt ?? now).ToUnixTimeSeconds();
        var exp = (descriptor.Expires ?? now.AddMinutes(5)).ToUnixTimeSeconds();

        var bytes = WriteJsonObject(writer =>
        {
            writer.WriteString("iss", descriptor.Issuer);
            writer.WriteString("aud", descriptor.Audience);
            writer.WriteNumber("iat", iat);
            writer.WriteNumber("nbf", nbf);
            writer.WriteNumber("exp", exp);

            if (descriptor.Claims is null)
            {
                return;
            }

            foreach (var (key, value) in descriptor.Claims)
            {
                WriteClaimValue(writer, key, value);
            }
        });
        return Base64UrlEncode(bytes);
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
