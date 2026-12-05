// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Services;

// Names read from an uploaded file are quoted back in import errors without control characters and bounded in length.
internal static class ImportMessageText
{
    internal static string Excerpt(string value, int maxLength)
    {
        var printable = new string([.. value.Where(character => !char.IsControl(character))]);
        return printable.Length <= maxLength ? printable : string.Concat(printable.AsSpan(0, maxLength), "...");
    }
}
