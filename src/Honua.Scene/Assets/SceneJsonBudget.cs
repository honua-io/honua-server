// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Scene.Assets;

// The JSON that one operation on a scene may parse. Tokens are counted before a
// document is built, because they decide its memory.
internal sealed class SceneJsonBudget(CancellationToken cancellationToken)
{
    public const int MaxFileMebibytes = 32;

    public const int MaxFileBytes = MaxFileMebibytes * 1024 * 1024;

    public const int MaxTokens = 2_000_000;

    private const int TokensPerCancellationCheck = 4096;

    private static readonly JsonReaderOptions CountingOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = int.MaxValue,
    };

    private int _tokens;

    public static byte[] ReadFile(string path)
    {
        using var stream = File.OpenRead(path);
        var utf8Json = Allocate(stream.Length);
        stream.ReadExactly(utf8Json);
        return utf8Json;
    }

    public static async Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var utf8Json = Allocate(stream.Length);
        await stream.ReadExactlyAsync(utf8Json, cancellationToken).ConfigureAwait(false);
        return utf8Json;
    }

    public JsonDocument Parse(ReadOnlyMemory<byte> utf8Json) => JsonDocument.Parse(Admit(utf8Json));

    // Returns the JSON without its byte order mark once it is within the limit.
    public ReadOnlyMemory<byte> Admit(ReadOnlyMemory<byte> utf8Json)
    {
        var json = WithoutByteOrderMark(utf8Json);
        Spend(json.Span);
        return json;
    }

    private void Spend(ReadOnlySpan<byte> utf8Json)
    {
        var reader = new Utf8JsonReader(utf8Json, CountingOptions);
        while (reader.Read())
        {
            _tokens++;
            if (_tokens > MaxTokens)
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                    $"The JSON of a scene can hold at most {MaxTokens:N0} names, values and brackets."));
            }

            if (_tokens % TokensPerCancellationCheck == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static byte[] Allocate(long fileLength)
        => fileLength <= MaxFileBytes
            ? new byte[fileLength]
            : throw new InvalidDataException($"A JSON file of a scene can hold at most {MaxFileMebibytes} MiB.");

    private static ReadOnlyMemory<byte> WithoutByteOrderMark(ReadOnlyMemory<byte> utf8Json)
        => utf8Json.Span.StartsWith("\uFEFF"u8) ? utf8Json[3..] : utf8Json;
}
