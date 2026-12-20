// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Io.Export.Writers;
using Honua.Plugins.Abstractions;

namespace Honua.Io.Export;

internal sealed class GeoJsonOutputFormat : IFeatureOutputFormat
{
    public static GeoJsonOutputFormat Instance { get; } = new();

    public string FormatId => "geojson";

    public string MediaType => "application/geo+json";

    public string FileExtension => "geojson";

    public async ValueTask<long> WriteAsync(
        IAsyncEnumerable<Feature> features,
        FeatureOutputFormatContext context,
        Stream output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var fields = new ExportField[context.Fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            var field = context.Fields[i];
            fields[i] = new ExportField(field.Name, ParseFieldType(field.TypeName), field.Nullable);
        }

        var written = await GeoJsonExportWriter.WriteAsync(
            new GeoJsonExportWriteRequest(output, features, fields),
            cancellationToken).ConfigureAwait(false);
        return written;
    }

    private static ExportFieldType ParseFieldType(string? typeName) =>
        Enum.TryParse<ExportFieldType>(typeName, ignoreCase: true, out var fieldType) && Enum.IsDefined(fieldType)
            ? fieldType
            : ExportFieldType.Unknown;
}
