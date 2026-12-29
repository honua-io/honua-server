// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

// A configuration payload is encrypted for its document's kind, key and revision, so only the encrypting writer may
// insert or update a row. A migration that must change these rows needs a step in the server that encrypts them again.
[Trait("Category", "Architecture")]
public sealed partial class ConfigurationDocumentWriterTests
{
    private const string Writer = "PostgresConfigurationDocuments";

    private static readonly string[] _filesThatNameTheTableInCode =
    [
        "KeyRingResetCommand.cs",
        "KeyRingResetSummary.cs",
        "ManagedSecretKeyReferences.cs",
        "PostgresConfigurationDocuments.cs",
    ];

    [GeneratedRegex(
        @"\b(UPDATE(\s+ONLY)?|INSERT\s+INTO|MERGE\s+INTO|COPY)\s+([^\s.;]+\.)?""?configuration_documents\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex RowWrite();

    [ArchitectureTest]
    public void Migrations_DoNotWriteConfigurationDocumentRows()
        => SourceFiles("*.sql").Where(file => RowWrite().IsMatch(File.ReadAllText(file)))
            .Should().BeEmpty("a row written without the encrypting writer cannot be decrypted");

    [ArchitectureTest]
    public void ServerCode_NamesTheConfigurationDocumentTableOnlyInReviewedFiles()
        => SourceFiles("*.cs")
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"\bconfiguration_documents\b"))
            .Select(Path.GetFileName)
            .Should().BeSubsetOf(_filesThatNameTheTableInCode, $"{Writer} is the only writer of this table");

    [Theory]
    [Trait("Category", "Architecture")]
    [InlineData("UPDATE $HonuaSchema$.configuration_documents SET updated_at = now()")]
    [InlineData("insert into configuration_documents (kind) VALUES ('a')")]
    [InlineData("MERGE INTO \"honua\".\"configuration_documents\" USING x ON true")]
    public void RowWrite_StatementThatWritesTheTable_Matches(string sql) => RowWrite().IsMatch(sql).Should().BeTrue();

    [Theory]
    [Trait("Category", "Architecture")]
    [InlineData("UPDATE $HonuaSchema$.configuration_document_revisions SET payload = NULL")]
    [InlineData("BEFORE INSERT OR UPDATE OR DELETE ON $HonuaSchema$.configuration_documents")]
    [InlineData("SELECT kind FROM $HonuaSchema$.configuration_documents")]
    public void RowWrite_StatementThatDoesNotWriteTheTable_DoesNotMatch(string sql) => RowWrite().IsMatch(sql).Should().BeFalse();

    private static IEnumerable<string> SourceFiles(string pattern)
        => Directory.EnumerateFiles(
                ArchitectureTestHelpers.CombinePath(ArchitectureTestHelpers.ResolveRepositoryRoot(), "src"),
                pattern,
                SearchOption.AllDirectories)
            .Where(static file => !file.Split(Path.DirectorySeparatorChar).Any(static part => part is "bin" or "obj"));
}
