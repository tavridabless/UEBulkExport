using CUE4Parse.UE4.Kismet;

namespace UEBulkExport;

public static partial class BlueprintRecovery
{
    private const string KismetMathLibrary = "/Script/Engine.KismetMathLibrary";
    private const string SubtractIntFunction = "Subtract_IntInt";
    internal const string IntPointType = "/Script/CoreUObject.IntPoint";
    private const string IntPointSubtractBody = "intpoint-member-subtract-return";

    private static BlueprintReconstructionBody? GetIntegerSubtractBody(BlueprintRecoveryFunction function,
        IReadOnlyList<BlueprintRecoveryParameter> parameters)
    {
        if (!CanMatchBody(function) || !TryReadInputAndReturn(parameters, out var input, out var output) ||
            input.Type != "IntProperty" || output.Type != "IntProperty")
            return null;

        var instructions = function.Instructions;
        if (instructions.Count is not (2 or 3 or 4) || !HasOrderedOffsets(instructions)) return null;
        var expression = instructions.Count == 2 ? ReadReturnExpression(instructions, output.Name) : ReadTypedReturn(function, output);
        if (instructions.Count == 4)
        {
            var assigned = ReadTemporaryIntegerAssignment(function, instructions[0], out var local);
            if (expression is null || !IsLocalInput(expression, local, function.Path)) return null;
            expression = assigned;
        }
        if (expression is null || !TryReadNativeIntegerSubtract(expression, out var left, out var right) ||
            !IsLocalInput(left, input.Name, function.Path) || !IsLiteral(right, "int"))
            return null;

        return new BlueprintReconstructionBody("integer-subtract-return", right.Value, null, Parameter: input.Name);
    }

    private static BlueprintReconstructionBody? GetIntPointSubtractBody(BlueprintRecoveryFunction function,
        IReadOnlyList<BlueprintRecoveryParameter> parameters)
    {
        if (!CanMatchBody(function) || !TryReadValueInputAndReturn(parameters, out var input, out var output) ||
            input is not { Type: "StructProperty", TypeReference: IntPointType } ||
            output is not { Type: "StructProperty", TypeReference: IntPointType })
            return null;

        // A cooked Make IntPoint must assign both members of a local IntPoint before returning it.
        // The unchanged member must come from the matching field of the original input.
        var instructions = function.Instructions;
        if (instructions.Count is not (5 or 6) || !HasOrderedOffsets(instructions) ||
            ReadTypedReturn(function, output) is not { Reference: { } point } value ||
            !IsLocalInput(value, point, function.Path) || !IsDeclaredLocal(function, point, "StructProperty", IntPointType) ||
            instructions[^5] is not { Opcode: nameof(EExprToken.EX_Let), Operands: [var firstDestination, var firstSource] } ||
            instructions[^4] is not { Opcode: nameof(EExprToken.EX_Let), Operands: [var secondDestination, var secondSource] } ||
            ReadIntPointField(firstDestination, point, function.Path) is not { } firstField ||
            ReadIntPointField(secondDestination, point, function.Path) is not { } secondField || firstField == secondField)
            return null;

        var first = (Field: firstField, Source: firstSource);
        var second = (Field: secondField, Source: secondSource);
        if (ReadIntPointField(first.Source, input.Name, function.Path) == first.Field)
            (first, second) = (second, first);
        if (ReadIntPointField(second.Source, input.Name, function.Path) != second.Field)
            return null;

        var subtraction = first.Source;
        if (instructions.Count == 6)
        {
            var temporary = ReadTemporaryIntegerAssignment(function, instructions[0], out var local);
            if (temporary is null || !IsLocalInput(subtraction, local, function.Path)) return null;
            subtraction = temporary;
        }
        if (!TryReadNativeIntegerSubtract(subtraction, out var left, out var right) ||
            ReadIntPointField(left, input.Name, function.Path) != first.Field || !IsLiteral(right, "int"))
            return null;

        return new BlueprintReconstructionBody(IntPointSubtractBody, right.Value, null, Parameter: input.Name, Property: first.Field);
    }

    private static BlueprintRecoveryInstruction? ReadTemporaryIntegerAssignment(BlueprintRecoveryFunction function,
        BlueprintRecoveryInstruction instruction, out string local)
    {
        local = string.Empty;
        if (instruction is not { Opcode: nameof(EExprToken.EX_Let), Operands: [var destination, var assigned] } ||
            destination.Reference is not { } name || !IsLocalInput(destination, name, function.Path) ||
            !IsDeclaredLocal(function, name, "IntProperty"))
            return null;
        local = name;
        return assigned;
    }

    private static BlueprintRecoveryInstruction? ReadTypedReturn(BlueprintRecoveryFunction function,
        BlueprintRecoveryParameter output)
    {
        var instructions = function.Instructions;
        if (instructions[^3] is not { Opcode: nameof(EExprToken.EX_Let), Operands: [var destination, var value] } ||
            instructions[^2] is not { Opcode: nameof(EExprToken.EX_Return), Operands: [var result] } ||
            instructions[^1] is not { Opcode: nameof(EExprToken.EX_EndOfScript), Operands.Count: 0 } ||
            !IsOutput(destination, output.Name) || destination.ReferenceOwner != function.Path ||
            !IsOutput(result, output.Name) || result.ReferenceOwner != function.Path)
            return null;
        return value;
    }

    private static bool HasOrderedOffsets(IReadOnlyList<BlueprintRecoveryInstruction> instructions)
    {
        if (instructions[0].Offset != 0) return false;
        for (var index = 1; index < instructions.Count; index++)
        {
            if (instructions[index].Offset <= instructions[index - 1].Offset) return false;
        }
        return true;
    }

    private static bool IsDeclaredLocal(BlueprintRecoveryFunction function, string name, string type, string? typeReference = null) =>
        !function.Parameters.Any(parameter => name.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase)) &&
        function.LocalVariables.Any(variable => variable.Name == name && variable.ArrayDimension == 1 &&
                                                variable.Type == type && variable.TypeReference == typeReference);

    private static bool IsLocalInput(BlueprintRecoveryInstruction expression, string name, string functionPath) =>
        IsInput(expression, name) && expression.ReferenceOwner == functionPath;

    private static string? ReadIntPointField(BlueprintRecoveryInstruction expression, string point, string functionPath) =>
        expression is { Opcode: nameof(EExprToken.EX_StructMemberContext), ReferenceOwner: IntPointType,
            Reference: "X" or "Y", Operands: [var context] } && IsLocalInput(context, point, functionPath) ? expression.Reference : null;

    private static bool TryReadNativeIntegerSubtract(BlueprintRecoveryInstruction expression,
        out BlueprintRecoveryInstruction left, out BlueprintRecoveryInstruction right)
    {
        if (expression is
            {
                Opcode: nameof(EExprToken.EX_CallMath), Reference: KismetMathLibrary + ":" + SubtractIntFunction,
                ReferenceOwner: KismetMathLibrary, ReferenceName: SubtractIntFunction,
                Operands: [var first, var second]
            })
        {
            left = first;
            right = second;
            return true;
        }
        left = right = null!;
        return false;
    }
}
