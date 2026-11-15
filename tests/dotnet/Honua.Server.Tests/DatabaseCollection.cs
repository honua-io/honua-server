// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;

namespace Honua.Server.Tests;

/// <summary>
/// Collection definition for Server tests that share a database container.
/// Tests in this collection share global catalog state and must remain isolated
/// from the schema-parallel shard collections.
/// Uses an abstracted database fixture to maintain Clean Architecture principles.
/// </summary>
// The collection-scoped WebAppFixture holds a reference on the shared default host,
// so serial default-configuration cases reuse it instead of rebuilding it per case.
// Each case still creates its own WebAppFixture and schema.
[CollectionDefinition("Database", DisableParallelization = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1711:Identifiers should not have incorrect suffix", Justification = "This is an xUnit collection definition which requires the Collection suffix")]
public class DatabaseCollection : ICollectionFixture<DatabaseFixtureAdapter>, ICollectionFixture<WebAppFixture>
{
    // This class has no code, and is never created. Its purpose is simply
    // to be the place to apply [CollectionDefinition] and all the
    // ICollectionFixture<> interfaces.
}
