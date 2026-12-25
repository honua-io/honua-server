// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Honua.Infrastructure.Grpc;
using Proto = Geospatial.V1;

namespace Honua.Geoprocessing;

internal static class HonuaProcessServiceBinding
{
    public static void BindService(ServiceBinderBase binder, Proto.ProcessService.ProcessServiceBase service)
        => Proto.ProcessService.BindService(
            new CountedRequestBinder(binder, Proto.ProcessService.Descriptor, static limits => new GrpcEntryCounter(limits)),
            service);
}
