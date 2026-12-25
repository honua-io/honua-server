// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Honua.Infrastructure.Grpc;
using Proto = Geospatial.V1;

namespace Honua.Scene.Grpc;

internal static class HonuaElevationServiceBinding
{
    public static void BindService(ServiceBinderBase binder, Proto.ElevationService.ElevationServiceBase service)
        => Proto.ElevationService.BindService(new CountedRequestBinder(binder, Proto.ElevationService.Descriptor), service);
}
