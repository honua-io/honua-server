// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Rendering;

public static class RasterColormapCatalog
{
    public const int EntryCount = 256;

    private const int BytesPerEntry = 4;
    private const string ReversedSuffix = "_r";
    private const string ResourcePrefix = "Honua.Core.RasterColormaps.";

    private static readonly Lazy<IReadOnlyDictionary<string, Lazy<byte[]>>> Tables = new(IndexTables);

    public static IReadOnlyList<string> Ids { get; } = Tables.Value.Keys.Order(StringComparer.Ordinal).ToArray();

    public static bool Contains(string? id) => id is not null && Tables.Value.ContainsKey(id.Trim());

    // 256 RGBA entries, or null when no colormap has this id.
    public static ReadOnlyMemory<byte>? Find(string? id)
        => id is not null && Tables.Value.TryGetValue(id.Trim(), out var table) ? (ReadOnlyMemory<byte>?)table.Value : null;

    // A generated table wins over a named ramp with the same id; the ramp stays available to rendering rules.
    private static Dictionary<string, Lazy<byte[]>> IndexTables()
    {
        var assembly = typeof(RasterColormapCatalog).Assembly;
        var tables = new Dictionary<string, Lazy<byte[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in assembly.GetManifestResourceNames().Where(static name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            var id = resource[ResourcePrefix.Length..];
            var table = new Lazy<byte[]>(() => ReadTable(assembly, resource));
            tables.Add(id, table);
            tables.Add(id + ReversedSuffix, new Lazy<byte[]>(() => Reverse(table.Value)));
        }

        foreach (var ramp in NamedColorRamp.SupportedNames)
        {
            tables.TryAdd(ramp.ToLowerInvariant(), new Lazy<byte[]>(() => SampleRamp(ramp)));
        }

        return tables;
    }

    private static byte[] ReadTable(Assembly assembly, string resource)
    {
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Colormap resource '{resource}' is missing.");
        var table = new byte[EntryCount * BytesPerEntry];
        stream.ReadExactly(table);
        return table;
    }

    private static byte[] Reverse(byte[] table)
    {
        var reversed = new byte[table.Length];
        for (var entry = 0; entry < EntryCount; entry++)
        {
            table.AsSpan(entry * BytesPerEntry, BytesPerEntry).CopyTo(reversed.AsSpan((EntryCount - 1 - entry) * BytesPerEntry));
        }

        return reversed;
    }

    private static byte[] SampleRamp(string ramp)
        => NamedColorRamp.TryResolve(ramp, out var colormap)
            ? RasterColormapInterpolator.Sample(colormap)
            : throw new InvalidOperationException($"Colour ramp '{ramp}' is not defined.");
}
