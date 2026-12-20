// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Globalization;
using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Services;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Utilities;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Dbf.Fields;
using NetTopologySuite.IO.Esri.Dbf;
using NetTopologySuite.IO.Esri.Shapefiles.Writers;
using Feature = Honua.Core.Features.FeatureStore.Domain.Feature;

namespace Honua.Io.Export.Writers;

internal static class ShapefileExportWriter
{
    private const int MaxDbfFieldNameLength = 10;
    private const int MaxDbfFieldCount = 255;
    private const string RefusalLead = "Shapefile export cannot write this layer";

    public static async Task<ShapefileWriteResult> WriteAsync(
        Stream output,
        IAsyncEnumerable<Feature> features,
        ExportField[] fields,
        ExportGeometryType geometryType,
        string? prjWkt,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (geometryType is ExportGeometryType.GeometryCollection or ExportGeometryType.Mixed)
        {
            throw new InvalidOperationException(
                "Shapefile format does not support mixed geometry types (GeometryCollection).");
        }

        // "honua-export" is a compile-time relative literal and Guid.NewGuid().ToString("N")
        // is a fixed-format hex string (no separators, never rooted), so this combine cannot
        // silently drop Path.GetTempPath().
        var scratchDir = Path.Join(Path.GetTempPath(), "honua-export", Guid.NewGuid().ToString("N"));
        ExportScratch.Create(scratchDir);

        try
        {
            // "export.shp" is a compile-time relative literal, so it cannot be rooted.
            var shpPath = Path.Join(scratchDir, "export.shp");
            var warnings = new List<string>();

            // Build DBF field name mappings (unique and <=10 chars)
            var dbfFieldMap = BuildDbfFieldMap(fields, warnings);
            var run = new ShapefileRun(shpPath, BuildDbfFields(fields, dbfFieldMap), new ShapefileDbfRowWriter(fields, dbfFieldMap))
            {
                GeometryType = geometryType
            };
            var writtenCount = await WriteRowsAsync(run, features, cancellationToken).ConfigureAwait(false);

            if (writtenCount == 0 && geometryType != ExportGeometryType.None)
            {
                FinalizeEmptyShapeHeader(shpPath);
                FinalizeEmptyShapeHeader(Path.ChangeExtension(shpPath, ".shx"));
            }

            warnings.AddRange(run.RowWriter.LossWarnings());
            if (warnings.Count > 0)
            {
                await File.WriteAllLinesAsync(Path.Join(scratchDir, "export-warnings.txt"),
                    warnings, cancellationToken).ConfigureAwait(false);
            }

            // Write .prj file if CRS WKT available
            if (!string.IsNullOrEmpty(prjWkt) && geometryType != ExportGeometryType.None)
            {
                var prjPath = Path.ChangeExtension(shpPath, ".prj");
                await File.WriteAllTextAsync(prjPath, prjWkt, cancellationToken).ConfigureAwait(false);
            }

            // Create ZIP archive to temp file to avoid sync I/O on response body.
            // "export.zip" is a compile-time relative literal, so it cannot be rooted.
            var zipPath = Path.Join(scratchDir, "export.zip");
            {
                await using var zipStream = File.Create(zipPath);
                using var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false);
                foreach (var file in Directory.EnumerateFiles(scratchDir).Where(file => file != zipPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = zip.CreateEntry(Path.GetFileName(file), CompressionLevel.Optimal);
                    await using var entryStream = entry.Open();
                    await using var fileStream = File.OpenRead(file);
                    await fileStream.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
                }
            }

            // Stream ZIP file to output asynchronously
            await using var outputZip = File.OpenRead(zipPath);
            await outputZip.CopyToAsync(output, cancellationToken).ConfigureAwait(false);

            return new ShapefileWriteResult(writtenCount, 0, warnings);
        }
        finally
        {
            // Intentionally generic: best-effort scratch-directory cleanup that must not
            // mask the write result (success or failure) above it; log and move on.
            try { Directory.Delete(scratchDir, recursive: true); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ExportLog.ScratchDirectoryCleanupFailed(logger, scratchDir, ex);
            }
        }
    }

    private static async Task<int> WriteRowsAsync(
        ShapefileRun run, IAsyncEnumerable<Feature> features, CancellationToken cancellationToken)
    {
        if (run.DbfFields.Length > MaxDbfFieldCount)
        {
            throw new ShapefileExportRefusedException(
                $"{RefusalLead}: it has {run.DbfFields.Length} attribute columns and a Shapefile holds at most {MaxDbfFieldCount}.");
        }

        if (run.GeometryType == ExportGeometryType.None)
        {
            return await WriteAttributeTableAsync(run, features, cancellationToken).ConfigureAwait(false);
        }

        var spool = await SpoolRowsAsync(run, features, cancellationToken).ConfigureAwait(false);
        return WriteShapes(run, spool, cancellationToken);
    }

    // The DBF library reports a layout or a value it cannot hold as an ArgumentException whose text
    // can quote the value. The refusal is written here from the field and its width; the library's
    // exception stays the inner exception, for the server log only. Failures reading the source are
    // not wrapped, so they keep their own meaning.
    private static T RefuseWhatDbfCannotHold<T>(Func<T> open)
    {
        try
        {
            return open();
        }
        catch (ArgumentException exception)
        {
            throw new ShapefileExportRefusedException($"{RefusalLead}: its attribute columns do not fit a DBF table.", exception);
        }
    }

    private static void WriteRecord(Action write, DbfFieldCollection fields)
    {
        try
        {
            write();
        }
        catch (ArgumentException exception)
        {
            throw new ShapefileExportRefusedException(DescribeValueThatDoesNotFit(fields), exception);
        }
    }

    private static void WriteDbfRow(ShapefileRun run, DbfWriter dbfWriter, Feature feature)
        => WriteRecord(
            () =>
            {
                run.RowWriter.SetValues(dbfWriter.Fields, feature.Attributes);
                dbfWriter.Write();
            },
            dbfWriter.Fields);

    private static string DescribeValueThatDoesNotFit(DbfFieldCollection fields)
    {
        for (var index = 0; index < fields.Count; index++)
        {
            var field = fields[index];
            if (IntegralWidth(field.Value) is { } width && width > field.Length)
            {
                return $"{RefusalLead}: field '{field.Name}' holds numbers up to {field.Length} characters wide and a value needs {width}.";
            }
        }

        return $"{RefusalLead}: a value does not fit its DBF field.";
    }

    // Characters a number needs before its decimal point, sign included.
    private static int? IntegralWidth(object? value)
    {
        if (value is not (int or long or float or double or decimal))
        {
            return null;
        }

        var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (!double.IsFinite(number))
        {
            return null;
        }

        var magnitude = Math.Abs(number);
        var digits = magnitude < 1 ? 1 : (int)Math.Floor(Math.Log10(magnitude)) + 1;
        return number < 0 ? digits + 1 : digits;
    }

    // A layer without geometry is exported as its attribute table alone.
    private static async Task<int> WriteAttributeTableAsync(
        ShapefileRun run, IAsyncEnumerable<Feature> features, CancellationToken cancellationToken)
    {
        var writtenCount = 0;
        using var dbfWriter = RefuseWhatDbfCannotHold(
            () => new DbfWriter(Path.ChangeExtension(run.ShpPath, ".dbf"), run.DbfFields, Encoding.UTF8));
        await foreach (var feature in features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            WriteDbfRow(run, dbfWriter, feature);
            writtenCount++;
        }

        return writtenCount;
    }

    // The file header fixes one shape type, Z and M included, before the first record. Rows are
    // spooled to disk first so the header reflects every row, not only the first located one.
    private static async Task<SpooledRows> SpoolRowsAsync(
        ShapefileRun run, IAsyncEnumerable<Feature> features, CancellationToken cancellationToken)
    {
        var spool = new SpooledRows(Path.Join(Path.GetDirectoryName(run.ShpPath)!, "spool"));
        Directory.CreateDirectory(spool.Directory);
        using var dbfWriter = RefuseWhatDbfCannotHold(() => new DbfWriter(spool.DbfPath, run.DbfFields, Encoding.UTF8));
        await using var geometryWriter = new BinaryWriter(File.Create(spool.GeometryPath));
        await foreach (var feature in features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            WriteDbfRow(run, dbfWriter, feature);
            var geometry = ReadLocatedGeometry(feature.Geometry);
            var (hasZ, hasM) = DetectZM(geometry);
            spool.HasZ |= hasZ;
            spool.HasM |= hasM;
            var wkb = geometry is null ? Array.Empty<byte>() : feature.Geometry!;
            geometryWriter.Write(wkb.Length);
            geometryWriter.Write(wkb);
        }

        return spool;
    }

    private static int WriteShapes(ShapefileRun run, SpooledRows spool, CancellationToken cancellationToken)
    {
        var options = new ShapefileWriterOptions(MapShapeType(run.GeometryType, spool.HasZ, spool.HasM), run.DbfFields)
        {
            Encoding = Encoding.UTF8
        };
        // The NTS shapefile API requires an empty geometry of the file's shape
        // family to emit a Null Shape record; assigning null throws in its setter.
        var nullShape = CreateNullShapeGeometry(run.GeometryType);
        var ordinateLayout = new ShapeOrdinateOperation(spool.HasZ, spool.HasM || spool.HasZ);
        var writtenCount = 0;
        using (var shpWriter = RefuseWhatDbfCannotHold(() => Shapefile.OpenWrite(run.ShpPath, options)))
        using (var dbfReader = new DbfReader(spool.DbfPath, Encoding.UTF8))
        using (var geometryReader = new BinaryReader(File.OpenRead(spool.GeometryPath)))
        {
            while (dbfReader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var geometry = ReadLocatedGeometry(geometryReader.ReadBytes(geometryReader.ReadInt32()));
                shpWriter.Geometry = geometry is null ? nullShape : new GeometryEditor(geometry.Factory).Edit(
                    NormalizeGeometry(geometry, run.GeometryType), ordinateLayout);
                // Fields are matched by position: the DBF format trims a truncated name's trailing space on read.
                for (var index = 0; index < dbfReader.Fields.Count; index++)
                {
                    shpWriter.Fields[index].Value = dbfReader.Fields[index].Value;
                }

                WriteRecord(shpWriter.Write, shpWriter.Fields);
                writtenCount++;
            }
        }

        Directory.Delete(spool.Directory, recursive: true);
        return writtenCount;
    }

    // A missing or empty geometry is written as a Null Shape record.
    private static Geometry? ReadLocatedGeometry(byte[]? wkb)
        => wkb is { Length: > 0 } && WkbReaderCache.Get().Read(wkb) is { IsEmpty: false } geometry ? geometry : null;

    private static void FinalizeEmptyShapeHeader(string path)
    {
        // The library leaves the file-length placeholder unchanged when no records are written.
        const int fileLengthOffset = 24;
        const int headerLengthInWords = 50;
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(length, headerLengthInWords);
        using var stream = File.OpenWrite(path);
        stream.Position = fileLengthOffset;
        stream.Write(length);
    }

    private static Dictionary<string, string> BuildDbfFieldMap(ExportField[] fields, List<string> warnings)
    {
        var map = new Dictionary<string, string>(fields.Length);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in fields)
        {
            var dbfName = CreateUniqueDbfFieldName(field.Name, usedNames);

            if (dbfName != field.Name)
            {
                warnings.Add($"Field '{field.Name}' exported as DBF field '{dbfName}' (Shapefile 10-char unique-name limit).");
            }

            map[field.Name] = dbfName;
        }

        return map;
    }

    private static DbfField[] BuildDbfFields(ExportField[] fields, Dictionary<string, string> dbfFieldMap)
    {
        var dbfFields = new List<DbfField>(fields.Length);

        foreach (var field in fields)
        {
            if (!dbfFieldMap.TryGetValue(field.Name, out var dbfName))
            {
                continue;
            }

            switch (field.Type)
            {
                case ExportFieldType.Integer:
                    dbfFields.AddNumericInt32Field(dbfName);
                    break;
                case ExportFieldType.BigInteger:
                    dbfFields.AddNumericInt64Field(dbfName);
                    break;
                case ExportFieldType.Double:
                    dbfFields.AddNumericDoubleField(dbfName);
                    break;
                case ExportFieldType.Float:
                    dbfFields.AddFloatField(dbfName);
                    break;
                case ExportFieldType.Boolean:
                    dbfFields.AddLogicalField(dbfName);
                    break;
                case ExportFieldType.Date:
                case ExportFieldType.DateTime:
                    dbfFields.AddDateField(dbfName);
                    break;
                default:
                    dbfFields.AddCharacterField(dbfName, length: ShapefileDbfRowWriter.MaxDbfTextBytes);
                    break;
            }
        }

        return dbfFields.ToArray();
    }

    private static string CreateUniqueDbfFieldName(string name, HashSet<string> usedNames)
    {
        var baseName = FitDbfFieldName(name, MaxDbfFieldNameLength);
        if (usedNames.Add(baseName))
        {
            return baseName;
        }

        for (var i = 1; i < 10_000; i++)
        {
            var suffix = "_" + i.ToString(CultureInfo.InvariantCulture);
            var prefix = FitDbfFieldName(baseName, MaxDbfFieldNameLength - suffix.Length);
            if (prefix.Length == 0)
            {
                throw new InvalidOperationException("Unable to generate a unique DBF field name within the 10-character limit.");
            }

            var candidate = string.Concat(prefix, suffix);
            if (usedNames.Add(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("Unable to generate a unique DBF field name within the 10-character limit.");
    }

    // DBF field names are bounded in UTF-8 bytes and must not split a surrogate pair.
    private static string FitDbfFieldName(string name, int maxBytes)
    {
        if (maxBytes <= 0 || name.Length == 0)
        {
            return string.Empty;
        }

        if (Encoding.UTF8.GetByteCount(name) <= maxBytes)
        {
            return name;
        }

        var bytes = 0;
        var length = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > maxBytes)
            {
                break;
            }

            length += rune.Utf16SequenceLength;
        }

        return name[..length];
    }

    private static Geometry CreateNullShapeGeometry(ExportGeometryType geometryType)
    {
        var factory = new GeometryFactory();
        return geometryType switch
        {
            ExportGeometryType.Point or ExportGeometryType.None => factory.CreatePoint(),
            ExportGeometryType.MultiPoint => factory.CreateMultiPoint([]),
            ExportGeometryType.LineString or ExportGeometryType.MultiLineString => factory.CreateMultiLineString([]),
            ExportGeometryType.Polygon or ExportGeometryType.MultiPolygon => factory.CreateMultiPolygon([]),
            _ => throw new InvalidOperationException($"Shapefile format does not support geometry type '{geometryType}'.")
        };
    }

    // NTS writes a point's sequence layout directly. Match the file header, including
    // the optional M slot on Z shapes, so a following record cannot become its M value.
    private sealed class ShapeOrdinateOperation : GeometryEditor.CoordinateSequenceOperation
    {
        public ShapeOrdinateOperation(bool hasZ, bool hasM)
        {
            EditSequence = (sequence, geometry) => MatchShapeOrdinates(sequence, geometry, hasZ, hasM);
        }
    }

    private static CoordinateSequence MatchShapeOrdinates(
        CoordinateSequence sequence, Geometry geometry, bool hasZ, bool hasM)
    {
        var result = geometry.Factory.CoordinateSequenceFactory.Create(
            sequence.Count, 2 + (hasZ ? 1 : 0) + (hasM ? 1 : 0), hasM ? 1 : 0);
        for (var i = 0; i < sequence.Count; i++)
        {
            var z = sequence.GetZ(i);
            var m = sequence.GetM(i);
            if ((!hasZ && !double.IsNaN(z)) || (!hasM && !double.IsNaN(m)))
            {
                throw new InvalidOperationException(
                    "Shapefile export cannot preserve varying ordinate dimensions. Export as CSV or GeoPackage instead.");
            }

            result.SetX(i, sequence.GetX(i));
            result.SetY(i, sequence.GetY(i));
            if (hasZ)
            {
                result.SetZ(i, double.IsNaN(z) ? 0 : z);
            }

            if (hasM)
            {
                result.SetM(i, m);
            }
        }

        return result;
    }

    private static Geometry NormalizeGeometry(Geometry geometry, ExportGeometryType targetType)
    {
        return targetType switch
        {
            // Promote single → multi
            ExportGeometryType.MultiPoint when geometry is Point p => new MultiPoint([p]),
            ExportGeometryType.MultiLineString when geometry is LineString ls => new MultiLineString([ls]),
            ExportGeometryType.MultiPolygon when geometry is Polygon pg => new MultiPolygon([pg]),
            // Preserve multipart line and polygon geometries. Shapefile polyline/polygon
            // records support multiple parts, so taking only the first part corrupts data.
            ExportGeometryType.Point when geometry is MultiPoint =>
                throw new InvalidOperationException("Shapefile export cannot write MultiPoint geometry from a layer declared as Point without corrupting geometry type."),
            _ => geometry
        };
    }

    // Probes the representative geometry for Z/M ordinates so the shapefile header
    // can be stamped with the matching Z/M shape-type variant. Z/M presence is not
    // carried on the layer schema, so it is inferred from the first exported
    // geometry's coordinate: a plain 2D Coordinate reports NaN for both Z and M.
    private static (bool HasZ, bool HasM) DetectZM(Geometry? geometry)
    {
        var coordinate = geometry?.Coordinate;
        if (coordinate is null)
        {
            return (false, false);
        }

        return (!double.IsNaN(coordinate.Z), !double.IsNaN(coordinate.M));
    }

    private static ShapeType MapShapeType(ExportGeometryType geometryType, bool hasZ, bool hasM)
    {
        var baseType = geometryType switch
        {
            ExportGeometryType.Point => ShapeType.Point,
            ExportGeometryType.MultiPoint => ShapeType.MultiPoint,
            ExportGeometryType.LineString or ExportGeometryType.MultiLineString => ShapeType.PolyLine,
            ExportGeometryType.Polygon or ExportGeometryType.MultiPolygon => ShapeType.Polygon,
            ExportGeometryType.None => ShapeType.NullShape,
            _ => throw new InvalidOperationException(
                $"Shapefile format does not support geometry type '{geometryType}'.")
        };

        if (baseType == ShapeType.NullShape)
        {
            return baseType;
        }

        // ESRI shapefile Z shapes (PointZM/PolyLineZM/PolygonZM/MultiPointZM) always
        // carry an optional M array; the M-only shapes (PointM/…) carry M without Z.
        // Promote the 2D base type to the matching variant so the writer serializes
        // the source Z (and/or M) ordinates instead of flattening to 2D.
        if (hasZ)
        {
            return baseType switch
            {
                ShapeType.Point => ShapeType.PointZM,
                ShapeType.MultiPoint => ShapeType.MultiPointZM,
                ShapeType.PolyLine => ShapeType.PolyLineZM,
                ShapeType.Polygon => ShapeType.PolygonZM,
                _ => baseType
            };
        }

        if (hasM)
        {
            return baseType switch
            {
                ShapeType.Point => ShapeType.PointM,
                ShapeType.MultiPoint => ShapeType.MultiPointM,
                ShapeType.PolyLine => ShapeType.PolyLineM,
                ShapeType.Polygon => ShapeType.PolygonM,
                _ => baseType
            };
        }

        return baseType;
    }
}

internal sealed record ShapefileRun(string ShpPath, DbfField[] DbfFields, ShapefileDbfRowWriter RowWriter)
{
    public required ExportGeometryType GeometryType { get; init; }
}

internal sealed class SpooledRows(string directory)
{
    public string Directory { get; } = directory;

    public string DbfPath => Path.Join(Directory, "rows.dbf");

    public string GeometryPath => Path.Join(Directory, "geometries.bin");

    public bool HasZ { get; set; }

    public bool HasM { get; set; }
}

internal sealed record ShapefileWriteResult(int WrittenCount, int SkippedNullGeometry, List<string> Warnings);
