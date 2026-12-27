// Licensed under the MIT license.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders;

internal static class TransferFileOpen
{
    // Use the default application only for familiar document and media types.
    // Programs, scripts, shortcuts and unknown formats are selected in Explorer.
    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".md", ".json", ".pdf", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp",
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp", ".heic", ".avif",
        ".mp3", ".wav", ".flac", ".aac", ".m4a", ".mp4", ".m4v", ".avi", ".mov", ".mkv", ".webm",
        ".step", ".stp", ".stl", ".3mf", ".zip", ".7z", ".rar",
    };

    // The progress timer calls these predicates. No drive or file access here.
    internal static bool Available(string path)
    {
        if (path is not { Length: > 3 } || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(3).ContainsAny(':', '/', '\0')) return false;
        var parts = path.AsSpan(3);
        foreach (var range in parts.Split('\\'))
        {
            var part = parts[range];
            if (part.IsEmpty || part[^1] is '.' or ' ') return false;
        }
        return true;
    }

    internal static bool SelectOnly(string path) =>
        !Documents.GetAlternateLookup<ReadOnlySpan<char>>().Contains(Path.GetExtension(path.AsSpan()));

    internal static void Open(string path)
    {
        var owner = System.Windows.Forms.Form.ActiveForm as TransferCenter;
        try
        {
            if (owner != null) owner.TopMost = false;
            if (RunningAsSystem())
            {
                // A peer-supplied file must never be shell-opened as SYSTEM:
                // the associated handler would run with full privileges on
                // attacker-chosen content. Hand it to the interactive user's
                // Explorer instead, or refuse.
                if (!TryOpenAsInteractiveUser(path))
                {
                    MessageBox.Show(owner,
                        UiLanguage.Text("This copy is running as SYSTEM for the sign-in screen, so it will not open transferred files. Open the file from Mouse Without Borders on the normal desktop instead.\n\n") + path,
                        "Mouse Without Borders", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }

                return;
            }

            Show(path, TransferExplorer.Activate, info => Process.Start(info)?.Dispose());
        }
        catch (Exception error)
        {
            Logger.Log("Open transfer file: " + error.Message);
            MessageBox.Show(owner, UiLanguage.Text("Could not open this file. Check that it is still available on this PC.\n\n") + path,
                "Mouse Without Borders", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal static bool RunningAsSystem()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User != null && identity.User.Equals(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
    }

    /// <summary>
    /// Opens (or, for select-only types, reveals) the file through the
    /// interactive user's Explorer in this session, using that user's token.
    /// The path has already been validated as a local transfer file by
    /// <see cref="Show"/>-equivalent checks before any shell involvement.
    /// </summary>
    private static bool TryOpenAsInteractiveUser(string path)
    {
        if (!Available(path) || !LocalSelection.Valid(new[] { path })
            || !TransferJournal.ValidName(Path.GetFileName(path)))
        {
            return false;
        }

        string folder = Path.GetDirectoryName(path);
        using var parent = DirectoryLease.Open(folder);
        using var file = SafeTransferFile.CreateFile(path, 0x80, 3, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (file.IsInvalid || (SafeTransferFile.Info(file).Attributes & 0x410) != 0)
        {
            return false;
        }

        int sessionId;
        using (var self = Process.GetCurrentProcess())
        {
            sessionId = self.SessionId;
        }

        if (sessionId == 0 || !WTSQueryUserToken((uint)sessionId, out IntPtr userToken))
        {
            return false;
        }

        IntPtr primaryToken = IntPtr.Zero;
        IntPtr environment = IntPtr.Zero;
        try
        {
            var securityAttributes = new SECURITY_ATTRIBUTES
            {
                Length = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            };
            if (!DuplicateTokenEx(userToken, 0x02000000 /* MAXIMUM_ALLOWED */,
                    ref securityAttributes, 2 /* SecurityImpersonation */,
                    1 /* TokenPrimary */, ref primaryToken))
            {
                return false;
            }

            string explorer = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            string arguments = SelectOnly(path)
                ? "/select,\"" + path + "\""
                : "\"" + path + "\"";
            var commandLine = new StringBuilder(
                "\"" + explorer + "\" " + arguments);
            uint creationFlags = 0x00000020 /* NORMAL_PRIORITY_CLASS */;
            if (CreateEnvironmentBlock(ref environment, primaryToken, false))
            {
                creationFlags |= 0x00000400 /* CREATE_UNICODE_ENVIRONMENT */;
            }
            else
            {
                environment = IntPtr.Zero;
            }

            var startupInfo = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = "winsta0\\default",
            };
            if (!CreateProcessAsUserW(primaryToken, explorer, commandLine,
                    ref securityAttributes, ref securityAttributes, false,
                    creationFlags, environment, folder, ref startupInfo,
                    out PROCESS_INFORMATION processInfo))
            {
                Logger.Log("Open transfer file as interactive user failed: "
                    + new Win32Exception(Marshal.GetLastWin32Error()).Message);
                return false;
            }

            CloseHandle(processInfo.hProcess);
            CloseHandle(processInfo.hThread);
            return true;
        }
        finally
        {
            if (environment != IntPtr.Zero)
            {
                DestroyEnvironmentBlock(environment);
            }

            if (primaryToken != IntPtr.Zero)
            {
                CloseHandle(primaryToken);
            }

            CloseHandle(userToken);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int Length;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess,
        ref SECURITY_ATTRIBUTES threadAttributes, int impersonationLevel, int tokenType,
        ref IntPtr newToken);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string applicationName,
        StringBuilder commandLine, ref SECURITY_ATTRIBUTES processAttributes,
        ref SECURITY_ATTRIBUTES threadAttributes, bool inheritHandles, uint creationFlags,
        IntPtr environment, string currentDirectory, ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(ref IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    internal static void Show(string path, Func<string, string, bool> activate, Action<ProcessStartInfo> launch)
    {
        if (!Available(path) || !LocalSelection.Valid(new[] { path }) || !TransferJournal.ValidName(Path.GetFileName(path)))
            throw new IOException("A local transfer file is required.");

        string folder = Path.GetDirectoryName(path);
        using var parent = DirectoryLease.Open(folder);
        // Pin the entry through dispatch without preventing the editor from writing.
        using var file = SafeTransferFile.CreateFile(path, 0x80, 3, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (file.IsInvalid || (SafeTransferFile.Info(file).Attributes & 0x410) != 0)
            throw new IOException("The file is missing, inaccessible or linked.");

        if (!SelectOnly(path))
        {
            try
            {
                launch(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
                return;
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 1155) { } // No file association.
        }
        TransferExplorer.Show(new TransferLocation(folder, path), activate, launch);
    }
}
