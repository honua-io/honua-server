// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

// Reads a WFS-T property value by the lexical space of the XSD type DescribeFeatureType
// advertises for the field. A value outside that space stays text so the shared attribute
// validator rejects it with a message naming the field.
internal static partial class WfsXsdLexicalValues
{
    // xsd:dateTime makes the zone optional. A zone-less value on an offset-timestamp field is
    // read as UTC, the same rule the shared validator applies to date-time fields.
    private const string ZonelessDateTimeZone = "Z";

    [GeneratedRegex(@"^(?<sign>[+-]?)(?<integer>[0-9]*)(\.(?<fraction>[0-9]*))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex XsdDecimalPattern();

    [GeneratedRegex(@"^[0-9]{4,}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ZonelessDateTimePattern();

    public static object Parse(MetadataV2Field field, string rawValue)
        => field.Type switch
        {
            MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger
                => long.TryParse(rawValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer)
                    ? integer
                    : rawValue,
            MetadataV2FieldType.Double or MetadataV2FieldType.Float => ParseDouble(rawValue),
            MetadataV2FieldType.Decimal => ToCanonicalDecimal(rawValue),
            MetadataV2FieldType.Boolean => ParseBoolean(rawValue),
            MetadataV2FieldType.TimestampOffset when ZonelessDateTimePattern().IsMatch(rawValue)
                => rawValue + ZonelessDateTimeZone,
            _ => rawValue
        };

    private static object ParseBoolean(string rawValue)
        => rawValue switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => bool.TryParse(rawValue, out var boolean) ? boolean : rawValue
        };

    private static object ParseDouble(string rawValue)
        => rawValue switch
        {
            "INF" or "+INF" => double.PositiveInfinity,
            "-INF" => double.NegativeInfinity,
            "NaN" => double.NaN,
            _ when double.TryParse(rawValue, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out var number) => number,
            _ => rawValue
        };

    // Exact decimals are stored as canonical text: no '+', no leading zeros, no bare point.
    private static string ToCanonicalDecimal(string rawValue)
    {
        var match = XsdDecimalPattern().Match(rawValue);
        var integer = match.Groups["integer"].Value.TrimStart('0');
        var fraction = match.Groups["fraction"].Value;
        if (!match.Success || match.Groups["integer"].Length + fraction.Length == 0)
        {
            return rawValue;
        }

        var sign = match.Groups["sign"].Value == "-" ? "-" : string.Empty;
        var canonicalInteger = integer.Length == 0 ? "0" : integer;
        return fraction.Length == 0
            ? sign + canonicalInteger
            : sign + canonicalInteger + "." + fraction;
    }
}
