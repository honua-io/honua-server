// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Honua.Db.Postgres.Features.FileImport;

// The keys seen so far in one file. Each is kept as 128 bits of its SHA-256 digest, so a key costs the same memory
// whatever its length and two different keys are never taken for the same one.
internal sealed class SeenImportKeys(int maxKeys = SeenImportKeys.MaxKeys)
{
    // About 340 MB of digests.
    internal const int MaxKeys = 10_000_000;

    private readonly HashSet<KeyDigest> _digests = [];

    // False when the key was seen before.
    public bool Add(string key)
    {
        if (!_digests.Add(KeyDigest.Of(key)))
        {
            return false;
        }

        return _digests.Count <= maxKeys
            ? true
            : throw new InvalidDataException(string.Create(
                CultureInfo.InvariantCulture,
                $"The file has more than {maxKeys:N0} rows, the most an import with a key field accepts. Split the file and import the parts one after another."));
    }

    private readonly record struct KeyDigest(ulong High, ulong Low)
    {
        public static KeyDigest Of(string key)
        {
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(Encoding.UTF8.GetBytes(key), digest);
            return new KeyDigest(BinaryPrimitives.ReadUInt64BigEndian(digest), BinaryPrimitives.ReadUInt64BigEndian(digest[8..]));
        }
    }
}
