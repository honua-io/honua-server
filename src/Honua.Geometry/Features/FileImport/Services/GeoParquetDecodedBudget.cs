// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

// Dictionary and run-length encoding let one stored value stand for many rows, so the values handed to the import
// are counted for the whole file, by the same size and compression limits that apply to an archive.
internal sealed class GeoParquetDecodedBudget(ImportLimits limits, long fileBytes)
{
    private readonly long _maxBytes = limits.MaxArchiveExtractedBytes > 0
        ? Math.Max(limits.MaxArchiveExtractedBytes, (long)(fileBytes * (double)limits.MaxArchiveCompressionRatio))
        : long.MaxValue;

    private long _bytes;

    public void Add(object? value)
    {
        _bytes += value switch
        {
            byte[] binary => binary.Length,
            string text => text.Length,
            _ => 0
        };
        if (_bytes > _maxBytes)
        {
            throw new InvalidDataException(string.Create(
                CultureInfo.InvariantCulture,
                $"The GeoParquet file's decoded values exceed the import limit of {_maxBytes:N0} bytes. Split the file into smaller files."));
        }
    }
}
