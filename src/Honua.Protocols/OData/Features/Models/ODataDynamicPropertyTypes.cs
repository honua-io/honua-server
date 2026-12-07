// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.OData.Models;

internal readonly record struct ODataTypedValue(object? Value, string? TypeName);

// Feature attributes are dynamic properties of the open Feature type. OData JSON (4.0 §4.5.3)
// requires an @odata.type annotation for a dynamic property whose type is not Boolean, Int32,
// Double or String, so clients such as Power BI and Excel load dates and decimals typed and
// unrounded. Values that cannot be read as the declared type are written untyped, as before.
internal sealed class ODataDynamicPropertyTypes
{
    public const string AnnotationSuffix = "@odata.type";

    private const string DateType = "#Date";
    private const string DateTimeOffsetType = "#DateTimeOffset";
    private const string DecimalType = "#Decimal";
    private const string Int64Type = "#Int64";
    private const string IsoDateFormat = "yyyy-MM-dd";
    private static readonly long MinUnixTimeMilliseconds = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly long MaxUnixTimeMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private readonly Dictionary<string, string> _typeNames;

    private ODataDynamicPropertyTypes(Dictionary<string, string> typeNames) => _typeNames = typeNames;

    public static ODataDynamicPropertyTypes None { get; } =
        new(new Dictionary<string, string>());

    public static ODataDynamicPropertyTypes From(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var typeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in resource.VisibleSchemaFields())
        {
            if (ResolveTypeName(field.Type) is { } typeName)
            {
                typeNames[field.Name] = typeName;
            }
        }

        return new ODataDynamicPropertyTypes(typeNames);
    }

    public static string AnnotationName(string propertyName) => propertyName + AnnotationSuffix;

    public static bool IsAnnotationOf(string key, IReadOnlySet<string> propertyNames)
    {
        var suffixStart = key.IndexOf(AnnotationSuffix, StringComparison.Ordinal);
        return suffixStart > 0
            && suffixStart + AnnotationSuffix.Length == key.Length
            && propertyNames.Contains(key[..suffixStart]);
    }

    public ODataTypedValue Convert(string propertyName, object? rawValue)
    {
        var untyped = new ODataTypedValue(ODataAttributeSerializer.NormalizeODataValue(rawValue), TypeName: null);
        if (rawValue is null || !_typeNames.TryGetValue(propertyName, out var typeName))
        {
            return untyped;
        }

        object? typedValue = typeName switch
        {
            DateType => ReadDate(rawValue),
            DateTimeOffsetType => ReadDateTimeOffset(rawValue),
            DecimalType => ReadDecimal(rawValue),
            _ => ReadInt64(rawValue)
        };
        return typedValue is null ? untyped : new ODataTypedValue(typedValue, typeName);
    }

    private static string? ResolveTypeName(MetadataV2FieldType type) => type switch
    {
        MetadataV2FieldType.Date => DateType,
        MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => DateTimeOffsetType,
        MetadataV2FieldType.Decimal => DecimalType,
        MetadataV2FieldType.BigInteger => Int64Type,
        _ => null
    };

    private static string? ReadDate(object rawValue) => rawValue switch
    {
        DateOnly date => date.ToString(IsoDateFormat, CultureInfo.InvariantCulture),
        DateTime dateTime => DateOnly.FromDateTime(dateTime).ToString(IsoDateFormat, CultureInfo.InvariantCulture),
        DateTimeOffset dateTimeOffset => DateOnly.FromDateTime(dateTimeOffset.Date).ToString(IsoDateFormat, CultureInfo.InvariantCulture),
        _ => ReadText(rawValue) is { Length: >= 10 } text &&
             DateOnly.TryParseExact(text[..10], IsoDateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString(IsoDateFormat, CultureInfo.InvariantCulture)
            : null
    };

    // A zoneless timestamp is stored as UTC, so it gains an explicit +00:00 offset rather than
    // leaving clients to guess the zone. Epoch-millisecond numbers come from edits written as numbers.
    private static DateTimeOffset? ReadDateTimeOffset(object rawValue) => rawValue switch
    {
        DateTimeOffset dateTimeOffset => dateTimeOffset,
        DateTime dateTime => dateTime.Kind == DateTimeKind.Unspecified
            ? new DateTimeOffset(dateTime, TimeSpan.Zero)
            : new DateTimeOffset(dateTime.ToUniversalTime()),
        long epochMilliseconds => FromUnixTimeMillisecondsOrNull(epochMilliseconds),
        JsonElement { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var epochMilliseconds)
            => FromUnixTimeMillisecondsOrNull(epochMilliseconds),
        _ => ReadText(rawValue) is { } text &&
             DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null
    };

    private static DateTimeOffset? FromUnixTimeMillisecondsOrNull(long epochMilliseconds)
        => epochMilliseconds >= MinUnixTimeMilliseconds && epochMilliseconds <= MaxUnixTimeMilliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds(epochMilliseconds)
            : null;

    private static decimal? ReadDecimal(object rawValue) => rawValue switch
    {
        decimal value => value,
        long value => value,
        int value => value,
        JsonElement { ValueKind: JsonValueKind.Number } number when number.TryGetDecimal(out var value) => value,
        _ => ReadText(rawValue) is { } text &&
             decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null
    };

    private static long? ReadInt64(object rawValue) => rawValue switch
    {
        long value => value,
        int value => value,
        JsonElement { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var value) => value,
        _ => ReadText(rawValue) is { } text &&
             long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null
    };

    private static string? ReadText(object rawValue) => rawValue switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null
    };
}
