// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.TestKit.Infrastructure;

// Holds tests that measure the memory or processor time of the whole process, so no other test may run at the same
// time. The test runner reads this definition from the test assembly itself, so each test project links this file.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessMeasurement
{
    public const string Name = "ProcessMeasurement";
}
