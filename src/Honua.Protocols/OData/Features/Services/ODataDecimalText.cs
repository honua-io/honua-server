// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.OData.Services;

// Exact decimals arrive as text of any precision, such as "-001.2500". The canonical spelling drops redundant
// zeros so numerically equal values share one text, and comparing the digits orders values without rounding.
internal sealed record ODataDecimalText(int Sign, string IntegerDigits, string FractionDigits)
{
    public static HashSet<string> FieldsOf(MetadataV2Object resource)
        => resource.VisibleSchemaFields()
            .Where(field => field.Type == MetadataV2FieldType.Decimal)
            .Select(field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static ODataDecimalText? Parse(string text)
    {
        var body = text.Trim();
        var sign = body.StartsWith('-') ? -1 : 1;
        body = body.TrimStart('-', '+');
        if (text.Trim().Length - body.Length > 1 || !body.Any(char.IsAsciiDigit))
        {
            return null;
        }

        var point = body.IndexOf('.', StringComparison.Ordinal);
        var integerDigits = (point < 0 ? body : body[..point]).TrimStart('0');
        var fractionDigits = (point < 0 ? string.Empty : body[(point + 1)..]).TrimEnd('0');
        if (!integerDigits.All(char.IsAsciiDigit) || !fractionDigits.All(char.IsAsciiDigit))
        {
            return null;
        }

        return integerDigits.Length == 0 && fractionDigits.Length == 0
            ? new ODataDecimalText(0, string.Empty, string.Empty)
            : new ODataDecimalText(sign, integerDigits, fractionDigits);
    }

    public int CompareTo(ODataDecimalText other)
        => Sign != other.Sign ? Sign.CompareTo(other.Sign) : Sign * CompareMagnitude(other);

    public override string ToString()
        => (Sign < 0 ? "-" : string.Empty)
            + (IntegerDigits.Length == 0 ? "0" : IntegerDigits)
            + (FractionDigits.Length == 0 ? string.Empty : "." + FractionDigits);

    private int CompareMagnitude(ODataDecimalText other)
    {
        var integer = IntegerDigits.Length != other.IntegerDigits.Length
            ? IntegerDigits.Length.CompareTo(other.IntegerDigits.Length)
            : string.CompareOrdinal(IntegerDigits, other.IntegerDigits);
        return integer != 0 ? integer : string.CompareOrdinal(FractionDigits, other.FractionDigits);
    }
}
