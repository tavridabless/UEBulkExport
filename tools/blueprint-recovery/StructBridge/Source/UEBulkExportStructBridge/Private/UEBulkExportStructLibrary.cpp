#include "UEBulkExportStructLibrary.h"

#include "Kismet2/StructureEditorUtils.h"
#include "Modules/ModuleManager.h"
#include "UserDefinedStructure/UserDefinedStructEditorData.h"
#include "UObject/StructOnScope.h"
#include "UObject/UnrealType.h"

IMPLEMENT_MODULE(FDefaultModuleImpl, UEBulkExportStructBridge)

TArray<FName> UUEBulkExportStructLibrary::ConfigureUserDefinedStruct(UUserDefinedStruct* Structure,
    const TArray<FString>& FieldNames, const TArray<FEdGraphPinType>& PinTypes,
    const TArray<FString>& TextDefaults)
{
    if (!Structure || FieldNames.IsEmpty() || FieldNames.Num() != PinTypes.Num() ||
        FieldNames.Num() != TextDefaults.Num())
    {
        return {};
    }

    const auto* InitialFields = FStructureEditorUtils::GetVarDescPtr(Structure);
    if (!InitialFields || InitialFields->Num() != 1)
    {
        return {};
    }
    // The factory creates a placeholder Boolean. Keep it until a real field has been added.
    const FGuid Placeholder = (*InitialFields)[0].VarGuid;
    TArray<FName> InternalNames;
    for (int32 Index = 0; Index < FieldNames.Num(); ++Index)
    {
        if (!FStructureEditorUtils::AddVariable(Structure, PinTypes[Index]))
        {
            return {};
        }
        const FGuid Field = FStructureEditorUtils::GetVarDesc(Structure).Last().VarGuid;
        if (!FStructureEditorUtils::RenameVariable(Structure, Field, FieldNames[Index]) ||
            (!TextDefaults[Index].IsEmpty() &&
             !FStructureEditorUtils::ChangeVariableDefaultValue(Structure, Field, TextDefaults[Index])))
        {
            return {};
        }
        InternalNames.Add(FStructureEditorUtils::GetVarDesc(Structure).Last().VarName);
    }
    if (!FStructureEditorUtils::RemoveVariable(Structure, Placeholder) || Structure->Status != UDSS_UpToDate)
    {
        return {};
    }
    return InternalNames;
}

bool UUEBulkExportStructLibrary::SetStructPropertyDefaults(UObject* Cdo, FName PropertyName,
    const TArray<FString>& FieldNames, const TArray<FString>& TextValues)
{
    if (!Cdo || !Cdo->HasAnyFlags(RF_ClassDefaultObject) || FieldNames.Num() != TextValues.Num())
    {
        return false;
    }
    const auto* Property = FindFProperty<FStructProperty>(Cdo->GetClass(), PropertyName);
    const auto* Structure = Property ? Cast<UUserDefinedStruct>(Property->Struct) : nullptr;
    if (!Structure || Property->ArrayDim != 1)
    {
        return false;
    }

    void* Target = Property->ContainerPtrToValuePtr<void>(Cdo);
    FStructOnScope StagedValue(Structure);
    void* Staged = StagedValue.GetStructMemory();
    Structure->CopyScriptStruct(Staged, Target);
    for (int32 Index = 0; Index < FieldNames.Num(); ++Index)
    {
        const FProperty* Field = FStructureEditorUtils::GetPropertyByFriendlyName(Structure, FieldNames[Index]);
        const TCHAR* End = Field ? Field->ImportText_InContainer(*TextValues[Index], Staged, Cdo, PPF_None) : nullptr;
        if (!End || *End)
        {
            return false;
        }
    }
    Cdo->Modify();
    Structure->CopyScriptStruct(Target, Staged);
    Cdo->MarkPackageDirty();
    return true;
}
