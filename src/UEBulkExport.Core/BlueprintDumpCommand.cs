namespace UEBulkExport;

internal static class BlueprintDumpCommand
{
    public static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Log.Raw("""
                UEBulkExport.Cli blueprint dump (--out <parent> | --resume <recovery-directory>) --editor <UnrealEditor-Cmd.exe>
                    [--managed-dir <folder> [--decompile-csharp]] [--max-packages <n>] [--max-instructions <n>]
                    [--mesh-map <json>]
                    --paks <path> [--audio ogg|mp3] [--ffmpeg <file>] [--vgmstream <file>] [source options]
                  Creates a UE 5.8 project with editable Blueprint assets and recovery reports.
                  Scans all selected packages by default. --max-instructions is a per-package budget.
                  --resume continues in a previous recovery directory using the same source and settings.
                  Transfers referenced /Game StaticMesh geometry and sockets from the source archives.
                  --audio exports all readable project audio to the Audio folder, independent of Blueprint filters.
                  --cri-hca-key-file supplies a local key file for encrypted CRI HCA.
                  --radadec supplies the Windows RAD Audio decoder.
                  --managed-dir searches local assemblies for verified original C# in Portable PDBs.
                  --decompile-csharp generates a C# project when no original documents were recovered.
                  --mesh-map remaps StaticMesh references to assets available to the new project.
                  Put dump flags before the source options. Exit code 2 indicates gaps in the result.
                """);
            return 0;
        }

        string? output = null, resume = null, editor = null, managedDirectory = null, meshMap = null;
        var decompile = false;
        var limits = new BlueprintRecoveryLimits();
        var index = 0;
        while (index < args.Length && args[index] is
               ("--out" or "--resume" or "--editor" or "--managed-dir" or "--decompile-csharp" or "--mesh-map" or "--max-packages" or "--max-instructions"))
        {
            var flag = args[index++];
            if (flag == "--decompile-csharp")
            {
                decompile = true;
                continue;
            }
            if (index >= args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
                throw new UserFacingException($"{flag} needs a value.");
            var value = args[index++];
            switch (flag)
            {
                case "--out": output = value; break;
                case "--resume": resume = value; break;
                case "--editor": editor = value; break;
                case "--managed-dir": managedDirectory = value; break;
                case "--mesh-map": meshMap = value; break;
                case "--max-packages": limits = limits with { MaxPackages = BlueprintCommand.Number(value, flag) }; break;
                case "--max-instructions": limits = limits with { MaxInstructions = BlueprintCommand.Number(value, flag) }; break;
            }
        }
        if (output is not null && resume is not null || string.IsNullOrWhiteSpace(output ?? resume) ||
            string.IsNullOrWhiteSpace(editor))
            throw new UserFacingException("Blueprint dump requires --editor and exactly one of --out or --resume.");
        if (decompile && managedDirectory is null)
            throw new UserFacingException("Use --decompile-csharp together with --managed-dir.");
        var source = Cli.ParseArguments(["--mode", "full", .. args[index..]]);
        var result = await BlueprintProjectRecovery.RecoverAsync(source, limits, editor, (output ?? resume)!, managedDirectory,
            decompile, ct, meshMap, resume is not null);
        return result.HasGaps ? 2 : 0;
    }
}
