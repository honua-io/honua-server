// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text;

namespace Honua.TestKit.Infrastructure;

public sealed class InMemoryMigrationAssembly : Assembly
{
    private readonly AssemblyName _name;
    private readonly Dictionary<string, string> _scripts;

    public InMemoryMigrationAssembly(string assemblyName, params (string Name, string Sql)[] scripts)
    {
        _name = new AssemblyName(assemblyName);
        _scripts = scripts.ToDictionary(
            script => $"{assemblyName}.Migrations.{script.Name}",
            script => script.Sql,
            StringComparer.Ordinal);
    }

    public override AssemblyName GetName() => _name;

    public override string[] GetManifestResourceNames() => [.. _scripts.Keys];

    public override Stream? GetManifestResourceStream(string name)
        => _scripts.TryGetValue(name, out var sql)
            ? new MemoryStream(Encoding.UTF8.GetBytes(sql))
            : null;
}
