using System.Text.Json.Serialization;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.Core.i18N;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;

namespace UEBulkExport;

public sealed record BlueprintRecoveryTextIdentity(string Namespace, string Key);

public sealed record BlueprintRecoveryStructFieldValue(object? Value, BlueprintDefaultStatus Status)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BlueprintRecoveryTextIdentity? TextIdentity { get; init; }
}

public sealed record BlueprintRecoveryStructField(string Name, string SerializedName, string Type, object? DefaultValue,
    BlueprintDefaultStatus DefaultStatus)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BlueprintRecoveryTextIdentity? TextIdentity { get; init; }
}

public sealed record BlueprintRecoveryUserStruct(string Path, IReadOnlyList<BlueprintRecoveryStructField> Fields);

internal sealed partial class BlueprintRecoveryScan
{
    private BlueprintRecoveryUserStruct? ReadUserStruct(ResolvedObject export, string package, string path)
    {
        try
        {
            if (export.Class?.Name.Text != "UserDefinedStruct") return null;
            if (!IsWithinExportSize(export))
            {
                _metadataLimit = true;
                AddDiagnostic(package, path, "The user-defined struct exceeds the export metadata limit.");
                return null;
            }
            var structure = export.Load<UUserDefinedStruct>();
            if (structure is null || structure.Status != EUserDefinedStructureStatus.UDSS_UpToDate)
            {
                AddDiagnostic(package, path, "The user-defined struct has no readable compiled definition.");
                return null;
            }

            var complete = true;
            var properties = ReadProperties(structure, package, path, ref complete);
            if (!complete || properties.Count is 0 or > 64 ||
                properties.Any(property => property.Dimension != 1 || !IsSupportedUserStructField(property.Type)))
                return null;
            var tags = ReadStructTags(structure.DefaultProperties, properties.Select(property => property.Name));
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fields = new List<BlueprintRecoveryStructField>(properties.Count);
            foreach (var property in properties)
            {
                var authored = ReadAuthoredFieldName(property.Name);
                if (!names.Add(authored)) return null;
                var value = tags is null ? new BlueprintRecoveryStructFieldValue(null, BlueprintDefaultStatus.Unavailable)
                    : tags.TryGetValue(property.Name, out var tag) ? ReadStructScalar(property.Type, tag)
                    : new BlueprintRecoveryStructFieldValue(ZeroStructFieldValue(property.Type), BlueprintDefaultStatus.NotSerialized);
                fields.Add(new BlueprintRecoveryStructField(authored, property.Name, property.Type, value.Value, value.Status)
                {
                    TextIdentity = value.TextIdentity
                });
            }
            return new BlueprintRecoveryUserStruct(path, fields);
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            AddDiagnostic(package, path, Clip(error.Message));
            return null;
        }
    }

    private static (IReadOnlyDictionary<string, BlueprintRecoveryStructFieldValue>?, BlueprintDefaultStatus) ReadStructDefault(
        PropertyMetadata property, Dictionary<string, FPropertyTag>? defaults, BlueprintRecoveryUserStruct structure)
    {
        if (defaults is null) return (null, BlueprintDefaultStatus.Unavailable);
        Dictionary<string, FPropertyTag>? overrides = null;
        var status = BlueprintDefaultStatus.NotSerialized;
        if (defaults.TryGetValue(property.Name, out var outer))
        {
            if (outer.PropertyType.Text != "StructProperty" ||
                outer.Tag?.GenericValue is not FScriptStruct { StructType: FStructFallback fallback } ||
                ReadStructTags(fallback.Properties, structure.Fields.Select(field => field.SerializedName)) is not { } tags)
                return (null, BlueprintDefaultStatus.UnsupportedType);
            overrides = tags;
            status = BlueprintDefaultStatus.Serialized;
        }

        var values = new Dictionary<string, BlueprintRecoveryStructFieldValue>(StringComparer.Ordinal);
        foreach (var field in structure.Fields)
        {
            var value = overrides is not null && overrides.TryGetValue(field.SerializedName, out var tag) ? ReadStructScalar(field.Type, tag)
                : new BlueprintRecoveryStructFieldValue(field.DefaultValue, field.DefaultStatus) { TextIdentity = field.TextIdentity };
            values.Add(field.SerializedName, value);
        }
        return (values, status);
    }

    private static Dictionary<string, FPropertyTag>? ReadStructTags(IReadOnlyList<FPropertyTag>? tags, IEnumerable<string> fieldNames)
    {
        if (tags is null) return null;
        var names = fieldNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, FPropertyTag>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in tags)
            if (tag.ArrayIndex != 0 || !names.Contains(tag.Name.Text) || !result.TryAdd(tag.Name.Text, tag))
                return null;
        return result;
    }

    private static string ReadAuthoredFieldName(string serialized)
    {
        // Cooked UDS member names retain the authored label followed by a counter and a field GUID.
        var guidSeparator = serialized.LastIndexOf('_');
        if (guidSeparator <= 0 || serialized.Length - guidSeparator - 1 != 32 ||
            !Guid.TryParseExact(serialized.AsSpan(guidSeparator + 1), "N", out _))
            return serialized;
        var nameAndCounter = serialized.AsSpan(0, guidSeparator);
        var counterSeparator = nameAndCounter.LastIndexOf('_');
        return counterSeparator > 0 &&
            int.TryParse(nameAndCounter[(counterSeparator + 1)..], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _) ? serialized[..counterSeparator] : serialized;
    }

    private static bool IsSupportedUserStructField(string type) => type is "NameProperty" or "StrProperty" or "IntProperty" or "TextProperty";

    private static object ZeroStructFieldValue(string type) => type switch
    {
        "NameProperty" => "None",
        "IntProperty" => 0,
        _ => ""
    };

    private static BlueprintRecoveryStructFieldValue ReadStructScalar(string type, FPropertyTag tag)
    {
        if (tag.PropertyType.Text == type)
        {
            var raw = tag.Tag?.GenericValue;
            switch (type, raw)
            {
                case ("NameProperty", FName name) when IsScalar(name.Text):
                    return new(name.Text, BlueprintDefaultStatus.Serialized);
                case ("StrProperty", string value) when IsScalar(value):
                    return new(value, BlueprintDefaultStatus.Serialized);
                case ("IntProperty", int value):
                    return new(value, BlueprintDefaultStatus.Serialized);
                case ("TextProperty", FText { HistoryType: ETextHistoryType.None, TextHistory: FTextHistory.None history })
                    when IsScalar(history.Text):
                    return new(history.Text, BlueprintDefaultStatus.Serialized);
                case ("TextProperty", FText { HistoryType: ETextHistoryType.Base, TextHistory: FTextHistory.Base history })
                    when IsScalar(history.SourceString) && IsScalar(history.Namespace) && IsScalar(history.Key) && history.Key.Length > 0:
                    return new(history.SourceString, BlueprintDefaultStatus.Serialized)
                    {
                        TextIdentity = new BlueprintRecoveryTextIdentity(history.Namespace, history.Key)
                    };
            }
        }
        return new(null, BlueprintDefaultStatus.UnsupportedType);
    }
}
