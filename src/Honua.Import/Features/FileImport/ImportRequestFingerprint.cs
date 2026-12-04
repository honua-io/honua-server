// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;

namespace Honua.Import.FileImport;

// Two requests have the same fingerprint when they would import the same bytes with the same
// options, however the client framed them (multipart boundary, JSON whitespace or property order).
internal static class ImportRequestFingerprint
{
    private const int ReadBufferSize = 81920;

    public static async Task<string> ComputeAsync(ImportFingerprintSource source, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, value) in source.Options)
        {
            AppendField(hash, name);
            AppendField(hash, value);
        }

        if (source.FilePath is not null)
        {
            await AppendFileAsync(hash, source.FilePath, cancellationToken).ConfigureAwait(false);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // The body stays readable by the handler: it is buffered, hashed in canonical form and rewound.
    public static async Task<string> OfJsonBodyAsync(HttpContext context)
    {
        context.Request.EnableBuffering();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendField(hash, context.Request.QueryString.Value);
        string body;
        using (var reader = new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true))
        {
            body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        }

        try
        {
            AppendField(hash, JobSecurityContextDigest.CanonicalJson(body));
        }
        catch (JsonException)
        {
            AppendField(hash, body);
        }

        context.Request.Body.Position = 0;
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void AppendField(IncrementalHash hash, string? value)
    {
        Span<byte> length = stackalloc byte[sizeof(int)];
        byte[] bytes = value is null ? [] : Encoding.UTF8.GetBytes(value);
        BinaryPrimitives.WriteInt32LittleEndian(length, value is null ? -1 : bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    private static async Task AppendFileAsync(IncrementalHash hash, string path, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            BufferSize = ReadBufferSize,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });
        await AppendStreamAsync(hash, file, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AppendStreamAsync(IncrementalHash hash, Stream stream, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, ReadBufferSize), cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

internal sealed record ImportFingerprintSource
{
    public string? FilePath { get; init; }
    public required (string Name, string? Value)[] Options { get; init; }
}
