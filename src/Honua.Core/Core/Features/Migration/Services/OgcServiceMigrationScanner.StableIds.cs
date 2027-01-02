// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcServiceMigrationScanner
{
    private static string ToStableId(string value)
        => MigrationStableIds.Slugify(value);

    private static Func<string, string> CreateStableIdResolver(IEnumerable<string> rawIdentifiers)
        => MigrationStableIds.CreateResolver(rawIdentifiers);

    private static Func<string, string> CreateWmtsTileMatrixSetIdResolver(
        XElement[] tileMatrixSets,
        XElement[] layers)
        => CreateStableIdResolver(
            tileMatrixSets.Select(static element => ChildValue(element, "Identifier") ?? "unknown")
                .Concat(layers.SelectMany(static layer => Descendants(layer, "TileMatrixSet")
                    .Select(static element => element.Value.Trim())
                    .Where(static value => value.Length > 0))));
}
