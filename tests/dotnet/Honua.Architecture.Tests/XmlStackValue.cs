// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Honua.Architecture.Tests;

// Finds the declared type of the value an instruction takes from the top of the evaluation stack.
internal static class XmlStackValue
{
    public static TypeReference? TypeBefore(MethodDefinition method, Instruction instruction)
    {
        var source = SkipNullCheck(method.Body, instruction);
        while (source?.OpCode.Code is Code.Dup or Code.Nop)
        {
            source = source.Previous;
        }

        return source is null ? null : TypeOf(method, source);
    }

    // `value?.ToString()` branches past a null result to the call, so the value sits before that branch.
    private static Instruction? SkipNullCheck(MethodBody body, Instruction instruction)
        => body.Instructions.FirstOrDefault(candidate =>
            candidate.Operand == instruction && (candidate.OpCode.Code is Code.Brtrue or Code.Brtrue_S))?.Previous
           ?? instruction.Previous;

    private static TypeReference? TypeOf(MethodDefinition method, Instruction source)
        => source.Operand switch
        {
            MethodReference { Name: ".ctor" } constructor => constructor.DeclaringType,
            MethodReference called => ResolveReturnType(called),
            FieldReference field => field.FieldType,
            VariableDefinition variable => variable.VariableType,
            ParameterDefinition parameter => parameter.ParameterType,
            TypeReference type when source.OpCode.Code is Code.Castclass or Code.Isinst => type,
            _ => TypeOfNumberedSlot(method, source.OpCode.Code),
        };

    private static TypeReference? ResolveReturnType(MethodReference method)
        => method.ReturnType is not GenericParameter parameter
            ? method.ReturnType
            : parameter.Type == GenericParameterType.Method
                ? (method as GenericInstanceMethod)?.GenericArguments[parameter.Position]
                : (method.DeclaringType as GenericInstanceType)?.GenericArguments[parameter.Position];

    private static TypeReference? TypeOfNumberedSlot(MethodDefinition method, Code code)
        => code switch
        {
            >= Code.Ldloc_0 and <= Code.Ldloc_3 => method.Body.Variables[code - Code.Ldloc_0].VariableType,
            >= Code.Ldarg_0 and <= Code.Ldarg_3 => TypeOfArgument(method, code - Code.Ldarg_0),
            _ => null,
        };

    private static TypeReference? TypeOfArgument(MethodDefinition method, int index)
        => !method.HasThis
            ? method.Parameters[index].ParameterType
            : index == 0 ? method.DeclaringType : method.Parameters[index - 1].ParameterType;
}
