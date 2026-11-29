namespace UEBulkExport.Tests;

public sealed class BlueprintArithmeticTests
{
    private const string ClassPath = "/Game/Logic/BP_Logic.BP_Logic_C";
    private const string IntPointPath = "/Script/CoreUObject.IntPoint";
    private const string MathLibrary = "/Script/Engine.KismetMathLibrary";
    private const string MathTemporary = "CallFunc_Subtract_IntInt_ReturnValue";
    private const string PointTemporary = "K2Node_MakeStruct_IntPoint";
    private static readonly BlueprintRecoveryParameter IntInput = new("Input", "IntProperty", "Parm", 1,
        BlueprintParameterDirection.Input, "ChildProperties");
    private static readonly BlueprintRecoveryParameter IntResult = new("ReturnValue", "IntProperty", "Parm, OutParm, ReturnParm", 1,
        BlueprintParameterDirection.Return, "ChildProperties");

    [Fact]
    public void Scalar_subtraction_requires_the_native_function_and_a_typed_local_read_back()
    {
        const string path = ClassPath + ":Decrement";
        var subtraction = Subtract(18, Local(27, "Input", path), Op(36, "EX_IntConst", value: 1));
        var function = Function(path, [IntInput, IntResult], [new(MathTemporary, "IntProperty", 1)], [
            Let(0, Local(9, MathTemporary, path), subtraction),
            .. Return(42, Local(60, MathTemporary, path), path)
        ]);
        var recovered = Assert.Single(Plan(function).Functions);
        Assert.Equal("integer-subtract-return", recovered.Body.Kind);
        Assert.Equal("Input", recovered.Body.Parameter);
        Assert.Equal(1, recovered.Body.Value);
        Assert.True(recovered.Pure);

        var foreignCall = subtraction with { ReferenceOwner = ClassPath };
        var foreignInput = subtraction with { Operands = [Local(27, "Input", ClassPath + ":Other"), subtraction.Operands[1]] };
        var floatLiteral = subtraction with { Operands = [subtraction.Operands[0], Op(36, "EX_FloatConst", value: 1f)] };
        foreach (var unsupported in new[] { foreignCall, foreignInput, floatLiteral })
        {
            var result = Plan(function with
            {
                Instructions = [Let(0, Local(9, MathTemporary, path), unsupported), .. function.Instructions.Skip(1)]
            });
            var stub = Assert.Single(result.Functions).Body;
            Assert.Equal("stub", stub.Kind);
            Assert.NotEmpty(stub.Reason!);
        }
        Assert.Equal("stub", Assert.Single(Plan(function with { LocalVariables = [] }).Functions).Body.Kind);
    }

    [Theory]
    [InlineData("X", "Y")]
    [InlineData("Y", "X")]
    public void IntPoint_recovery_requires_copying_the_unchanged_member_from_the_same_input(string changedField, string unchangedField)
    {
        const string path = ClassPath + ":DecrementPoint";
        var parameters = new[]
        {
            IntInput with { Type = "StructProperty", TypeReference = IntPointPath },
            IntResult with { Type = "StructProperty", TypeReference = IntPointPath }
        };
        var math = Subtract(18, Field(27, changedField, "Input", path), Op(45, "EX_IntOne", value: 1));
        var keep = Let(87, Field(96, unchangedField, PointTemporary, path), Field(114, unchangedField, "Input", path));
        var function = Function(path, parameters, [new(MathTemporary, "IntProperty", 1),
            new(PointTemporary, "StructProperty", 1) { TypeReference = IntPointPath }], [
            Let(0, Local(9, MathTemporary, path), math),
            Let(51, Field(60, changedField, PointTemporary, path), Local(78, MathTemporary, path)), keep,
            .. Return(132, Local(150, PointTemporary, path), path)
        ]);
        var recovered = Assert.Single(Plan(function).Functions);
        Assert.Equal("intpoint-member-subtract-return", recovered.Body.Kind);
        Assert.Equal(changedField, recovered.Body.Property);
        Assert.Equal("Input", recovered.Body.Parameter);
        Assert.Equal(1, recovered.Body.Value);
        Assert.Equal(new BlueprintReconstructionPin("Input", "intpoint"), Assert.Single(recovered.Inputs));
        Assert.Equal(new BlueprintReconstructionPin("ReturnValue", "intpoint"), Assert.Single(recovered.Outputs));

        var foreignField = Field(114, unchangedField, "Input", path) with { ReferenceOwner = null };
        foreach (var incorrect in new[] { Field(114, changedField, "Input", path), foreignField,
            Field(114, unchangedField, PointTemporary, path), Op(114, "EX_IntZero", value: 0) })
        {
            var result = Plan(function with
            {
                Instructions = [.. function.Instructions.Take(2), keep with { Operands = [keep.Operands[0], incorrect] },
                    .. function.Instructions.Skip(3)]
            });
            Assert.Empty(result.Functions);
            Assert.Single(result.Omissions);
        }
        Assert.Empty(Plan(function with { Parameters = [parameters[0], parameters[1] with { TypeReference = "/Game/Other.Other" }] }).Functions);
        Assert.Empty(Plan(function with { LocalVariables = [function.LocalVariables[0], function.LocalVariables[1] with { TypeReference = null }] }).Functions);
    }

    private static BlueprintReconstructionPlan Plan(BlueprintRecoveryFunction function) => BlueprintRecovery.CreateReconstruction(
        new BlueprintRecoveryClass("Game/Logic/BP_Logic.uasset", "BP_Logic_C", ClassPath, BlueprintRecovery.ActorParent,
            [], [function], null, true));

    private static BlueprintRecoveryFunction Function(string path, BlueprintRecoveryParameter[] parameters,
        BlueprintRecoveryLocal[] locals, BlueprintRecoveryInstruction[] instructions) =>
        new(path[(path.LastIndexOf(':') + 1)..], path, "FUNC_Public, FUNC_BlueprintCallable, FUNC_BlueprintPure",
            BlueprintBytecodeStatus.Decoded, parameters, instructions, [], null, true, true) { LocalVariables = locals };

    private static BlueprintRecoveryInstruction Subtract(int offset, BlueprintRecoveryInstruction left, BlueprintRecoveryInstruction right) =>
        Op(offset, "EX_CallMath", MathLibrary + ":Subtract_IntInt", operands: [left, right]) with
        { ReferenceOwner = MathLibrary, ReferenceName = "Subtract_IntInt" };

    private static BlueprintRecoveryInstruction Field(int offset, string member, string local, string path) =>
        Op(offset, "EX_StructMemberContext", member, operands: [Local(offset + 9, local, path)]) with { ReferenceOwner = IntPointPath };

    private static BlueprintRecoveryInstruction Let(int offset, BlueprintRecoveryInstruction destination, BlueprintRecoveryInstruction value) =>
        Op(offset, "EX_Let", operands: [destination, value]);

    private static BlueprintRecoveryInstruction[] Return(int offset, BlueprintRecoveryInstruction value, string path) =>
    [
        Let(offset, Op(offset + 9, "EX_LocalOutVariable", "ReturnValue") with { ReferenceOwner = path }, value),
        Op(offset + 27, "EX_Return", operands: [Op(offset + 28, "EX_LocalOutVariable", "ReturnValue") with { ReferenceOwner = path }]),
        Op(offset + 37, "EX_EndOfScript")
    ];

    private static BlueprintRecoveryInstruction Local(int offset, string name, string path) =>
        Op(offset, "EX_LocalVariable", name) with { ReferenceOwner = path };

    private static BlueprintRecoveryInstruction Op(int offset, string opcode, string? reference = null, object? value = null,
        BlueprintRecoveryInstruction[]? operands = null) => new(offset, opcode, operands ?? [], reference, value, null);
}
