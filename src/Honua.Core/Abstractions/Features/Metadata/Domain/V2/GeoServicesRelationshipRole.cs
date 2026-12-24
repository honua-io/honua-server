// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Domain.V2;

public static class GeoServicesRelationshipRole
{
    public static bool IsDestination(string? role)
        => role?.Trim() is { } value
           && (value.Equals("destination", StringComparison.OrdinalIgnoreCase)
               || value.Equals("esriRelRoleDestination", StringComparison.OrdinalIgnoreCase));
}
