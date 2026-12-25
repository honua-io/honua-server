// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services.FileGdb;

// The row offsets seen in one table, at one bit per table byte in the parts of the table that hold rows.
internal sealed class GdbRowOffsetSet(long tableLength)
{
    private const int OffsetsPerPage = 64 * 1024;
    private const int BitsPerWord = 64;

    private readonly ulong[]?[] _pages = new ulong[]?[(tableLength / OffsetsPerPage) + 1];

    // False when the offset is already in the set.
    public bool Add(long offset)
    {
        var page = _pages[offset / OffsetsPerPage] ??= new ulong[OffsetsPerPage / BitsPerWord];
        var bitInPage = (int)(offset % OffsetsPerPage);
        ref var word = ref page[bitInPage / BitsPerWord];
        var bit = 1UL << (bitInPage % BitsPerWord);
        var isNew = (word & bit) == 0;
        word |= bit;
        return isNew;
    }
}
