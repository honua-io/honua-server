// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Honua.Infrastructure.Grpc;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal static class HonuaFeatureServiceBinding
{
    public static void BindService(ServiceBinderBase binder, Proto.FeatureService.FeatureServiceBase service)
        => Proto.FeatureService.BindService(
            new CountedRequestBinder(binder, Proto.FeatureService.Descriptor, static limits => new EditEntryCounter(limits)),
            service);
}
