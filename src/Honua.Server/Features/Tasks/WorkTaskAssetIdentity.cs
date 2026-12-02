// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Server.Features.Tasks;

internal static class WorkTaskAssetIdentity
{
    // Tasks and summaries key on this spelling, so "007" and "7" name one numeric asset.
    internal static string CanonicalId(Literal literal)
        => Convert.ToString(literal.Value, CultureInfo.InvariantCulture)!;

    // Numeric and UUID identity fields compare in their canonical form; an ID that does not parse cannot match one.
    internal static Literal? AssetIdLiteral(MetadataV2Object resource, string fieldName, string assetId)
    {
        var field = resource.SchemaFields.FirstOrDefault(f => string.Equals(f.Name, fieldName, StringComparison.Ordinal));
        return field?.Type switch
        {
            MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger
                => long.TryParse(assetId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                    ? new Literal(number, LiteralType.Number)
                    : null,
            MetadataV2FieldType.Uuid => Guid.TryParse(assetId, out var uuid) ? new Literal(uuid.ToString("D"), LiteralType.Text) : null,
            _ => new Literal(assetId, LiteralType.Text),
        };
    }
}
