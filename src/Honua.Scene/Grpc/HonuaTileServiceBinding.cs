// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Honua.Infrastructure.Grpc;
using Proto = Geospatial.V1;

namespace Honua.Scene.Grpc;

internal static class HonuaTileServiceBinding
{
    public static void BindService(ServiceBinderBase binder, Proto.TileService.TileServiceBase service)
        => Proto.TileService.BindService(new CountedRequestBinder(binder, Proto.TileService.Descriptor), service);
}
