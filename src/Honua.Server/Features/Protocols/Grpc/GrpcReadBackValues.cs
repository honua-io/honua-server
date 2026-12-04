// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;

namespace Honua.Server.Features.Protocols.Grpc;

// Every value a read emits for a field must be accepted back on write. Date and date-time fields
// are read as epoch milliseconds, and clients that carry no wire type (the JS SDK) return that
// number as an integer.
internal static class GrpcReadBackValues
{
    public static ValidationResult<ImmutableDictionary<string, object?>> ToStoredForms(
        MetadataV2Object resource,
        ImmutableDictionary<string, object?> attributes)
    {
        ImmutableDictionary<string, object?>.Builder? converted = null;
        foreach (var (name, value) in attributes)
        {
            if (value is InvalidJsonText)
            {
                return ValidationResult<ImmutableDictionary<string, object?>>.Failure($"Field '{name}' must hold exactly one JSON value.");
            }

            if (value is not (long or int) || !IsDateField(resource, name))
            {
                continue;
            }

            var milliseconds = Convert.ToInt64(value, CultureInfo.InvariantCulture);
            if (ExactAttributeValues.ToUtcInstant(milliseconds) is not { } instant)
            {
                return ValidationResult<ImmutableDictionary<string, object?>>.Failure(
                    GrpcTypedValues.EpochRangeMessage($"Field '{name}'"));
            }

            converted ??= attributes.ToBuilder();
            converted[name] = instant;
        }

        return ValidationResult<ImmutableDictionary<string, object?>>.Success(converted?.ToImmutable() ?? attributes);
    }

    private static bool IsDateField(MetadataV2Object resource, string name)
        => resource.SchemaFields.Any(field =>
            field.Type is MetadataV2FieldType.DateTime or MetadataV2FieldType.Date
            && string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase));
}
