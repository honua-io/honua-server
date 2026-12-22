// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.TestKit.Attributes;

namespace Honua.Architecture.Tests;

internal static partial class ArchitectureTestHelpers
{
    internal static Assembly ServerAssembly { get; } = ResolveServerAssembly();

    private static Assembly ResolveServerAssembly()
    {
        var assembly = typeof(Honua.Server.Startup.LicensingRegistration).Assembly;
        return assembly.GetName().Name == "Honua.Server"
            ? assembly
            : throw new InvalidOperationException($"The server assembly anchor resolved to {assembly.GetName().Name}.");
    }

    private const BindingFlags TestMemberFlags =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    internal static string FindProjectRoot(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current != null)
        {
            if (File.Exists(CombinePath(current.FullName, "Honua.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Honua.sln from the current test directory.");
    }

    private static readonly Type[] ApiCoverageAttributeTypes =
    [
        typeof(IntegrationTestAttribute),
        typeof(IntegrationTheoryAttribute),
        typeof(Honua.Worker.Gdal.Tests.GdalCliFactAttribute)
    ];

    internal static IEnumerable<Type> GetTypesSafely(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(type => type != null)!;
        }
    }

    internal static IReadOnlyList<Assembly> IntegrationTestAssemblies()
    {
        var baseDir = AppContext.BaseDirectory;
        var inventory = Path.Join(baseDir, "api-surface-assemblies.txt");
        if (!File.Exists(inventory))
        {
            throw new InvalidOperationException("Required test assembly catalog is missing from architecture output.");
        }

        var names = File.ReadAllLines(inventory).Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        if (names.Length == 0)
        {
            throw new InvalidOperationException("Required test assembly catalog is empty.");
        }

        var assemblies = new List<Assembly>();
        foreach (var name in names)
        {
            var path = Path.Combine(baseDir, name);
            if (!File.Exists(path))
            {
                throw new InvalidOperationException($"Required coverage assembly is missing: {name}");
            }

            assemblies.Add(Assembly.LoadFrom(path));
        }

        return assemblies;
    }

    internal static bool IsIntegrationTestMethod(Type type, MethodInfo method)
        => HasApiCoverageAttribute(type) || HasApiCoverageAttribute(method);

    internal static bool IsIntegrationTestClass(Type type)
        => HasApiCoverageAttribute(type) ||
           type.GetMethods(TestMemberFlags).Any(method => IsIntegrationTestMethod(type, method));

    internal static IEnumerable<MethodInfo> IntegrationTestMethods()
    {
        foreach (var testAssembly in IntegrationTestAssemblies())
        {
            foreach (var type in GetTypesSafely(testAssembly))
            {
                foreach (var method in type.GetMethods(TestMemberFlags).Where(method => IsIntegrationTestMethod(type, method)))
                {
                    yield return method;
                }
            }
        }
    }

    private static bool HasApiCoverageAttribute(MemberInfo member)
        => member.CustomAttributes.Any(attribute =>
            ApiCoverageAttributeTypes.Any(type => attribute.AttributeType == type));

}
