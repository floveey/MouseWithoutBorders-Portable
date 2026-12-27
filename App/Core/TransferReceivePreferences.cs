// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

using MouseWithoutBorders.Class;

namespace MouseWithoutBorders.Core;

internal static class TransferReceivePreferences
{
    // Default receiving folder. In service mode this process runs as SYSTEM,
    // whose DesktopDirectory is under systemprofile; received files belong on
    // the interactive user's desktop instead.
    internal static string DesktopFolder =>
        Path.Combine(ChooseDesktopDirectory(InteractiveDesktopDirectory(),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)), "MouseWithoutBorders");

    internal static bool IsSystemProfilePath(string path) =>
        !string.IsNullOrEmpty(path)
        && path.Contains(@"\system32\config\systemprofile\", StringComparison.OrdinalIgnoreCase);

    internal static string ChooseDesktopDirectory(string interactiveDesktop, string currentDesktop) =>
        !string.IsNullOrWhiteSpace(interactiveDesktop) && !IsSystemProfilePath(interactiveDesktop)
            ? interactiveDesktop : currentDesktop;

    private static string InteractiveDesktopDirectory()
    {
        if (!Launch.IsRunningAsSystem()) return null;
        IntPtr token = IntPtr.Zero;
        IntPtr folder = IntPtr.Zero;
        try
        {
            int sessionId;
            using (var self = Process.GetCurrentProcess()) sessionId = self.SessionId;
            if (NativeMethods.WTSQueryUserToken((uint)sessionId, ref token) == 0 || token == IntPtr.Zero)
                return null;
            // FOLDERID_Desktop, resolved for the interactive user's token so
            // redirected (e.g. OneDrive) desktops are honoured.
            var desktopId = new Guid("B4BFCC3A-DB2C-424C-B0D0-7FE99A87C641");
            return SHGetKnownFolderPath(ref desktopId, 0, token, out folder) == 0 && folder != IntPtr.Zero
                ? Marshal.PtrToStringUni(folder) : null;
        }
        catch (Exception e) when (e is InvalidOperationException
            or System.ComponentModel.Win32Exception or DllNotFoundException
            or EntryPointNotFoundException)
        {
            Logger.Log("Interactive desktop could not be resolved: " + e.Message);
            return null;
        }
        finally
        {
            if (folder != IntPtr.Zero) Marshal.FreeCoTaskMem(folder);
            if (token != IntPtr.Zero) _ = NativeMethods.CloseHandle(token);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags,
        IntPtr token, out IntPtr path);

    internal static string NormalizeFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return string.Empty;
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal)
            || folder.Length < 3 || folder[1] != ':')
            throw new IOException("Choose a local folder on this PC.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    internal static string ResolveFolder(string configured, string desktopFolder) =>
        string.IsNullOrWhiteSpace(configured) ? desktopFolder : NormalizeFolder(configured);

    internal static void ValidateWritable(string folder)
    {
        if (!Directory.Exists(folder)) throw new IOException("The receiving folder is unavailable. Choose another folder in Settings or reconnect its drive.");
        using var lease = DirectoryLease.Open(folder);
        // Probe only a new, uniquely named file. Never touch an existing file.
        string probe = Path.Combine(folder, ".mwb-write-check-" + Guid.NewGuid().ToString("N") + ".tmp");
        using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal static string PrepareFallback(string configured, string desktopFolder)
    {
        string folder = ResolveFolder(configured, desktopFolder);
        void Prepare()
        {
            if (string.IsNullOrWhiteSpace(configured)) Directory.CreateDirectory(folder);
            // A missing custom destination must never silently redirect a copy elsewhere.
            ValidateWritable(folder);
        }

        if (!Launch.IsRunningAsSystem())
        {
            Prepare();
            return folder;
        }

        // Create and probe as the interactive user so the folder is owned by
        // that user; never fall back to creating it as SYSTEM.
        Exception error = null;
        bool impersonated = Launch.ImpersonateLoggedOnUserAndDoSomething(() =>
        {
            try { Prepare(); }
            catch (Exception e) { error = e; }
        });
        if (error != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        if (!impersonated)
            throw new IOException("The receiving folder could not be prepared as the signed-in user.");
        return folder;
    }
}
