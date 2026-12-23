// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.OData.Services;

internal static class ODataProtocolConstants
{
    public const string ProtocolName = "OData";

    public static bool IsEnabled(MetadataV2Service? service)
        => ServiceProtocols.IsProtocolEnabled(service, ProtocolName);

    public static bool IsEnabled(MetadataV2Service? service, MetadataV2Layer publication)
        => ServiceProtocols.IsProtocolEnabled(service, publication, ProtocolName);
}
