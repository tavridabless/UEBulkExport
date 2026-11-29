using System.Globalization;
using System.Text.Json;

namespace UEBulkExport;

internal static class BlueprintPseudocode
{
    public static void Write(BlueprintRecoveryReport report, string path, CancellationToken ct)
    {
        var destination = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temporary = AtomicFile.CreateTemporaryPath(destination);
        try
        {
            using (var writer = new StreamWriter(new FileStream(temporary, FileMode.CreateNew)))
                Write(report, writer, ct);
            ct.ThrowIfCancellationRequested();
            AtomicFile.Publish(temporary, destination);
        }
        finally
        {
            AtomicFile.TryDelete(temporary);
        }
    }

    internal static void Write(BlueprintRecoveryReport report, TextWriter writer, CancellationToken ct)
    {
        writer.WriteLine("Kismet pseudocode (cooked bytecode, hexadecimal VM offsets)");
        writer.WriteLine($"Packages inspected: {report.PackagesInspected}/{report.PackagesSelected}; " +
                         $"skipped: {report.PackagesSkipped}; failed: {report.PackagesFailed}; locked: {report.LockedContainers}");
        writer.WriteLine($"Limits reached: packages={report.PackageLimitReached}, " +
                         $"instructions={report.InstructionLimitReached}, metadata={report.MetadataLimitReached}");
        foreach (var type in report.Classes)
        {
            ct.ThrowIfCancellationRequested();
            writer.WriteLine();
            writer.WriteLine($"class {Quote(type.Path)} parent {Quote(type.Parent)} CDO {Quote(type.DefaultObject)}");
            if (!type.MetadataComplete) writer.WriteLine("  // Partial class metadata");
            foreach (var function in type.Functions)
            {
                ct.ThrowIfCancellationRequested();
                writer.WriteLine();
                writer.Write($"  {Quote(function.Name)}(");
                writer.Write(string.Join(", ", function.Parameters.Select(parameter =>
                    $"{parameter.Direction.ToString().ToLowerInvariant()} {Quote(parameter.TypeReference ?? parameter.Type)} {Quote(parameter.Name)}")));
                writer.WriteLine($") [{function.BytecodeStatus}]");
                if (!function.ParametersComplete) writer.WriteLine("    // Partial parameter metadata");
                if (function.Diagnostic is not null) writer.WriteLine($"    // {Quote(function.Diagnostic)}");

                var statementOffsets = function.Instructions.Select(instruction => (uint) instruction.Offset).ToHashSet();
                foreach (var instruction in function.Instructions)
                {
                    ct.ThrowIfCancellationRequested();
                    writer.WriteLine($"    @{instruction.Offset:X4}  {Expression(instruction, statementOffsets)}");
                }
            }
        }
    }

    private static string Expression(BlueprintRecoveryInstruction instruction, HashSet<uint> statementOffsets)
    {
        var arguments = instruction.Operands;
        string Operand(int index) => Expression(arguments[index], statementOffsets);
        string Target(uint offset) => $"@{offset:X4}" + (statementOffsets.Contains(offset) ? "" : " [outside decoded statements]");

        switch (instruction.Opcode)
        {
            case "EX_Return" when arguments is [{ Opcode: "EX_Nothing" }]:
                return "return";
            case "EX_Return" when arguments.Count == 1:
                return $"return {Operand(0)}";
            case "EX_Let" or "EX_LetBool" or "EX_LetObj" or "EX_LetWeakObjPtr" when arguments.Count == 2:
                return $"{Operand(0)} = {Operand(1)}";
            case "EX_LocalVariable" or "EX_LocalOutVariable" or "EX_InstanceVariable" when instruction.Reference is { } reference:
                var scope = instruction.Opcode switch
                {
                    "EX_LocalOutVariable" => "out",
                    "EX_InstanceVariable" => "self",
                    _ => "local"
                };
                return $"{scope}[{Quote(reference)}]";
            case "EX_StructMemberContext" when instruction.Reference is { } member && arguments.Count == 1:
                return $"{Operand(0)}.member[{Quote(member)}]";
            case "EX_Jump" when instruction.TargetOffset is uint offset:
                return $"goto {Target(offset)}";
            case "EX_JumpIfNot" when arguments.Count == 1 && instruction.TargetOffset is uint offset:
                return $"if !({Operand(0)}) goto {Target(offset)}";
            case "EX_CallMath" when instruction.ReferenceOwner == "/Script/Engine.KismetMathLibrary" &&
                                    instruction.ReferenceName == "Subtract_IntInt" && arguments.Count == 2:
                return $"({Operand(0)} - {Operand(1)})";
            case "EX_IntZero" or "EX_IntOne" or "EX_IntConst" or "EX_IntConstByte" when instruction.Value is int value:
                return value.ToString(CultureInfo.InvariantCulture);
            case "EX_True" or "EX_False" when instruction.Value is bool value:
                return value ? "true" : "false";
        }

        // Preserve the opcode and every projected operand when the listing has no shorthand for it.
        var parts = new List<string>();
        if (instruction.Reference is not null) parts.Add($"ref={Quote(instruction.Reference)}");
        if (instruction.Value is not null) parts.Add($"value={JsonSerializer.Serialize(instruction.Value)}");
        if (instruction.TargetOffset is uint target) parts.Add($"offset=@{target:X4}");
        parts.AddRange(arguments.Select(operand => Expression(operand, statementOffsets)));
        return parts.Count == 0 ? instruction.Opcode : $"{instruction.Opcode}({string.Join(", ", parts)})";
    }

    private static string Quote(string? value) => JsonSerializer.Serialize(value);
}
