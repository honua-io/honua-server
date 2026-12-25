// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Honua.Infrastructure.Grpc;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Spec;

internal static class HonuaSpecServiceBinding
{
    public static void BindService(ServiceBinderBase binder, Proto.SpecService.SpecServiceBase service)
        => Proto.SpecService.BindService(new CountedRequestBinder(binder, Proto.SpecService.Descriptor), service);
}
