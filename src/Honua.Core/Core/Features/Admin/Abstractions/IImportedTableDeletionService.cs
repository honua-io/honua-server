// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;

namespace Honua.Core.Features.Admin.Abstractions;

// Drops a table an import created that no Layer uses. Any other table, and an imported table a Layer still uses,
// is left in place.
public interface IImportedTableDeletionService
{
    Task<ImportedTableDeletionResult> DeleteAsync(ImportedTableDeletionRequest request, CancellationToken cancellationToken = default);

    // Why the table would not be deleted now, or null. An import that is using the table is not a reason, because it ends by itself.
    Task<ImportedTableDeletionResult?> FindRefusalAsync(ImportedTableDeletionRequest request, CancellationToken cancellationToken = default);
}
