// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Import.Domain;

public sealed class ImportTargetSchemaRefusedException(string parameterName)
    : ArgumentException(ImportTargetSchemaPolicy.NotOperationalSchemaMessage, parameterName);
