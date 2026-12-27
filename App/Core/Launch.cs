// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;

using MouseWithoutBorders.Class;

// <summary>
//     Impersonation.
// </summary>
// <history>
//     2008 created by Truong Do (ductdo).
//     2009-... modified by Truong Do (TruongDo).
//     2023- Included in PowerToys.
// </history>
namespace MouseWithoutBorders.Core;

internal static class Launch
{
    private static bool RunElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.Owner?.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) == true;
    }

    internal static bool IsRunningAsSystem()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
    }

    internal static bool ImpersonateLoggedOnUserAndDoSomething(Action targetFunc)
    {
        if (Common.RunWithNoAdminRight)
        {
            targetFunc();
            return true;
        }
        else
        {
            // SuppressFlow fixes an issue on service mode, where WTSQueryUserToken runs successfully once and then fails
            // on subsequent calls. The reason appears to be an unknown issue with reverting the impersonation,
            // meaning that subsequent impersonation attempts run as the logged-on user and fail.
            // This is a workaround.
            IntPtr hUserToken = IntPtr.Zero, hUserTokenDup = IntPtr.Zero;
            try
            {
                using var asyncFlowControl = System.Threading.ExecutionContext.SuppressFlow();

                uint dwSessionId;
                using (var self = Process.GetCurrentProcess()) dwSessionId = (uint)self.SessionId;
                uint rv = NativeMethods.WTSQueryUserToken(dwSessionId, ref hUserToken);
                var lastError = rv == 0 ? Marshal.GetLastWin32Error() : 0;

                Logger.LogDebug($"{nameof(NativeMethods.WTSQueryUserToken)} returned {rv.ToString(CultureInfo.CurrentCulture)}");

                if (rv == 0)
                {
                    Logger.Log($"{nameof(NativeMethods.WTSQueryUserToken)} failed with: {lastError}.");
                    return false;
                }

                if (!NativeMethods.DuplicateToken(hUserToken, (int)NativeMethods.SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation, ref hUserTokenDup))
                {
                    Logger.TelemetryLogTrace($"{nameof(NativeMethods.DuplicateToken)} Failed! {Logger.GetStackTrace(new StackTrace())}", SeverityLevel.Warning);
                    return false;
                }

                if (!NativeMethods.ImpersonateLoggedOnUser(hUserTokenDup))
                {
                    Logger.Log("ImpersonateLoggedOnUser Failed!");
                    return false;
                }

                ExecuteImpersonatedAction(
                    targetFunc,
                    NativeMethods.RevertToSelf,
                    Marshal.GetLastWin32Error,
                    Environment.FailFast);
                return true;
            }
            catch (Exception e)
            {
                Logger.Log(e);
                return false;
            }
            finally
            {
                if (hUserToken != IntPtr.Zero)
                {
                    _ = NativeMethods.CloseHandle(hUserToken);
                }

                if (hUserTokenDup != IntPtr.Zero)
                {
                    _ = NativeMethods.CloseHandle(hUserTokenDup);
                }
            }
        }
    }

    internal static void ExecuteImpersonatedAction(Action targetFunc, Func<bool> revertToSelf, Func<int> getLastWin32Error, Action<string, Exception> failFast)
    {
        var impersonating = true;
        try
        {
            ExecuteImpersonatedAction(targetFunc, () =>
            {
                if (!revertToSelf())
                {
                    throw new Win32Exception(getLastWin32Error(), $"{nameof(NativeMethods.RevertToSelf)} failed.");
                }

                impersonating = false;
            });
        }
        finally
        {
            if (impersonating && !revertToSelf())
            {
                failFast(
                    $"{nameof(NativeMethods.RevertToSelf)} failed; terminating to avoid continuing under the impersonated token.",
                    new Win32Exception(getLastWin32Error()));
            }
        }
    }

    internal static void ExecuteImpersonatedAction(Action targetFunc, Action revertToSelf)
    {
        try
        {
            targetFunc();
        }
        finally
        {
            revertToSelf();
        }
    }

    internal static int CreateProcessInInputDesktopSession(string commandLine, string arg, string desktop, short wShowWindow, bool lowIntegrity = false) =>
        TryCreateProcessInInputDesktopSession(commandLine, arg, desktop, wShowWindow, out int processId, out _, lowIntegrity)
            ? processId : 0;

    // As user who runs explorer.exe. Also reports the new process's creation
    // time so callers that only receive a PID can detect PID reuse before
    // adopting (or terminating) the process.
    internal static bool TryCreateProcessInInputDesktopSession(string commandLine, string arg, string desktop, short wShowWindow,
        out int processId, out long startTimeUtcTicks, bool lowIntegrity = false)
    {
        processId = 0;
        startTimeUtcTicks = 0;
        if (Common.RunWithNoAdminRight)
        {
            ProcessStartInfo s = new(commandLine, arg);
            s.WindowStyle = wShowWindow != 0 ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden;
            using Process p = Process.Start(s);
            if (p == null) return false;
            processId = p.Id;
            try { startTimeUtcTicks = p.StartTime.ToUniversalTime().Ticks; }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            return true;
        }

        string commandLineWithArg = commandLine + " " + arg;
        IntPtr hUserToken = IntPtr.Zero, hUserTokenDup = IntPtr.Zero;
        IntPtr pEnv = IntPtr.Zero, pIntegritySid = IntPtr.Zero;
        NativeMethods.PROCESS_INFORMATION pi = default;

        Logger.LogDebug("CreateProcessInInputDesktopSession called, launching " + commandLineWithArg + " on " + desktop);

        try
        {
            int dwSessionId;
            using (var self = Process.GetCurrentProcess()) dwSessionId = self.SessionId;

            // Get the user token used by DuplicateTokenEx. WTSQueryUserToken
            // returns BOOL; on failure there is no token to duplicate.
            if (NativeMethods.WTSQueryUserToken((uint)dwSessionId, ref hUserToken) == 0
                || hUserToken == IntPtr.Zero)
            {
                Logger.Log(string.Format(CultureInfo.CurrentCulture,
                    "WTSQueryUserToken error: {0}", Marshal.GetLastWin32Error()));
                return false;
            }

            NativeMethods.STARTUPINFO si = default;
            si.cb = Marshal.SizeOf(si);
            si.lpDesktop = "winsta0\\" + desktop;
            si.wShowWindow = wShowWindow;

            NativeMethods.SECURITY_ATTRIBUTES sa = default;
            sa.Length = Marshal.SizeOf(sa);

            if (!NativeMethods.DuplicateTokenEx(hUserToken, NativeMethods.MAXIMUM_ALLOWED, ref sa, (int)NativeMethods.SECURITY_IMPERSONATION_LEVEL.SecurityIdentification, (int)NativeMethods.TOKEN_TYPE.TokenPrimary, ref hUserTokenDup))
            {
                Logger.Log(string.Format(CultureInfo.CurrentCulture, "DuplicateTokenEx error: {0} Token does not have the privilege.", Marshal.GetLastWin32Error()));
                return false;
            }

            if (lowIntegrity)
            {
                NativeMethods.TOKEN_MANDATORY_LABEL tIL;

                // Low
                string sIntegritySid = "S-1-16-4096";

                if (!NativeMethods.ConvertStringSidToSid(sIntegritySid, out pIntegritySid))
                {
                    Logger.Log("ConvertStringSidToSid failed: " + Marshal.GetLastWin32Error());
                    return false;
                }

                tIL.Label.Attributes = NativeMethods.SE_GROUP_INTEGRITY;
                tIL.Label.Sid = pIntegritySid;

                if (!NativeMethods.SetTokenInformation(hUserTokenDup, NativeMethods.TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, ref tIL, (uint)Marshal.SizeOf(tIL) + (uint)IntPtr.Size))
                {
                    Logger.Log("SetTokenInformation failed: " + Marshal.GetLastWin32Error());
                    return false;
                }
            }

            uint dwCreationFlags = NativeMethods.NORMAL_PRIORITY_CLASS | NativeMethods.CREATE_NEW_CONSOLE;

            if (NativeMethods.CreateEnvironmentBlock(ref pEnv, hUserTokenDup, true))
            {
                dwCreationFlags |= NativeMethods.CREATE_UNICODE_ENVIRONMENT;
            }
            else
            {
                // A failed call may still leave a partial block behind.
                if (pEnv != IntPtr.Zero) _ = DestroyEnvironmentBlock(pEnv);
                pEnv = IntPtr.Zero;
            }

            bool created = NativeMethods.CreateProcessAsUser(
                hUserTokenDup,        // client's access token
                null,                   // file to execute
                commandLineWithArg,     // command line
                ref sa,                 // pointer to process SECURITY_ATTRIBUTES
                ref sa,                 // pointer to thread SECURITY_ATTRIBUTES
                false,                  // handles are not inheritable
                (int)dwCreationFlags,   // creation flags
                pEnv,                   // pointer to new environment block
                null,                   // name of current directory
                ref si,                 // pointer to STARTUPINFO structure
                out pi);                // receives information about new process

            // The BOOL result decides success. GetLastError is only meaningful
            // on failure and may hold a stale value after a successful call.
            if (!created)
            {
                Logger.Log("CreateProcessAsUser failed: " + Marshal.GetLastWin32Error());
                return false;
            }

            processId = (int)pi.dwProcessId;
            if (pi.hProcess != IntPtr.Zero
                && GetProcessTimes(pi.hProcess, out long creation, out _, out _, out _))
            {
                // FILETIME (100 ns since 1601) to DateTime ticks (since 0001).
                startTimeUtcTicks = creation + 504911232000000000L;
            }

            return processId > 0;
        }
        catch (Exception e)
        {
            Logger.Log(e);
            processId = 0;
            startTimeUtcTicks = 0;
            return false;
        }
        finally
        {
            if (pi.hThread != IntPtr.Zero) _ = NativeMethods.CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) _ = NativeMethods.CloseHandle(pi.hProcess);
            if (pEnv != IntPtr.Zero) _ = DestroyEnvironmentBlock(pEnv);
            if (pIntegritySid != IntPtr.Zero) _ = LocalFree(pIntegritySid);
            if (hUserTokenDup != IntPtr.Zero) _ = NativeMethods.CloseHandle(hUserTokenDup);
            if (hUserToken != IntPtr.Zero) _ = NativeMethods.CloseHandle(hUserToken);
        }
    }

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    // ConvertStringSidToSid allocates with LocalAlloc; LocalFree releases it.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creationTime,
        out long exitTime, out long kernelTime, out long userTime);

#if CUSTOMIZE_LOGON_SCREEN
    internal static bool CreateLowIntegrityProcess(string commandLine, string args, int wait, bool killIfTimedOut, long limitedMem, short wShowWindow = 0)
    {
        int processId = CreateProcessInInputDesktopSession(commandLine, args, "default", wShowWindow, true);

        if (processId <= 0)
        {
            return false;
        }

        if (wait > 0)
        {
            if (limitedMem > 0)
            {
                int sec = 0;
                while (true)
                {
                    Process p;
                    try
                    {
                        p = Process.GetProcessById(processId);
                    }
                    catch (ArgumentException)
                    {
                        Logger.Log("GetProcessById.ArgumentException");
                        break;
                    }

                    using (p)
                    {
                        if ((!p.HasExited && p.PrivateMemorySize64 > limitedMem) || (++sec > (wait / 1000)))
                        {
                            Logger.Log(string.Format(CultureInfo.CurrentCulture, "Process log (mem): {0}, {1}", sec, p.PrivateMemorySize64));
                            return false;
                        }
                    }

                    Thread.Sleep(1000);
                }
            }
            else
            {
                try
                {
                    using Process p = Process.GetProcessById(processId);
                    if (NativeMethods.WaitForSingleObject(p.Handle, wait) != NativeMethods.WAIT_OBJECT_0 && killIfTimedOut)
                    {
                        Logger.Log("Process log (time).");
                        TerminateProcessTree(p.Handle, (uint)processId, -1);
                        return false;
                    }
                }
                catch (ArgumentException)
                {
                    Logger.Log("Process exited!");
                }
            }
        }

        return true;
    }

    private static void TerminateProcessTree(IntPtr hProcess, uint processID, int exitCode)
    {
        if (processID > 0 && hProcess.ToInt32() > 0)
        {
            Process[] processes = Process.GetProcesses();
            int dwSessionId;
            using (var self = Process.GetCurrentProcess()) dwSessionId = self.SessionId;

            foreach (Process p in processes)
            {
              using (p)
              {
                if (p.SessionId == dwSessionId)
                {
                    NativeMethods.PROCESS_BASIC_INFORMATION processBasicInformation = default;

                    try
                    {
                        if (NativeMethods.NtQueryInformationProcess(p.Handle, 0, ref processBasicInformation, (uint)Marshal.SizeOf(processBasicInformation), out uint bytesWritten) >= 0)
                        {// NT_SUCCESS(...)
                            if (processBasicInformation.InheritedFromUniqueProcessId == processID)
                            {
                                TerminateProcessTree(p.Handle, processBasicInformation.UniqueProcessId, exitCode);
                            }
                        }
                    }
                    catch (InvalidOperationException e)
                    {
                        Logger.Log(e);
                        continue;
                    }
                    catch (Win32Exception e)
                    {
                        Logger.Log(e);
                        continue;
                    }
                }
              }
            }

            _ = NativeMethods.TerminateProcess(hProcess, (IntPtr)exitCode);
        }
    }
#endif
}
