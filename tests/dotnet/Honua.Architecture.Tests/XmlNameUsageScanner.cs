// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Honua.Architecture.Tests;

internal sealed record XmlMemberUse(string DeclaringType, string Method, string Member)
{
    public override string ToString() => $"{DeclaringType}.{Method} -> {Member}";
}

internal sealed record XmlNameUsage(
    IReadOnlyList<XmlMemberUse> LiteralNames,
    IReadOnlyList<XmlMemberUse> ComputedNames,
    IReadOnlyList<XmlMemberUse> StoredNameReads);

// Reads the compiled product assemblies, where constants are already resolved to their values.
internal static class XmlNameUsageScanner
{
    // A namespace object of a document is reached only through one of these, so its own members are not listed.
    private static readonly HashSet<string> StoredNameMembers = new(StringComparer.Ordinal)
    {
        "XName.get_Namespace",
        "XName.get_NamespaceName",
        "XName.ToString",
        "XAttribute.ToString",
        "XAttribute.get_IsNamespaceDeclaration",
        "XElement.GetDefaultNamespace",
        "XElement.GetPrefixOfNamespace",
        "XElement.GetNamespaceOfPrefix",
        "XElement.Load",
        "XElement.LoadAsync",
        "XElement.Parse",
        "XElement.Save",
        "XElement.WriteTo",
        "XDocument.Load",
        "XDocument.LoadAsync",
        "XDocument.Parse",
        "XDocument.Save",
        "XDocument.WriteTo",
        "XNode.ReadFrom",
        "XNode.CreateReader",
        "XNode.ToString",
        "XNode.WriteTo",
        "XNode.DeepEquals",
        "XNode.get_EqualityComparer",
        "XNodeEqualityComparer.Equals",
        "XNodeEqualityComparer.GetHashCode",
        "Extensions.CreateNavigator",
        "Extensions.XPathEvaluate",
        "Extensions.XPathSelectElement",
        "Extensions.XPathSelectElements",
        "OutputXmlWriter.Serialize",
    };

    private static readonly Dictionary<string, string> TypesWithStoredNames = new(StringComparer.Ordinal)
    {
        [nameof(XName)] = nameof(XName),
        [nameof(XAttribute)] = nameof(XAttribute),
        [nameof(XObject)] = nameof(XNode),
        [nameof(XNode)] = nameof(XNode),
        [nameof(XContainer)] = nameof(XNode),
        [nameof(XElement)] = nameof(XNode),
        [nameof(XDocument)] = nameof(XNode),
    };

    public static XmlNameUsage Scan(IEnumerable<string> assemblyPaths)
    {
        var literalNames = new List<XmlMemberUse>();
        var computedNames = new List<XmlMemberUse>();
        var storedNameReads = new List<XmlMemberUse>();
        foreach (var (method, call) in assemblyPaths.SelectMany(ReadCalls))
        {
            var member = DescribeTextConversion(method, call) ?? Describe((MethodReference)call.Operand);
            if (StoredNameMembers.Contains(member))
            {
                storedNameReads.Add(UseOf(method, member));
            }

            if (!CreatesName((MethodReference)call.Operand))
            {
                continue;
            }

            if (FindLiteralLocalName(method.Body, call) is { } literal)
            {
                literalNames.Add(UseOf(method, literal[(literal.LastIndexOf('}') + 1)..]));
            }
            else
            {
                computedNames.Add(UseOf(method, member));
            }
        }

        return new XmlNameUsage(literalNames, computedNames, storedNameReads);
    }

    private static List<(MethodDefinition Method, Instruction Call)> ReadCalls(string assemblyPath)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath);
        return assembly.MainModule.GetTypes()
            .SelectMany(static type => type.Methods)
            .Where(static method => method.HasBody)
            .SelectMany(static method => method.Body.Instructions
                .Where(static instruction => instruction.Operand is MethodReference)
                .Select(instruction => (method, instruction)))
            .ToList();
    }

    private static bool CreatesName(MethodReference method)
        => method.DeclaringType.Namespace == typeof(XName).Namespace
           && (method.DeclaringType.Name, method.Name) is
               (nameof(XName), "op_Implicit" or nameof(XName.Get)) or
               (nameof(XNamespace), "op_Addition" or nameof(XNamespace.GetName));

    // The local name is the last argument, except for XName.Get(localName, namespaceName). A branch into the
    // argument list means the name depends on a condition, so it counts as computed.
    private static string? FindLiteralLocalName(MethodBody body, Instruction call)
    {
        var method = (MethodReference)call.Operand;
        var namespaceFollowsLocalName = method.Name == nameof(XName.Get) && method.Parameters.Count == 2;
        var lastArgument = call.Previous;
        var localName = namespaceFollowsLocalName ? lastArgument?.Previous : lastArgument;
        return localName?.OpCode == OpCodes.Ldstr
               && !IsBranchTarget(body, call)
               && !(namespaceFollowsLocalName && IsBranchTarget(body, lastArgument!))
            ? (string)localName.Operand
            : null;
    }

    private static bool IsBranchTarget(MethodBody body, Instruction target)
        => body.Instructions.Any(instruction =>
            instruction.Operand == target
            || (instruction.Operand is Instruction[] targets && targets.Contains(target)));

    private static XmlMemberUse UseOf(MethodDefinition method, string member)
    {
        var type = method.DeclaringType;
        while (type.DeclaringType is not null)
        {
            type = type.DeclaringType;
        }

        return new XmlMemberUse(type.Name, method.Name, member);
    }

    // The compiler calls Object.ToString for an override, and passes a value to an interpolated string or an
    // object parameter without calling ToString at all, so the converted type comes from the value on the stack.
    private static string? DescribeTextConversion(MethodDefinition caller, Instruction call)
    {
        var method = (MethodReference)call.Operand;
        var convertedType = method switch
        {
            GenericInstanceMethod { Name: "AppendFormatted" } formatted => formatted.GenericArguments[0].Name,
            { Name: nameof(ToString), HasThis: true, Parameters.Count: 0 } => XmlStackValue.TypeBefore(caller, call)?.Name,
            { Parameters: [.., { ParameterType.FullName: "System.Object" }] } when !IsRecordPrinter(caller)
                => XmlStackValue.TypeBefore(caller, call)?.Name,
            _ => null,
        };
        return convertedType is not null
               && TypesWithStoredNames.TryGetValue(convertedType, out var declaringType)
               && !AddsToTree(method, declaringType)
            ? $"{declaringType}.{nameof(ToString)}"
            : null;
    }

    // The compiler writes this method for every record; no document is built from its text.
    private static bool IsRecordPrinter(MethodDefinition caller) => caller.Name == "PrintMembers";

    // A tree takes nodes and attributes as they are and turns only a name into text.
    private static bool AddsToTree(MethodReference method, string valueType)
        => method.DeclaringType.Namespace == typeof(XNode).Namespace
           && method.Name != nameof(ToString)
           && valueType != nameof(XName);

    private static string Describe(MethodReference method)
    {
        var typeArguments = method is GenericInstanceMethod generic
            ? $"<{string.Join(",", generic.GenericArguments.Select(static argument => argument.Name))}>"
            : string.Empty;
        return $"{method.DeclaringType.Name}.{method.Name}{typeArguments}";
    }
}
