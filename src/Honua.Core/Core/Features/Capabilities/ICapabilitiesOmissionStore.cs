// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Capabilities;

public interface ICapabilitiesOmissionStore
{
    Task RecordAsync(CapabilitiesOmissionRecord omission, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CapabilitiesOmissionEntry>> ListAsync(
        CapabilitiesOmissionQuery query,
        CancellationToken cancellationToken = default);
}
