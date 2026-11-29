using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CUE4Parse.FileProvider.Objects;

namespace UEBulkExport;

internal static class BlueprintRecoveryCheckpoint
{
    internal const int InspectionProjection = 3;
    private const int BatchSize = 32;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 128,
        Converters = { new ScalarConverter() }
    };

    public static BlueprintRecoveryReport Scan(IReadOnlyList<GameFile> files, BlueprintRecoveryLimits limits,
        CancellationToken ct, Action<BlueprintRecoveryScan, GameFile> read, string? directory)
    {
        var total = Math.Min(files.Count, limits.MaxPackages);
        var combined = new BlueprintRecoveryScan(limits, ct);
        if (directory is null)
        {
            for (var index = 0; index < total; index++)
            {
                ct.ThrowIfCancellationRequested();
                read(combined, files[index]);
            }
            ct.ThrowIfCancellationRequested();
            return combined.GetReport(files.Count);
        }

        var resumed = 0;
        for (var index = 0; index < total;)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(BatchSize, total - index);
            var path = Path.Combine(directory, $"{index:D10}.json");
            var identity = Fingerprint(Enumerable.Range(index, count)
                .Select(i => new { files[i].Path, files[i].Size }).ToArray());
            var checkpoint = Read<Batch>(path);
            if (checkpoint?.Identity == identity && checkpoint.Report is { Classes: not null, Diagnostics: not null } cached &&
                (checkpoint.Projection == InspectionProjection || CanReuseLegacyInspection(cached, checkpoint.Projection)) &&
                cached.PackagesFailed == 0 && cached.PackagesInspected + cached.PackagesSkipped == count)
            {
                combined.Include(cached);
                resumed += count;
            }
            else
            {
                var scan = new BlueprintRecoveryScan(limits, ct);
                for (var i = index; i < index + count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    read(scan, files[i]);
                }
                var report = scan.GetReport(count);
                Write(path, new Batch(identity, report, InspectionProjection));
                combined.Include(report);
            }
            index += count;
        }
        if (resumed > 0) Log.Info($"Reused the Blueprint inspection of {resumed} packages.");
        ct.ThrowIfCancellationRequested();
        return combined.GetReport(files.Count);
    }

    public static string Fingerprint<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // Projection 2 added native struct field owners. Projection 3 adds user struct definitions and CDO values.
    internal static bool CanReuseLegacyInspection(BlueprintRecoveryReport report, int projection) =>
        projection is 0 or 2 && !report.Classes.Any(item =>
            item.Variables.Any(variable => variable.Type == "StructProperty" &&
                variable.TypeReference is { } path && !path.StartsWith("/Script/", StringComparison.Ordinal)) ||
            projection == 0 && item.Functions.Any(function => function.Parameters.Any(parameter =>
                parameter.TypeReference == BlueprintRecovery.IntPointType)));

    public static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Json);
        }
        catch (JsonException)
        {
            Log.Warn($"Ignoring an unreadable recovery checkpoint at {path}.");
            return null;
        }
    }

    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = AtomicFile.CreateTemporaryPath(path);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, value, Json);
            AtomicFile.Publish(temporary, path);
        }
        finally { AtomicFile.TryDelete(temporary); }
    }

    private sealed record Batch(string Identity, BlueprintRecoveryReport Report, int Projection = 0);

    // Kismet recognition matches exact CLR scalar types, including Int32 literals and defaults.
    private sealed class ScalarConverter : JsonConverter<object>
    {
        public override object Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var node = document.RootElement;
            if (node.ValueKind != JsonValueKind.Array || node.GetArrayLength() != 2 ||
                node[0].ValueKind != JsonValueKind.Number || !node[0].TryGetInt32(out var kind))
                throw new JsonException("Invalid Blueprint checkpoint scalar.");
            var value = node[1];
            try
            {
                return (TypeCode)kind switch
                {
                    TypeCode.Boolean => value.GetBoolean(),
                    TypeCode.String => value.GetString() ?? throw new JsonException("Expected a Blueprint checkpoint string."),
                    TypeCode.SByte => value.GetSByte(),
                    TypeCode.Byte => value.GetByte(),
                    TypeCode.Int16 => value.GetInt16(),
                    TypeCode.UInt16 => value.GetUInt16(),
                    TypeCode.Int32 => value.GetInt32(),
                    TypeCode.UInt32 => value.GetUInt32(),
                    TypeCode.Int64 => value.GetInt64(),
                    TypeCode.UInt64 => value.GetUInt64(),
                    TypeCode.Single => value.GetSingle(),
                    TypeCode.Double => value.GetDouble(),
                    _ => throw new JsonException("Invalid Blueprint checkpoint scalar type.")
                };
            }
            catch (Exception error) when (error is FormatException or InvalidOperationException)
            {
                throw new JsonException("Invalid Blueprint checkpoint scalar value.", error);
            }
        }

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            var type = value.GetType();
            var kind = Type.GetTypeCode(type);
            if (kind is TypeCode.Object or TypeCode.DBNull or TypeCode.DateTime or TypeCode.Char or TypeCode.Decimal)
                throw new JsonException("Unsupported Blueprint checkpoint scalar type.");
            writer.WriteStartArray();
            writer.WriteNumberValue((int)kind);
            JsonSerializer.Serialize(writer, value, type, options);
            writer.WriteEndArray();
        }
    }
}
