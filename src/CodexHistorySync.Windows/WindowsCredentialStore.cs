using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CodexHistorySync.Core.Harness;

namespace CodexHistorySync.Windows;

/// <summary>
/// Reads and writes Windows Credential Manager generic credentials (used by Google Antigravity's
/// <c>gemini:antigravity</c> OAuth keyring entry).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCredentialStore : IWindowsCredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

    public HarnessWindowsCredential? ReadGeneric(string harness, string targetName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(harness);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);

        if (!NativeMethods.CredReadW(targetName, CredTypeGeneric, 0, out var credPtr) || credPtr == IntPtr.Zero)
            return null;

        try
        {
            var native = Marshal.PtrToStructure<NativeMethods.CREDENTIAL>(credPtr);
            var blob = native.CredentialBlobSize > 0 && native.CredentialBlob != IntPtr.Zero
                ? new byte[native.CredentialBlobSize]
                : [];
            if (blob.Length > 0)
                Marshal.Copy(native.CredentialBlob, blob, 0, blob.Length);

            return new HarnessWindowsCredential(
                harness,
                native.TargetName ?? targetName,
                native.UserName ?? string.Empty,
                native.Type,
                native.Persist,
                Convert.ToBase64String(blob));
        }
        finally
        {
            NativeMethods.CredFree(credPtr);
        }
    }

    public void WriteGeneric(HarnessWindowsCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (credential.CredentialType != CredTypeGeneric)
            throw new NotSupportedException($"Unsupported Windows credential type: {credential.CredentialType}.");

        var blob = string.IsNullOrEmpty(credential.BlobBase64)
            ? []
            : Convert.FromBase64String(credential.BlobBase64);

        var blobPtr = IntPtr.Zero;
        try
        {
            if (blob.Length > 0)
            {
                blobPtr = Marshal.AllocHGlobal(blob.Length);
                Marshal.Copy(blob, 0, blobPtr, blob.Length);
            }

            var native = new NativeMethods.CREDENTIAL
            {
                Type = CredTypeGeneric,
                TargetName = credential.TargetName,
                UserName = credential.UserName,
                Persist = credential.Persist == 0 ? CredPersistLocalMachine : credential.Persist,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr
            };

            if (!NativeMethods.CredWriteW(ref native, 0))
                throw new InvalidOperationException(
                    $"Failed to write Windows credential '{credential.TargetName}' (Win32 error {Marshal.GetLastWin32Error()}).");
        }
        finally
        {
            if (blobPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(blobPtr);
        }
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            [MarshalAs(UnmanagedType.LPWStr)] public string? TargetName;
            [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
            [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CredReadW(string target, uint type, uint reservedFlag, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CredWriteW([In] ref CREDENTIAL userCredential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern void CredFree(IntPtr buffer);
    }
}
