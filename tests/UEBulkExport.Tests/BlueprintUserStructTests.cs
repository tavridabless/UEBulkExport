namespace UEBulkExport.Tests;

public sealed class BlueprintUserStructTests
{
    private const string Owner = "/Game/Pickups/BP_Pickup.BP_Pickup_C";
    private const string Function = Owner + ":GetPickupData";
    private const string StructType = "/Game/Pickups/S_PropertiesPickup.S_PropertiesPickup";
    private const string Property = "PropertiesPickup";
    private const string NameField = "Name_1_3D512E6288134FD68B715B70C375A459";
    private const string AmountField = "Amount_2_546F26DAE06E42089F6860E04468962D";
    private const string DescField = "Description_3_B9EFBCCA915442D38C3775283015B849";

    [Fact]
    public void Recovers_stateful_struct_through_the_batch_and_linked_plan()
    {
        var source = Pickup(Bytecode());
        var report = new BlueprintRecoveryReport(1, 1, 0, 0, 0, false, false, false, [source], [], 0);
        var batch = BlueprintRecovery.CreateBatchReconstruction(report);
        var plan = Assert.Single(batch.Blueprints);
        var linked = Assert.Single(BlueprintRecovery.CreateLinkedReconstruction([source], Owner).Blueprints);
        Assert.Equal(Assert.Single(plan.Functions).Body, Assert.Single(linked.Functions).Body);
        Assert.Equal(1, batch.Coverage!.Summary.FunctionsReconstructed);
        Assert.False(batch.Coverage.Summary.HasGaps);

        var structure = Assert.Single(plan.Structs!);
        Assert.Equal(StructType, structure.SourcePath);
        Assert.Equal(new[] { "name", "int", "text" }, structure.Fields.Select(field => field.Type));
        Assert.Equal(12, structure.Fields[1].DefaultValue);
        Assert.Equal(new BlueprintReconstructionText("A spare key", "Pickup", "Spare"),
            structure.Fields[2].DefaultValue);
        var variable = Assert.Single(plan.Variables);
        var defaults = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(variable.DefaultValue);
        Assert.Equal(5, defaults["Amount"]);
        Assert.Equal("CopperKey", defaults["Name"]);
        var function = Assert.Single(plan.Functions);
        Assert.Empty(function.Inputs);
        Assert.Equal(StructType, Assert.Single(function.Outputs).TypeReference);
        Assert.False(function.Pure);
        Assert.Equal("user-struct-member-subtract-write-return", function.Body.Kind);
        Assert.Equal("Amount", function.Body.Member);
        Assert.Equal(Property, function.Body.Property);
        Assert.Equal(1, function.Body.Value);
    }

    [Theory]
    [InlineData("wrong field")]
    [InlineData("wrong property")]
    [InlineData("missing field")]
    [InlineData("missing write")]
    public void Declines_a_struct_body_without_equivalent_state_and_preserved_fields(string change)
    {
        var instructions = Bytecode().ToList();
        if (change == "wrong field") instructions[3] = Assign(132, Member(DescField, Local("NewValue")), Member(NameField, Instance()));
        if (change == "wrong property") instructions[3] = Assign(132, Member(DescField, Local("NewValue")),
            Member(DescField, Instance() with { ReferenceOwner = "/Game/Other.Other_C" }));
        if (change == "missing field") instructions.RemoveAt(3);
        if (change == "missing write") instructions.RemoveAt(4);

        var plan = BlueprintRecovery.CreateReconstruction(Pickup(instructions));

        Assert.Empty(plan.Functions);
        Assert.Contains(plan.Omissions, omission => omission.Contains("GetPickupData", StringComparison.Ordinal));
    }

    private static BlueprintRecoveryClass Pickup(IReadOnlyList<BlueprintRecoveryInstruction> instructions) =>
        new("Pickup/Content/Pickups/BP_Pickup.uasset", "BP_Pickup_C", Owner, "/Script/Engine.Actor",
            [new(Property, "StructProperty", "Edit, BlueprintVisible", 1, null, BlueprintDefaultStatus.Serialized, "test")
            {
                TypeReference = StructType,
                StructDefault = new Dictionary<string, BlueprintRecoveryStructFieldValue>
                {
                    [NameField] = new("CopperKey", BlueprintDefaultStatus.Serialized),
                    [AmountField] = new(5, BlueprintDefaultStatus.Serialized),
                    [DescField] = new("Opens the copper door", BlueprintDefaultStatus.Serialized)
                    {
                        TextIdentity = new("Pickup", "Copper")
                    }
                }
            }],
            [new("GetPickupData", Function, "FUNC_Public, FUNC_BlueprintCallable", BlueprintBytecodeStatus.Decoded,
                [new("ReturnValue", "StructProperty", "Parm, ReturnParm", 1, BlueprintParameterDirection.Return, "test")
                { TypeReference = StructType }],
                instructions, [], null, false, true)
            {
                LocalVariables = [new("Delta", "IntProperty", 1), new("NewValue", "StructProperty", 1) { TypeReference = StructType }]
            }], null, true)
        {
            UserStructs = [new(StructType, [
                new("Name", NameField, "NameProperty", "SpareKey", BlueprintDefaultStatus.Serialized),
                new("Amount", AmountField, "IntProperty", 12, BlueprintDefaultStatus.Serialized),
                new("Description", DescField, "TextProperty", "A spare key", BlueprintDefaultStatus.Serialized)
                { TextIdentity = new("Pickup", "Spare") }
            ])]
        };

    private static BlueprintRecoveryInstruction[] Bytecode() =>
    [
        Assign(0, Local("Delta"), new(18, "EX_CallMath",
            [Member(AmountField, Instance()), new(45, "EX_IntConst", [], null, 1, null)],
            "/Script/Engine.KismetMathLibrary:Subtract_IntInt", null, null)
        { ReferenceOwner = "/Script/Engine.KismetMathLibrary", ReferenceName = "Subtract_IntInt" }),
        Assign(51, Member(NameField, Local("NewValue")), Member(NameField, Instance())),
        Assign(96, Member(AmountField, Local("NewValue")), Local("Delta")),
        Assign(132, Member(DescField, Local("NewValue")), Member(DescField, Instance())),
        Assign(177, Instance(), Local("NewValue")),
        Assign(204, Out(), Instance()),
        new(231, "EX_Return", [Out()], null, null, null),
        new(241, "EX_EndOfScript", [], null, null, null)
    ];

    private static BlueprintRecoveryInstruction Assign(int offset, BlueprintRecoveryInstruction target, BlueprintRecoveryInstruction value) =>
        new(offset, "EX_Let", [target, value], null, null, null);
    private static BlueprintRecoveryInstruction Member(string name, BlueprintRecoveryInstruction record) =>
        new(9, "EX_StructMemberContext", [record], name, null, null) { ReferenceOwner = StructType };
    private static BlueprintRecoveryInstruction Instance() =>
        new(18, "EX_InstanceVariable", [], Property, null, null)
        { ReferenceOwner = Owner, ReferenceKind = BlueprintRecoveryScan.BlueprintInstanceProperty };
    private static BlueprintRecoveryInstruction Local(string name) =>
        new(9, "EX_LocalVariable", [], name, null, null) { ReferenceOwner = Function };
    private static BlueprintRecoveryInstruction Out() =>
        new(9, "EX_LocalOutVariable", [], "ReturnValue", null, null) { ReferenceOwner = Function };
}
