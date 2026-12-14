// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Services.FileGdb;

internal static class FileGdbReader
{
    private const int MaxListedLayers = 20;
    private const int MaxQuotedLayerNameLength = 80;
    internal const int MaxDiscoveredLayers = 1_024;
    internal const int MaxCatalogIndexEntries = 65_536;

    internal static int? DetectSrid(string gdbPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gdbPath);

        if (!Directory.Exists(gdbPath))
        {
            throw new DirectoryNotFoundException($"File Geodatabase directory not found: {gdbPath}");
        }

        var layers = DiscoverLayers(gdbPath, cancellationToken);
        for (var i = 0; i < layers.Length; i++)
        {
            if (layers[i].Srid > 0)
            {
                return layers[i].Srid;
            }
        }

        return null;
    }

    internal static async IAsyncEnumerable<IFeature> ReadStreamingAsync(
        string gdbPath,
        string? sourceLayer,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gdbPath);

        if (!Directory.Exists(gdbPath))
        {
            throw new DirectoryNotFoundException($"File Geodatabase directory not found: {gdbPath}");
        }

        var layers = DiscoverLayers(gdbPath, cancellationToken);
        if (layers.Length == 0)
        {
            yield break;
        }

        await foreach (var feature in ReadLayerStreamingAsync(gdbPath, ResolveImportLayer(layers, sourceLayer), cancellationToken))
        {
            yield return feature;
        }
    }

    internal static async IAsyncEnumerable<IFeature> ReadLayerStreamingAsync(
        string gdbPath,
        FileGdbLayerInfo layer,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gdbPath);

        if (!Directory.Exists(gdbPath))
        {
            throw new DirectoryNotFoundException($"File Geodatabase directory not found: {gdbPath}");
        }

        var recordIndex = 0;
        // layer.FileNumber is an int formatted as 8 hex digits, so this segment can never be
        // rooted/absolute — Path.Combine cannot silently drop gdbPath here.
        var tablePath = Path.Join(gdbPath, $"a{layer.FileNumber:x8}.gdbtable");

        if (!File.Exists(tablePath))
        {
            yield break;
        }

        GdbTableReader tableReader;
        try
        {
            tableReader = GdbTableReader.Open(tablePath);
        }
        catch (InvalidDataException)
        {
            yield break;
        }
        catch (EndOfStreamException)
        {
            yield break;
        }
        catch (IOException)
        {
            yield break;
        }

        using (tableReader)
        {
            if (tableReader.RowCount == 0)
            {
                yield break;
            }

            var geomDef = tableReader.GetGeometryDef();
            if (geomDef == null)
            {
                yield break;
            }

            // An unresolved spatial reference stays SRID 0 (unknown) rather than defaulting to
            // 4326: GSR WKT without an AUTHORITY node (State Plane, UTM, ...) is resolved by the
            // import service through ICrsDetectionService or an explicit SourceSrid, and a 4326
            // stamp here would silently store projected coordinates as degrees.
            var geometryFactory = new GeometryFactory(new PrecisionModel(), Math.Max(geomDef.Srid, 0));
            var geomReader = new GdbGeometryReader(geometryFactory, geomDef);

            // Find the geometry field index.
            var geomFieldIndex = -1;
            for (var i = 0; i < tableReader.Fields.Count; i++)
            {
                if (tableReader.Fields[i].FieldType == GdbFieldType.Geometry)
                {
                    geomFieldIndex = i;
                    break;
                }
            }

            foreach (var row in tableReader.ReadRows(cancellationToken: cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                IFeature feature;
                try
                {
                    feature = ConvertRowToFeature(row, tableReader.Fields, geomFieldIndex, geomReader);
                }
                catch (NotSupportedException ex)
                {
                    throw new InvalidDataException(BuildUnsupportedGeometryMessage(layer.Name, ex.Message), ex);
                }
                catch (UnreadableGeometryException ex)
                {
                    feature = new UnreadableSourceFeature(recordIndex, ex.Message);
                }

                yield return feature;

                if (++recordIndex % 256 == 0)
                {
                    await Task.Yield();
                }
            }
        }
    }

    // The named feature class when sourceLayer is given; otherwise the only one. The messages are returned to the
    // caller as the import error, so they list the feature classes and say how to choose one.
    internal static FileGdbLayerInfo ResolveImportLayer(IReadOnlyList<FileGdbLayerInfo> layers, string? sourceLayer)
    {
        if (layers.Count == 0)
        {
            throw new InvalidDataException("File Geodatabase does not contain any feature classes.");
        }

        if (!string.IsNullOrWhiteSpace(sourceLayer))
        {
            return layers.FirstOrDefault(layer => string.Equals(layer.Name, sourceLayer.Trim(), StringComparison.OrdinalIgnoreCase)) is { Name: not null } named
                ? named
                : throw new InvalidDataException(
                    $"File Geodatabase has no feature class named '{ImportMessageText.Excerpt(sourceLayer, MaxQuotedLayerNameLength)}'. "
                    + $"Its feature classes are: {ListLayerNames(layers)}. Choose one with sourceLayer.");
        }

        return layers.Count == 1 ? layers[0] : throw new InvalidDataException(BuildMultiLayerImportMessage(layers));
    }

    internal static string BuildMultiLayerImportMessage(IReadOnlyList<FileGdbLayerInfo> layers)
        => $"File Geodatabase contains multiple feature classes ({ListLayerNames(layers)}); choose one with sourceLayer.";

    private static string ListLayerNames(IReadOnlyList<FileGdbLayerInfo> layers)
        => string.Join(", ", layers.Take(MaxListedLayers).Select(layer => ImportMessageText.Excerpt(layer.Name, MaxQuotedLayerNameLength)))
            + (layers.Count > MaxListedLayers ? $" and {layers.Count - MaxListedLayers} more" : string.Empty);

    internal static string BuildUnsupportedGeometryMessage(string layerName, string geometryDescription)
        => $"File Geodatabase feature class '{layerName}' contains {geometryDescription}, which cannot be imported without altering it. Densify curves or convert multipatches to simple features before import.";

    internal static FileGdbLayerInfo[] DiscoverLayers(string gdbPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // "a00000001.gdbtable" is a hardcoded literal, so this segment can never be
        // rooted/absolute — Path.Combine cannot silently drop gdbPath here.
        var catalogPath = Path.Join(gdbPath, "a00000001.gdbtable");
        if (File.Exists(catalogPath))
        {
            var layers = DiscoverLayersFromCatalog(gdbPath, catalogPath, cancellationToken);
            if (layers.Length > 0)
            {
                return layers;
            }
        }

        // Fallback: scan .gdbtable files directly when catalog is unavailable.
        return DiscoverLayersByScan(gdbPath, cancellationToken);
    }

    private static FileGdbLayerInfo[] DiscoverLayersFromCatalog(
        string gdbPath,
        string catalogPath,
        CancellationToken cancellationToken)
    {
        GdbTableReader? catalogReader = null;
        try
        {
            try
            {
                catalogReader = GdbTableReader.Open(catalogPath);
            }
            catch (InvalidDataException)
            {
                return [];
            }

            var layers = new List<FileGdbLayerInfo>();
            var nameField = catalogReader.Fields.FirstOrDefault(
                field => string.Equals(field.Name, "Name", StringComparison.OrdinalIgnoreCase));
            var objectIdField = catalogReader.Fields.FirstOrDefault(field => field.FieldType == GdbFieldType.ObjectId);
            if (nameField is null || objectIdField is null)
            {
                return [];
            }

            // A catalog row's ObjectID names its data file a{objectId:x8}.gdbtable. Deleted rows leave
            // gaps in the ObjectIDs, so the id must come from the row, not from a count of rows read.
            foreach (var row in catalogReader.ReadRows(MaxCatalogIndexEntries, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!row.TryGetValue(nameField.Name, out var nameObj) ||
                    nameObj is not string tableName ||
                    !row.TryGetValue(objectIdField.Name, out var objectIdObj) ||
                    objectIdObj is not int objectId)
                {
                    continue;
                }

                // Skip system catalog tables (GDB_ prefix).
                if (tableName.StartsWith("GDB_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Probe the table file to check if it has a geometry field.
                var fileNumber = objectId;
                // fileNumber is an int formatted as 8 hex digits, so this segment can never be
                // rooted/absolute — Path.Combine cannot silently drop gdbPath here.
                var probeTablePath = Path.Join(gdbPath, $"a{fileNumber:x8}.gdbtable");
                if (!File.Exists(probeTablePath))
                {
                    continue;
                }

                var layerInfo = ProbeTable(probeTablePath, tableName, fileNumber);
                if (layerInfo != null)
                {
                    if (layers.Count >= MaxDiscoveredLayers)
                    {
                        throw new InvalidDataException(
                            $"File Geodatabase exceeds the maximum supported layer count ({MaxDiscoveredLayers}).");
                    }

                    layers.Add(layerInfo.Value);
                }
            }

            return layers.ToArray();
        }
        finally
        {
            catalogReader?.Dispose();
        }
    }

    private static FileGdbLayerInfo[] DiscoverLayersByScan(string gdbPath, CancellationToken cancellationToken)
    {
        var layers = new List<FileGdbLayerInfo>();

        foreach (var tablePath in Directory.GetFiles(gdbPath, "a*.gdbtable"))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileName = Path.GetFileNameWithoutExtension(tablePath);
            if (fileName.Length < 2 || !int.TryParse(fileName[1..], System.Globalization.NumberStyles.HexNumber,
                    null, out var fileNumber))
            {
                continue;
            }

            // Skip system tables (IDs 1-8: catalog, dbtune, spatialrefs, items, itemtypes, etc.)
            if (fileNumber <= 8)
            {
                continue;
            }

            var layerInfo = ProbeTable(tablePath, fileName, fileNumber);
            if (layerInfo != null)
            {
                if (layers.Count >= MaxDiscoveredLayers)
                {
                    throw new InvalidDataException(
                        $"File Geodatabase exceeds the maximum supported layer count ({MaxDiscoveredLayers}).");
                }

                layers.Add(layerInfo.Value);
            }
        }

        return layers.ToArray();
    }

    private static FileGdbLayerInfo? ProbeTable(string tablePath, string tableName, int fileNumber)
    {
        GdbTableReader tableReader;
        try
        {
            tableReader = GdbTableReader.Open(tablePath);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }

        using (tableReader)
        {
            var geomDef = tableReader.GetGeometryDef();
            if (geomDef == null)
            {
                return null;
            }

            return new FileGdbLayerInfo(tableName, tableReader.RowCount, geomDef.Srid, fileNumber, geomDef.WktSpatialReference);
        }
    }

    private static Feature ConvertRowToFeature(
        Dictionary<string, object?> row,
        IReadOnlyList<GdbField> fields,
        int geomFieldIndex,
        GdbGeometryReader geomReader)
    {
        var geometry = geomFieldIndex >= 0 ? ReadRowGeometry(row, fields[geomFieldIndex].Name, geomReader) : null;
        var attributes = new AttributesTable();
        foreach (var field in fields)
        {
            if (field.FieldType == GdbFieldType.Geometry)
            {
                continue;
            }

            if (row.TryGetValue(field.Name, out var value))
            {
                attributes.Add(field.Name, value);
            }
        }

        return new Feature(geometry, attributes);
    }

    private static NtsGeometry? ReadRowGeometry(
        Dictionary<string, object?> row,
        string geomFieldName,
        GdbGeometryReader geomReader)
    {
        if (!row.TryGetValue(geomFieldName, out var geomObj))
        {
            return null;
        }

        if (geomObj is GdbTruncatedGeometry)
        {
            throw new UnreadableGeometryException(GdbTruncatedGeometry.Reason);
        }

        return geomObj is byte[] geomBlob ? geomReader.ReadGeometry(geomBlob) : null;
    }

    internal readonly record struct FileGdbLayerInfo(
        string Name,
        int RowCount,
        int Srid,
        int FileNumber,
        string? SpatialReferenceWkt = null);
}
