// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;

namespace Honua.FileStorage;

// The storage key a session row keeps for one staged object: the object's name under its session prefix
// and the ETag it had when written, so a read never returns content that replaced it.
internal readonly partial record struct S3StagedObjectKey(string Name, string ETag)
{
    private const char Separator = '@';

    public string QuotedETag => $"\"{ETag}\"";

    public static string NewName(string kind) => string.Create(CultureInfo.InvariantCulture, $"{kind}.{Guid.NewGuid():N}");

    public static string PartName(int partNumber) => NewName(string.Create(CultureInfo.InvariantCulture, $"part-{partNumber}"));

    // An ETag the key cannot carry is treated like any other storage fault.
    public static S3StagedObjectKey Written(string name, string? etag)
    {
        var key = new S3StagedObjectKey(name, etag?.Trim('"') ?? string.Empty);
        return StorageKeyPattern().IsMatch(key.Format()) ? key : throw new IOException("The storage service returned no usable ETag.");
    }

    public static S3StagedObjectKey Parse(string storageKey)
    {
        ArgumentNullException.ThrowIfNull(storageKey);
        var match = StorageKeyPattern().Match(storageKey);
        return match.Success
            ? new S3StagedObjectKey(match.Groups["name"].Value, match.Groups["etag"].Value)
            : throw new ArgumentException("The storage key is not a staged content name.", nameof(storageKey));
    }

    public string Format() => Name + Separator + ETag;

    [GeneratedRegex(
        @"^(?<name>(?:part-[1-9][0-9]{0,4}|content)\.[0-9a-f]{32})@(?<etag>[A-Za-z0-9-]{1,64})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex StorageKeyPattern();
}
