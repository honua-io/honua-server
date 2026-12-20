// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using Honua.Core.Configuration;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Helpers;

internal static class RequestBodySizeGuard
{
    private const int BufferSize = 81920;
    private const string PayloadTooLargeMessage = "Request payload is too large.";

    public readonly record struct TextReadResult(
        bool TooLarge,
        string? Body,
        IResult? ErrorResult);

    public readonly record struct BytesReadResult
    {
        public bool TooLarge { get; init; }

        public byte[]? Body { get; init; }

        public IResult? ErrorResult { get; init; }

        public static BytesReadResult Ok(byte[] body)
            => new() { Body = body };

        public static BytesReadResult LimitExceeded(IResult errorResult)
            => new() { TooLarge = true, ErrorResult = errorResult };
    }

    public static long ResolveMaxBodyBytes(IOptions<LimitsOptions> limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return limits.Value.MaxUploadSizeBytes > 0
            ? limits.Value.MaxUploadSizeBytes
            : 100 * 1024 * 1024;
    }

    public static long ResolveMaxBodyBytes(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ResolveMaxBodyBytes(context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>());
    }

    public static IResult? RejectIfDeclaredTooLarge(HttpContext context, long maxBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.ContentLength > maxBodyBytes
            ? StandardErrorHelpers.CreatePayloadTooLarge(context, PayloadTooLargeMessage)
            : null;
    }

    public static async Task<BytesReadResult> ReadBytesAsync(
        HttpContext context,
        long maxBodyBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var declaredTooLarge = RejectIfDeclaredTooLarge(context, maxBodyBytes);
        if (declaredTooLarge != null)
        {
            return BytesReadResult.LimitExceeded(declaredTooLarge);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            await using var output = new MemoryStream();
            while (true)
            {
                var read = await context.Request.Body
                    .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (output.Length + read > maxBodyBytes)
                {
                    return BytesReadResult.LimitExceeded(
                        StandardErrorHelpers.CreatePayloadTooLarge(context, PayloadTooLargeMessage));
                }

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return BytesReadResult.Ok(output.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<TextReadResult> ReadUtf8TextAsync(
        HttpContext context,
        long maxBodyBytes,
        CancellationToken cancellationToken)
    {
        var bytesResult = await ReadBytesAsync(context, maxBodyBytes, cancellationToken).ConfigureAwait(false);
        return bytesResult.TooLarge
            ? new TextReadResult(true, null, bytesResult.ErrorResult)
            : new TextReadResult(false, Encoding.UTF8.GetString(bytesResult.Body ?? []), null);
    }
}

internal sealed class RequestBodyTooLargeException : Exception
{
    public RequestBodyTooLargeException()
        : base("Request payload is too large.")
    {
    }

    public RequestBodyTooLargeException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
