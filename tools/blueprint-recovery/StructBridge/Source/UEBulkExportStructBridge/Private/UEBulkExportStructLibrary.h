#pragma once

#include "EdGraph/EdGraphPin.h"
#include "Kismet/BlueprintFunctionLibrary.h"
#include "UEBulkExportStructLibrary.generated.h"

class UUserDefinedStruct;

UCLASS()
class UUEBulkExportStructLibrary : public UBlueprintFunctionLibrary
{
    GENERATED_BODY()

public:
    UFUNCTION(BlueprintCallable, Category="UEBulkExport|Editor")
    static TArray<FName> ConfigureUserDefinedStruct(UUserDefinedStruct* Structure,
        const TArray<FString>& FieldNames, const TArray<FEdGraphPinType>& PinTypes,
        const TArray<FString>& TextDefaults);

    UFUNCTION(BlueprintCallable, Category="UEBulkExport|Editor")
    static bool SetStructPropertyDefaults(UObject* Cdo, FName PropertyName,
        const TArray<FString>& FieldNames, const TArray<FString>& TextValues);
};
