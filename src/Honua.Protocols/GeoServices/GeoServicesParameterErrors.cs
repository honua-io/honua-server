// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Query;

namespace Honua.Protocols.GeoServices;

// Errors that name the offending query parameter and its value are safe to return to the caller.
internal static class GeoServicesParameterErrors
{
    internal static bool NamesInvalidParameterValue(Exception exception)
        => exception.Message.StartsWith("Invalid orderByFields", StringComparison.OrdinalIgnoreCase)
            || exception.Message.StartsWith("Unknown orderByFields", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exception.Message, RequestedSort.TooManyTermsMessage("orderByFields"), StringComparison.Ordinal)
            || exception.Message.StartsWith(GeoServicesSpatialFilterBuilder.InvalidSpatialRelMessagePrefix, StringComparison.Ordinal);
}
