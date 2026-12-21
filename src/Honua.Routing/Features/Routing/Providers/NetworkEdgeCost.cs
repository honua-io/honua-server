// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Routing.Features.Routing.Providers;

// pgRouting reads a negative cost as a closed direction and refuses a null one, so a null cost means closed everywhere.
internal static class NetworkEdgeCost
{
    private const string ClosedDirection = "-1";

    public static string ClosedWhenNull(string costExpression) => $"COALESCE({costExpression}, {ClosedDirection})";
}
