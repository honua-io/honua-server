// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Honua.Import.FileImport;

// Import options choose between replacing and appending data, so an option the server does not
// understand is refused by name instead of silently falling back to its default.
internal static class ImportRequestFields
{
    private const int MaxEchoedNameLength = 100;

    private static readonly string[] _multipartBooleanFields = ["ForceBackground", "TrackProgress"];

    private static readonly FrozenSet<string> _multipartFields = new[]
        {
            "TableName", "TargetSchema", "UploadId", "SourceSrid", "SourceLayer", "TargetSrid", "Encoding", "LongitudeColumn", "LatitudeColumn",
            "DatumTransformationWkid", "DatumTransformationName", "CoordinateEpoch", ImportUploadLoadModes.FieldName, "KeyField",
        }
        .Concat(_multipartBooleanFields)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static string? FindMultipartProblem(Dictionary<string, string> fields)
    {
        var unknown = fields.Keys.Where(static name => !_multipartFields.Contains(name)).Order(StringComparer.Ordinal).FirstOrDefault();
        if (unknown is not null)
        {
            return UnknownFieldMessage(unknown);
        }

        var invalidBoolean = _multipartBooleanFields
            .FirstOrDefault(name => fields.TryGetValue(name, out var value) && !bool.TryParse(value, out _));
        if (invalidBoolean is not null)
        {
            return $"Field '{invalidBoolean}' must be true or false.";
        }

        return fields.GetValueOrDefault(ImportUploadLoadModes.FieldName) is { } loadMode && ImportUploadLoadModes.Find(loadMode) is null
            ? ImportUploadLoadModes.InvalidValueMessage
            : null;
    }

    public static string RepeatedFieldMessage(string name) => $"Field '{Truncate(name)}' must be supplied once.";

    public static async Task<ImportJsonRequest<T>> ReadJsonAsync<T>(
        HttpContext context,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
        where T : class
    {
        if (!context.Request.HasJsonContentType())
        {
            return ImportJsonRequest<T>.UnsupportedMediaType("Content-Type must be 'application/json'.");
        }

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return ImportJsonRequest<T>.Refused("The request body is not valid JSON.");
        }

        using (document)
        {
            return Bind(document, typeInfo);
        }
    }

    private static ImportJsonRequest<T> Bind<T>(JsonDocument document, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return ImportJsonRequest<T>.Refused("The request body must be a JSON object.");
        }

        var known = typeInfo.Properties.Select(static property => property.Name).ToHashSet(StringComparer.Ordinal);
        var unknown = document.RootElement.EnumerateObject().FirstOrDefault(property => !known.Contains(property.Name));
        if (unknown.Value.ValueKind != JsonValueKind.Undefined)
        {
            return ImportJsonRequest<T>.Refused(UnknownFieldMessage(unknown.Name));
        }

        try
        {
            return ImportJsonRequest<T>.Bound(document.Deserialize(typeInfo));
        }
        catch (JsonException ex)
        {
            return ImportJsonRequest<T>.Refused(ex.Path is { Length: > 2 } path && path.StartsWith("$.", StringComparison.Ordinal)
                ? $"Field '{Truncate(path[2..])}' has an invalid value."
                : "A required field is missing or a field has an invalid value.");
        }
    }

    public static string UnknownFieldMessage(string name) => $"Unknown import field '{Truncate(name)}'.";

    private static string Truncate(string name) => name.Length <= MaxEchoedNameLength ? name : name[..MaxEchoedNameLength];
}

internal sealed record ImportJsonRequest<T>
    where T : class
{
    public T? Value { get; private init; }
    public string? Error { get; private init; }
    public int StatusCode { get; private init; } = StatusCodes.Status400BadRequest;

    public static ImportJsonRequest<T> Bound(T? value)
        => value is null ? Refused("Request body is required") : new() { Value = value };

    public static ImportJsonRequest<T> Refused(string error) => new() { Error = error };

    public static ImportJsonRequest<T> UnsupportedMediaType(string error)
        => new() { Error = error, StatusCode = StatusCodes.Status415UnsupportedMediaType };
}
