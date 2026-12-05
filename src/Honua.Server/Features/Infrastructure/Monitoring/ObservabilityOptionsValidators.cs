// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

[OptionsValidator]
internal sealed partial class OpsFindingsOptionsValidator : IValidateOptions<OpsFindingsOptions>;

[OptionsValidator]
internal sealed partial class OpsAutonomyOptionsValidator : IValidateOptions<OpsAutonomyOptions>;

[OptionsValidator]
internal sealed partial class OpsHealthRollupOptionsValidator : IValidateOptions<OpsHealthRollupOptions>;
