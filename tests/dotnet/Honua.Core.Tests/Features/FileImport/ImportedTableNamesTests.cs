// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FileImport;

public sealed class ImportedTableNamesTests
{
    [UnitTest]
    public void ShortName_IsPrefixedLowerCasedAndSanitized()
    {
        ImportedTableNames.Current("My-Parcels").Should().Be("imported_my_parcels");
        ImportedTableNames.Candidates("My-Parcels").Should().Equal("imported_my_parcels");
    }

    [UnitTest]
    public void LongName_IsShortenedWithAHashAndKeepsTheLegacyNameAsACandidate()
    {
        var name = new string('p', 40);

        var current = ImportedTableNames.Current(name);

        current.Should().HaveLength(ImportedTableNames.MaxLength).And.StartWith("imported_ppp");
        ImportedTableNames.Current(name + "x").Should().NotBe(current);
        ImportedTableNames.Candidates(name).Should().Equal(current, "imported_" + name);
    }

    [UnitTest]
    public void NameTooLongForPostgres_HasOnlyTheShortenedCandidate()
    {
        var name = new string('p', 60);

        ImportedTableNames.Candidates(name).Should().Equal(ImportedTableNames.Current(name));
    }

    [UnitTest]
    public void BoundRelations_AreTheTableAndOneViewPerGeometryFamily()
    {
        GeometryFamilyViewNames.BoundRelations("imported_parcels").Should().Equal(
            "imported_parcels", "imported_parcels__honua_pt", "imported_parcels__honua_ln", "imported_parcels__honua_pg");
    }

    [UnitTest]
    public void ViewName_KeepsTheSuffixWithinTheIdentifierLimit()
    {
        var view = GeometryFamilyViewNames.ViewName(new string('t', 63), "Polygon");

        view.Should().HaveLength(ImportedTableNames.MaxIdentifierLength).And.EndWith("__honua_pg");
    }
}
