// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Abstractions;

public readonly record struct QueryExtentRequest(
    (double MinX, double MinY, double MaxX, double MaxY) Box,
    int FromSrid,
    int ToSrid);
