// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Xml;
using Microsoft.Data.Sqlite;
using NetTopologySuite.IO;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    // Parsers raise these while reading the caller's file, so they describe the data, not the server.
    // Damage below a GeoPackage header (a corrupt feature page) is found only while rows are read.
    internal static bool IsUnreadableSource(Exception exception)
        => exception is InvalidDataException or JsonException or XmlException or FormatException
            or EndOfStreamException or ParseException
            || (exception is SqliteException sqlite && IsDamagedGeoPackage(sqlite));

    private static string UnreadableSourceMessage(Exception exception) => exception switch
    {
        SqliteException => DamagedGeoPackageMessage,
        JsonException => "The file is not valid JSON: " + SanitizeImportValidationMessage(exception),
        XmlException => "The file is not valid XML: " + SanitizeImportValidationMessage(exception),
        EndOfStreamException => "The file ends before its content is complete.",
        _ => SanitizeImportValidationMessage(exception),
    };
}
