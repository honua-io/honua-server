// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;

namespace Honua.Db.Postgres.Features.FileImport;

// macOS Finder's "Compress" adds a __MACOSX/ folder of "._" resource forks and .DS_Store folder settings
// next to the real files. None of them is data.
internal static class OperatingSystemArchiveEntries
{
    private const string MacResourceForkFolder = "__MACOSX/";
    private const string MacResourceForkPrefix = "._";
    private const string MacFolderSettings = ".DS_Store";

    internal static bool IsOperatingSystemMetadata(ZipArchiveEntry entry)
    {
        var fullName = entry.FullName.Replace('\\', '/').TrimStart('/');
        return fullName.StartsWith(MacResourceForkFolder, StringComparison.OrdinalIgnoreCase)
            || fullName.Contains('/' + MacResourceForkFolder, StringComparison.OrdinalIgnoreCase)
            || entry.Name.StartsWith(MacResourceForkPrefix, StringComparison.Ordinal)
            || entry.Name.Equals(MacFolderSettings, StringComparison.Ordinal);
    }
}
