using System.Text.Json.Serialization;
using CUE4Parse.UE4.Kismet;

namespace UEBulkExport;

public static partial class BlueprintRecovery
{
    private const string UserStructPinType = "user-struct";
    private const string UserStructSubtractBody = "user-struct-member-subtract-write-return";

    private static BlueprintRecoveryUserStruct? FindUserStruct(BlueprintRecoveryClass source, BlueprintRecoveryVariable variable) =>
        variable is { Type: "StructProperty", TypeReference: { } path } && !path.StartsWith("/Script/", StringComparison.Ordinal)
            ? source.UserStructs.FirstOrDefault(item => item.Path == path && CanProjectUserStruct(item))
            : null;

    private static bool CanProjectUserStruct(BlueprintRecoveryUserStruct source)
    {
        if (source.Fields.Count is < 1 or > 64 || GetReconstructionFolder(source.Path) is null ||
            !IsIdentifier(source.Path[(source.Path.LastIndexOf('.') + 1)..]))
            return false;
        return source.Fields.All(field => IsIdentifier(field.Name) && GetUserStructFieldType(field.Type) is not null) &&
               source.Fields.Select(field => field.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == source.Fields.Count &&
               source.Fields.Select(field => field.SerializedName).Distinct(StringComparer.Ordinal).Count() == source.Fields.Count;
    }

    private static BlueprintReconstructionStruct ProjectUserStruct(BlueprintRecoveryUserStruct source) =>
        new(source.Path, source.Path[(source.Path.LastIndexOf('.') + 1)..], GetReconstructionFolder(source.Path)!,
            source.Fields.Select(field => new BlueprintReconstructionStructField(field.Name, GetUserStructFieldType(field.Type)!,
                PlanStructValue(field.Type, field.DefaultStatus, field.DefaultValue, field.TextIdentity))).ToArray());

    private static BlueprintReconstructionVariable PlanUserStructVariable(BlueprintRecoveryVariable variable,
        BlueprintRecoveryUserStruct structure, List<string> omissions)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var field in structure.Fields)
        {
            if (variable.StructDefault?.GetValueOrDefault(field.SerializedName) is { } item &&
                PlanStructValue(field.Type, item.Status, item.Value, item.TextIdentity) is { } value)
                values.Add(field.Name, value);
            else
                omissions.Add($"Variable {variable.Name}.{field.Name}: original default value could not be carried into the plan.");
        }
        return new(variable.Name, UserStructPinType, values.Count > 0 ? values : null, structure.Path);
    }

    private static string? GetUserStructFieldType(string type) => type switch
    {
        "TextProperty" => "text",
        "StrProperty" or "NameProperty" or "IntProperty" => GetReconstructionType(type),
        _ => null
    };

    private static object? PlanStructValue(string type, BlueprintDefaultStatus status, object? value,
        BlueprintRecoveryTextIdentity? textIdentity)
    {
        if (status is not (BlueprintDefaultStatus.Serialized or BlueprintDefaultStatus.NotSerialized)) return null;
        if (type == "TextProperty" && value is string text)
            return new BlueprintReconstructionText(text, textIdentity?.Namespace, textIdentity?.Key);
        return MatchesType(value, GetUserStructFieldType(type)!) ? value : null;
    }

    private static BlueprintReconstructionBody? GetUserStructSubtractBody(BlueprintRecoveryClass source,
        IReadOnlyList<BlueprintReconstructionVariable> variables, BlueprintRecoveryFunction function,
        IReadOnlyList<BlueprintRecoveryParameter> parameters)
    {
        if (function.Pure || !CanMatchBody(function) ||
            parameters is not [{ Type: "StructProperty", TypeReference: { } typePath, ArrayDimension: 1,
                Direction: BlueprintParameterDirection.Return or BlueprintParameterDirection.Output } output])
            return null;
        var instructions = function.Instructions;
        if (instructions.Count < 5 || !HasOrderedOffsets(instructions) ||
            instructions[^4] is not { Opcode: nameof(EExprToken.EX_Let), Operands: [var target, var value] } ||
            FindInstanceProperty(source, variables, target) is not { Type: UserStructPinType, TypeReference: { } owner } property ||
            owner != typePath || source.UserStructs.FirstOrDefault(item => item.Path == typePath) is not { } structure ||
            value.Reference is not { } local || !IsLocalInput(value, local, function.Path) ||
            !IsDeclaredLocal(function, local, "StructProperty", typePath) ||
            ReadTypedReturn(function, output) is not { } returned ||
            !IsInstance(property, returned) && !IsLocalInput(returned, local, function.Path))
            return null;

        // The function must build the entire new record before its only write to the instance.
        // Treating a partial sequence as a Make Struct could discard fields or side effects.
        var start = instructions.Count - 4 - structure.Fields.Count;
        if (start is not (0 or 1)) return null;
        BlueprintRecoveryInstruction? temporary = null;
        string? temporaryName = null;
        if (start == 1)
        {
            temporary = ReadTemporaryIntegerAssignment(function, instructions[0], out temporaryName);
            if (temporary is null) return null;
        }

        var fields = structure.Fields.ToDictionary(field => field.SerializedName, StringComparer.Ordinal);
        string? changed = null;
        object? subtrahend = null;
        for (var index = start; index < instructions.Count - 4; index++)
        {
            if (instructions[index] is not { Opcode: nameof(EExprToken.EX_Let), Operands: [var destination, var assigned] } ||
                !TryReadMember(destination, out var fieldName, out var localContext) ||
                !fields.Remove(fieldName, out var field) || !IsLocalInput(localContext, local, function.Path))
                return null;
            if (IsSameInstanceMember(assigned, fieldName)) continue;
            if (temporary is not null && !IsLocalInput(assigned, temporaryName!, function.Path)) return null;
            var subtraction = temporary ?? assigned;
            if (changed is not null || field.Type != "IntProperty" ||
                !TryReadNativeIntegerSubtract(subtraction, out var left, out var right) ||
                !IsSameInstanceMember(left, fieldName) || !IsLiteral(right, "int"))
                return null;
            changed = field.Name;
            subtrahend = right.Value;
        }

        return changed is null ? null : new(UserStructSubtractBody, subtrahend, null, Property: property.Name, Member: changed);

        bool IsInstance(BlueprintReconstructionVariable member, BlueprintRecoveryInstruction expression) =>
            expression.Reference == member.Name && FindInstanceProperty(source, variables, expression) == member;

        bool IsSameInstanceMember(BlueprintRecoveryInstruction expression, string name) =>
            TryReadMember(expression, out var reference, out var context) && reference == name && IsInstance(property, context);

        bool TryReadMember(BlueprintRecoveryInstruction expression, out string name, out BlueprintRecoveryInstruction context)
        {
            if (expression is { Opcode: nameof(EExprToken.EX_StructMemberContext), Reference: { } member,
                Operands: [var operand] } && expression.ReferenceOwner == typePath)
            {
                name = member;
                context = operand;
                return true;
            }
            name = null!;
            context = null!;
            return false;
        }
    }
}

internal sealed record BlueprintReconstructionStruct(string SourcePath, string Name, string DestinationFolder,
    IReadOnlyList<BlueprintReconstructionStructField> Fields);
internal sealed record BlueprintReconstructionStructField(string Name, string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? DefaultValue);
internal sealed record BlueprintReconstructionText(string Source,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Namespace,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key);
