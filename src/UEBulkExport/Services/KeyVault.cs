using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace UEBulkExport.Gui.Services;

internal enum VaultWriteResult { Stored, Failed, Uncertain }

internal interface IKeyVault
{
    VaultWriteResult Store(Guid reference, string key);
    string? Read(Guid reference);
    bool Delete(Guid reference);
}

internal static class KeyVault
{
    internal static IKeyVault ForSettings(string settingsPath)
    {
        var path = Path.GetFullPath(settingsPath);
        if (OperatingSystem.IsWindows()) path = path.ToUpperInvariant();
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return OperatingSystem.IsWindows() ? new WindowsKeyVault(scope) : new SecretServiceKeyVault(scope);
    }
}

internal sealed class WindowsKeyVault(string scope) : IKeyVault
{
    private const uint Generic = 1;
    private const uint LocalMachine = 2; // The current user's credential persists on this computer.
    private const uint MaximumBlobBytes = 2560;
    private const int NotFound = 1168;

    public VaultWriteResult Store(Guid reference, string key)
    {
        var size = key.Length * (long)sizeof(char);
        if (size == 0 || size > MaximumBlobBytes || key.Contains('\0')) return VaultWriteResult.Failed;

        var target = Marshal.StringToCoTaskMemUni(Target(reference));
        nint secret = 0;
        try
        {
            secret = Marshal.StringToCoTaskMemUni(key);
            var credential = new Credential
            {
                Type = Generic,
                TargetName = target,
                Persist = LocalMachine,
                Blob = secret,
                BlobSize = (uint)size
            };
            return CredWrite(ref credential, 0) ? VaultWriteResult.Stored : VaultWriteResult.Failed;
        }
        finally
        {
            if (secret != 0) Marshal.ZeroFreeCoTaskMemUnicode(secret);
            Marshal.FreeCoTaskMem(target);
        }
    }

    public string? Read(Guid reference)
    {
        if (!CredRead(Target(reference), Generic, 0, out var buffer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(buffer);
            if (credential.Blob == 0 || credential.BlobSize == 0 || credential.BlobSize > MaximumBlobBytes ||
                credential.BlobSize % sizeof(char) != 0)
                return null;
            return Marshal.PtrToStringUni(credential.Blob, (int)credential.BlobSize / sizeof(char));
        }
        finally
        {
            CredFree(buffer);
        }
    }

    public bool Delete(Guid reference) =>
        CredDelete(Target(reference), Generic, 0) || Marshal.GetLastWin32Error() == NotFound;

    private string Target(Guid reference) => $"UEBulkExport/AES/{scope}/{reference:N}";

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public nint TargetName;
        public nint Comment;
        public FILETIME LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public nint TargetAlias;
        public nint UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out nint credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint credential);
}

internal sealed class SecretServiceKeyVault(string scope) : IKeyVault
{
    // Use the system helper. The key goes through stdin, never through arguments or logs.
    private const string Tool = "/usr/bin/secret-tool";

    public VaultWriteResult Store(Guid reference, string key)
    {
        var result = Run("store", reference, key);
        if (result.OutcomeUnknown) return VaultWriteResult.Uncertain;
        return result.Output is not null ? VaultWriteResult.Stored : VaultWriteResult.Failed;
    }

    public string? Read(Guid reference) => Run("lookup", reference).Output;
    public bool Delete(Guid reference) => Run("clear", reference).Output is not null;

    private (string? Output, bool OutcomeUnknown) Run(string verb, Guid reference, string? key = null)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(Tool)) return default;
        return RunAsync(verb, reference, key).GetAwaiter().GetResult();
    }

    private async Task<(string? Output, bool OutcomeUnknown)> RunAsync(string verb, Guid reference, string? key)
    {
        var startInfo = new ProcessStartInfo(Tool)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
        };
        startInfo.ArgumentList.Add(verb);
        if (key is not null) startInfo.ArgumentList.Add("--label=UEBulkExport asset key");
        foreach (var argument in new[] { "application", "UEBulkExport", "settings", scope, "reference", reference.ToString("N") })
            startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var started = false;
        try
        {
            started = process.Start();
            if (!started) return default;

            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var discardErrors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            if (key is not null) await process.StandardInput.WriteAsync(key.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await Task.WhenAll(output, discardErrors, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return process.ExitCode == 0 ? (await output.ConfigureAwait(false), false) : default;
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            var unknown = started && key is not null;
            try { if (started && !process.HasExited) process.Kill(); }
            catch (Exception stopError) when (stopError is Win32Exception or InvalidOperationException) { return (null, unknown); }
            return (null, unknown);
        }
    }
}
