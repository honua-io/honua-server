// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.DuckDB.Tests;

public sealed class DuckDBSchemaDiscoveryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public DuckDBSchemaDiscoveryTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), $"honua-duckdb-schema-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Join(_tempDir, "layers.duckdb");

        using var connection = new DuckDBConnection($"Data Source={_dbPath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE parcels (
                objectid BIGINT,
                geom BLOB,
                name VARCHAR,
                area DOUBLE
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void DiscoverAttributeColumns_ExistingTable_ReturnsNonKeyNonGeometryColumnsAndTypes()
    {
        var layer = new DuckDBLayerOptions
        {
            Id = 0,
            Table = "parcels",
            GeometryColumn = "geom",
            ObjectIdColumn = "objectid",
        };
        var options = new DuckDBOptions { DatabasePath = _dbPath, Layers = [layer] };

        var (names, types) = ServiceCollectionExtensions.DiscoverAttributeColumns(
            $"Data Source={_dbPath};ACCESS_MODE=READ_ONLY",
            options,
            layer,
            NullLogger.Instance);

        Assert.Equal(["name", "area"], names);
        Assert.Equal("VARCHAR", types["name"]);
        Assert.Equal("DOUBLE", types["area"]);
        Assert.False(types.ContainsKey("geom"));
        Assert.False(types.ContainsKey("objectid"));
    }

    [Fact]
    public void DiscoverAttributeColumns_SqlInjectionTableName_ReturnsEmptyAndPreservesTable()
    {
        var layer = new DuckDBLayerOptions
        {
            Id = 0,
            Table = "parcels'); DROP TABLE parcels; --",
            GeometryColumn = "geom",
            ObjectIdColumn = "objectid",
        };
        var options = new DuckDBOptions { DatabasePath = _dbPath, Layers = [layer] };

        var (names, types) = ServiceCollectionExtensions.DiscoverAttributeColumns(
            $"Data Source={_dbPath};ACCESS_MODE=READ_ONLY",
            options,
            layer,
            NullLogger.Instance);

        Assert.Empty(names);
        Assert.Empty(types);

        using var verify = new DuckDBConnection($"Data Source={_dbPath};ACCESS_MODE=READ_ONLY");
        verify.Open();
        using var cmd = verify.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM parcels";
        Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("httpfs", "INSTALL httpfs", "LOAD httpfs")]
    [InlineData("azure", "INSTALL azure", "LOAD azure")]
    public void ResolveExtensionBootstrapCommands_AllowlistedExtension_ReturnsStaticLiterals(
        string extension, string expectedInstall, string expectedLoad)
    {
        var (installSql, loadSql) = ServiceCollectionExtensions.ResolveExtensionBootstrapCommands(extension);

        Assert.Equal(expectedInstall, installSql);
        Assert.Equal(expectedLoad, loadSql);
    }

    [Theory]
    [InlineData("spatial")]
    [InlineData("httpfs; DROP TABLE parcels")]
    public void ResolveExtensionBootstrapCommands_UnknownExtension_ThrowsInvalidOperationException(string extension)
    {
        Assert.Throws<InvalidOperationException>(
            () => ServiceCollectionExtensions.ResolveExtensionBootstrapCommands(extension));
    }

    [Fact]
    public void BuildSetExtensionDirectorySql_SingleQuoteInPath_EscapesLiteral()
    {
        var sql = ServiceCollectionExtensions.BuildSetExtensionDirectorySql("/tmp/o'reilly/ext");

        Assert.Equal("SET extension_directory='/tmp/o''reilly/ext'", sql);
    }
}
