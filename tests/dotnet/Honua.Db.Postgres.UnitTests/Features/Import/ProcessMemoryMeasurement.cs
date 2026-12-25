// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Db.Postgres.UnitTests.Features.Import;

// Holds tests that measure the memory of the whole process, so no other test may run at the same time.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessMemoryMeasurement
{
    public const string Name = "ProcessMemoryMeasurement";
}
