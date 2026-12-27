// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

using Microsoft.Win32.SafeHandles;
using MouseWithoutBorders.Core;
using Newtonsoft.Json;
using StreamJsonRpc;

#if !MM_HELPER
using MouseWithoutBorders.Class;
#endif

using SystemClipboard = System.Windows.Forms.Clipboard;
#if !MM_HELPER
using Clipboard = MouseWithoutBorders.Core.Clipboard;
#endif

namespace MouseWithoutBorders
{
    [JsonObject(MemberSerialization.OptIn)]
    public struct ByteArrayOrString
    {
        private enum ValueType
        {
            ByteArray,
            String,
        }

        [JsonProperty]
        private ValueType _type;

        private byte[] _byteArrayValue;
        private string _stringValue;

        public ByteArrayOrString(byte[] byteArray)
        {
            _type = ValueType.ByteArray;
            _byteArrayValue = byteArray;
            _stringValue = null;
        }

        public ByteArrayOrString(string str)
        {
            _type = ValueType.String;
            _byteArrayValue = null;
            _stringValue = str;
        }

        public bool IsByteArray => _type == ValueType.ByteArray;

        public bool IsString => _type == ValueType.String;

        [JsonProperty("byteArray")]
        public byte[] ByteArray
        {
            get => _byteArrayValue;
            set
            {
                _byteArrayValue = value;
                _type = ValueType.ByteArray;
            }
        }

        [JsonProperty("string")]
        public string TheString
        {
            get => _stringValue;
            set
            {
                _stringValue = value;
                _type = ValueType.String;
            }
        }

        public bool ShouldSerializeByteArray() => IsByteArray;

        public bool ShouldSerializeString() => IsString;

        public byte[] GetByteArray()
        {
            if (IsByteArray)
            {
                return _byteArrayValue;
            }

            throw new InvalidOperationException("The value is not a byte array.");
        }

        public string GetString()
        {
            if (IsString)
            {
                return _stringValue;
            }

            throw new InvalidOperationException("The value is not a string.");
        }

        public static implicit operator ByteArrayOrString(byte[] byteArray) => new ByteArrayOrString(byteArray);

        public static implicit operator ByteArrayOrString(string str) => new ByteArrayOrString(str);
    }

    public interface IClipboardHelper
    {
        void SendLog(string log);

        void SendDragFile(string fileName);

        void SendDragFiles(string[] fileNames);
        void CaptureRemoteDrag(int ticket, string[] paths);

        void PublishCopy(ByteArrayOrString data, uint sequence);
        void InvalidateCopy(uint sequence);
    }

#if !MM_HELPER
    public class ClipboardHelper : IClipboardHelper
    {
        public void SendLog(string log)
        {
            Logger.LogDebug("FROM HELPER: " + log);

            if (!string.IsNullOrEmpty(log))
            {
                if (log.StartsWith("Screen capture ended", StringComparison.InvariantCulture))
                {
                    /* TODO: Telemetry for screen capture. */

                    if (Setting.Values.FirstCtrlShiftS)
                    {
                        Setting.Values.FirstCtrlShiftS = false;
                        Common.ShowToolTip("Selective screen capture has been triggered, you can change the hotkey on the Settings form.", 10000);
                    }
                }
                else if (log.StartsWith("Trace:", StringComparison.InvariantCulture))
                {
                    Logger.TelemetryLogTrace(log, SeverityLevel.Information);
                }
            }
        }

        public void CaptureRemoteDrag(int ticket, string[] paths) => DragDrop.RemoteFiles(ticket, paths);

        public void SendDragFiles(string[] fileNames)
        {
            if (LocalSelection.Valid(fileNames)) DragDrop.DragDropFiles(fileNames);
            else DragDrop.RejectSelection(LocalSelection.RejectionReason(fileNames));
        }

        public void SendDragFile(string fileName)
        {
            SendDragFiles(new[] { fileName });
        }

        public void PublishCopy(ByteArrayOrString data, uint sequence)
        {
            // One bad copy must not fault the RPC channel and kill the
            // helper (which would drop clipboard sync until relaunch).
            try
            {
                if (!Clipboard.IsOurWrite(sequence)) _ = Clipboard.CheckClipboardEx(data);
            }
            catch (Exception e)
            {
#if PORTABLE_SINGLE_FILE
                _ = PortableApplication.ReportBackgroundException("ClipboardHelper.PublishCopy", e);
#else
                Logger.Log(e);
#endif
            }
        }

        public void InvalidateCopy(uint sequence)
        {
            try
            {
                if (sequence == Clipboard.GetClipboardSequenceNumber() && !Clipboard.IsOurWrite(sequence))
                    Clipboard.ClearOldOffer();
            }
            catch (Exception e)
            {
#if PORTABLE_SINGLE_FILE
                _ = PortableApplication.ReportBackgroundException("ClipboardHelper.InvalidateCopy", e);
#else
                Logger.Log(e);
#endif
            }
        }
    }
#endif

    internal sealed class IpcChannel<T>
        where T : new()
    {
        internal static NamedPipeServerStream CreateServer(string pipeName)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new UnauthorizedAccessException("Current Windows user is unavailable.");
            // .NET 10 CurrentUserOnly uses token Owner, which can be the Administrators
            // group for elevated processes. Bind permissions to the actual user instead.
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(user);
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            if (user.IsWellKnown(WellKnownSidType.LocalSystemSid))
            {
                // Service mode: the server runs as SYSTEM while the clipboard
                // helper runs as the interactive user, so grant that user too.
                SecurityIdentifier interactive = InteractiveUserSid();
                if (interactive != null && !Equals(interactive, user))
                {
                    security.AddAccessRule(new PipeAccessRule(interactive, PipeAccessRights.ReadWrite, AccessControlType.Allow));
                }
            }
            // One server instance at a time: the accept loop recreates it after
            // each client, so extra instances only help a squatter.
            return NamedPipeServerStreamAcl.Create(
                pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        }

        internal static void VerifyServerOwner(NamedPipeClientStream stream)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier
                ?? throw new UnauthorizedAccessException("The clipboard pipe owner is unavailable.");
            // In service mode the pipe server is the SYSTEM instance while this
            // helper runs as the interactive user; session and executable checks
            // in LocalSelection still apply.
            if (!Equals(owner, identity.User) && !owner.IsWellKnown(WellKnownSidType.LocalSystemSid))
                throw new UnauthorizedAccessException("The clipboard pipe belongs to a different Windows user.");
        }

        // The pipe ACL already limits who can connect; verify the connected
        // client's token SID as well, so a same-session process running as a
        // different user (or a squatted pipe) is rejected before any RPC.
        internal static bool IsAllowedClientSid(string clientSid, string ownSid, string interactiveSid) =>
            !string.IsNullOrEmpty(clientSid)
            && (string.Equals(clientSid, ownSid, StringComparison.OrdinalIgnoreCase)
                || string.Equals(clientSid, interactiveSid, StringComparison.OrdinalIgnoreCase));


        internal static void VerifyClientSid(NamedPipeServerStream stream)
        {
            const uint processQueryLimitedInformation = 0x1000;
            const uint tokenQuery = 0x0008;
            if (!IpcNativeMethods.GetNamedPipeClientProcessId(stream.SafePipeHandle, out uint pid) || pid == 0)
                throw new UnauthorizedAccessException("The local IPC client is unavailable.");
            IntPtr process = IpcNativeMethods.OpenProcess(processQueryLimitedInformation, false, pid);
            if (process == IntPtr.Zero)
                throw new UnauthorizedAccessException("The local IPC client could not be verified.");
            try
            {
                if (!IpcNativeMethods.OpenProcessToken(process, tokenQuery, out IntPtr token) || token == IntPtr.Zero)
                    throw new UnauthorizedAccessException("The local IPC client could not be verified.");
                try
                {
                    using var clientIdentity = new WindowsIdentity(token);
                    using var ownIdentity = WindowsIdentity.GetCurrent();
                    string ownSid = ownIdentity.User?.Value;
                    // Service mode: server is SYSTEM, the legitimate client is
                    // the interactive user of this session.
                    string interactiveSid = ownIdentity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true
                        ? InteractiveUserSid()?.Value : null;
                    if (!IsAllowedClientSid(clientIdentity.User?.Value, ownSid, interactiveSid))
                        throw new UnauthorizedAccessException("The local IPC client belongs to a different Windows user.");
                }
                finally { _ = NativeMethods.CloseHandle(token); }
            }
            finally { _ = NativeMethods.CloseHandle(process); }
        }

        private static SecurityIdentifier InteractiveUserSid()
        {
            IntPtr token = IntPtr.Zero;
            try
            {
                using var self = Process.GetCurrentProcess();
                if (NativeMethods.WTSQueryUserToken((uint)self.SessionId, ref token) == 0 || token == IntPtr.Zero)
                {
                    return null;
                }

                using var identity = new WindowsIdentity(token);
                return identity.User;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (token != IntPtr.Zero)
                {
                    _ = NativeMethods.CloseHandle(token);
                }
            }
        }

        // Returns the accept-loop task so callers can tell a dead loop from
        // a live one and restart it; previously the task was discarded and
        // a faulted loop left clipboard sync silently dead. The optional
        // callbacks report pipe connection state for health checks.
        public static Task StartIpcServer(
            string pipeName,
            CancellationToken cancellationToken,
            Action onConnected = null,
            Action onDisconnected = null)
        {
            return Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    bool connected = false;
                    try
                    {
                        using var server = CreateServer(pipeName);
                        await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                        VerifyClientSid(server);
                        LocalSelection.VerifyClient(server, typeof(T) == typeof(ClipboardHelper));
                        connected = true;
                        onConnected?.Invoke();
                        using var rpc = JsonRpc.Attach(server, new T());
                        await rpc.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
                        Logger.Log("Local IPC disconnected: client closed the pipe.");
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                    catch (Exception e)
                    {
                        Logger.Log("Local IPC disconnected: " + e.Message);
                    }
                    finally
                    {
                        if (connected)
                        {
                            try { onDisconnected?.Invoke(); }
                            catch { /* Health reporting must not kill the loop. */ }
                        }
                    }

                    try
                    {
                        await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }, cancellationToken);
        }
    }

    internal sealed class IpcHelper
    {
        private const string ChannelName = "MouseWithoutBorders";
        private const string RemoteObjectName = "ClipboardHelper";

        // Scope the clipboard pipe to the Windows session so another session's
        // instance (or squatter) cannot take the name first. The main instance
        // and its helper always share a session, including service mode where
        // the SYSTEM instance runs in the interactive session. The SettingsSync
        // pipe keeps its historical name; its client lives outside this file.
        internal static string PipeName(int sessionId) =>
            ChannelName + "/session-" + sessionId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "/" + RemoteObjectName;

        private static string CurrentPipeName
        {
            get
            {
                using var self = Process.GetCurrentProcess();
                return PipeName(self.SessionId);
            }
        }

#if !MM_HELPER
        // Pipe health, read by the helper supervisor: a helper process that
        // is alive but whose pipe disconnected (or never connected) cannot
        // sync the clipboard, and nothing else would notice until the user
        // copies something. Tick values are Environment.TickCount64.
        private static int pipeConnected;
        private static long pipeConnectedTick;
        private static long pipeDisconnectedTick;

        internal static bool PipeConnected => Volatile.Read(ref pipeConnected) != 0;

        internal static long PipeConnectedTick => Volatile.Read(ref pipeConnectedTick);

        // When the pipe last went from connected to disconnected, or 0 if
        // it has not disconnected since the server (re)started.
        internal static long PipeDisconnectedTick => Volatile.Read(ref pipeDisconnectedTick);

        private static void OnPipeConnected()
        {
            Volatile.Write(ref pipeConnectedTick, Environment.TickCount64);
            Volatile.Write(ref pipeDisconnectedTick, 0);
            Volatile.Write(ref pipeConnected, 1);
            Logger.LogDebug("Clipboard helper pipe connected.");
        }

        private static void OnPipeDisconnected()
        {
            Volatile.Write(ref pipeConnected, 0);
            Volatile.Write(ref pipeDisconnectedTick, Environment.TickCount64);
            Logger.Log("Clipboard helper pipe disconnected; clipboard sync is paused until the helper reconnects.");
        }

        private static void CleanupStream()
        {
            if (_serverTaskCancellationSource != null)
            {
                _serverTaskCancellationSource.Cancel();
                _serverTaskCancellationSource.Dispose();
                _serverTaskCancellationSource = null;
            }

            _serverTask = null;
            Volatile.Write(ref pipeConnected, 0);
            Volatile.Write(ref pipeDisconnectedTick, 0);
            IpcChannelHelper.IpcChannelCreated = false;
        }

        private static CancellationTokenSource _serverTaskCancellationSource;
        private static Task _serverTask;

        // True when the accept loop is running. A completed loop (fault or
        // cancellation outside cleanup) is restarted by CreateIpcServer
        // instead of leaving clipboard sync dead for the process lifetime.
        internal static bool IpcServerRunning =>
            _serverTask is { IsCompleted: false };

        internal static void CreateIpcServer(bool cleanup)
        {
            try
            {
                if (cleanup)
                {
                    CleanupStream();
                    return;
                }

                if (IpcServerRunning) return;
                if (_serverTask != null)
                {
                    Logger.Log("Clipboard IPC server loop had stopped; restarting it.");
                    CleanupStream();
                }

                _serverTaskCancellationSource = new CancellationTokenSource();
                CancellationToken cancellationToken = _serverTaskCancellationSource.Token;
                Volatile.Write(ref pipeConnected, 0);
                Volatile.Write(ref pipeDisconnectedTick, 0);

                _serverTask = IpcChannel<ClipboardHelper>.StartIpcServer(
                    CurrentPipeName, cancellationToken, OnPipeConnected, OnPipeDisconnected);
                IpcChannelHelper.IpcChannelCreated = true;
            }
            catch (Exception e)
            {
                IpcChannelHelper.IpcChannelCreated = false;
                Common.ShowToolTip("Error setting up clipboard sharing, clipboard sharing will not work!", 5000, ToolTipIcon.Error);
                Logger.Log(e);
            }
        }
#endif

#if MM_HELPER || PORTABLE_SINGLE_FILE
        internal static IClipboardHelper CreateIpcClient()
        {
            try
            {
                var stream = new NamedPipeClientStream(".", CurrentPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    stream.Connect(10000);
                    IpcChannel<object>.VerifyServerOwner(stream);
                    LocalSelection.VerifyServer(stream);
                    return JsonRpc.Attach<IClipboardHelper>(stream);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }
            catch (Exception e)
            {
                EventLogger.LogEvent(e.Message, EventLogEntryType.Error);
            }

            return null;
        }
#endif

    }

    internal static class EventLogger
    {
#if MM_HELPER
        private const string EventSourceName = "MouseWithoutBordersHelper";
#else
        private const string EventSourceName = "MouseWithoutBorders";
#endif

        internal static void LogEvent(string message, EventLogEntryType logType = EventLogEntryType.Information)
        {
            try
            {
                if (!EventLog.SourceExists(EventSourceName))
                {
                    EventLog.CreateEventSource(EventSourceName, "Application");
                }

                EventLog.WriteEntry(EventSourceName, message, logType);
            }
            catch (Exception e)
            {
                Debug.WriteLine(message + ": " + e.Message);
            }
        }
    }
#if MM_HELPER || PORTABLE_SINGLE_FILE

    internal static class ClipboardMMHelper
    {
        internal static IntPtr NextClipboardViewer = IntPtr.Zero;
        private static FormHelper helperForm;
        private static bool addClipboardFormatListenerResult;

        private static void Log(string log)
        {
            helperForm.SendLog(log);
        }

        private static void Log(Exception e)
        {
            Log($"Trace: {e}");
        }

        internal static void HookClipboard(FormHelper f)
        {
            helperForm = f;

            try
            {
                addClipboardFormatListenerResult = NativeMethods.AddClipboardFormatListener(f.Handle);

                int err = addClipboardFormatListenerResult ? 0 : Marshal.GetLastWin32Error();

                if (err != 0)
                {
                    Log($"Trace: {nameof(NativeMethods.AddClipboardFormatListener)}: GetLastError = {err}");
                }
            }
            catch (EntryPointNotFoundException e)
            {
                Log($"{nameof(NativeMethods.AddClipboardFormatListener)} is unavailable in this version of Windows.");
                Log(e);
            }
            catch (Exception e)
            {
                Log(e);
            }

            // Fallback
            if (!addClipboardFormatListenerResult)
            {
                NextClipboardViewer = NativeMethods.SetClipboardViewer(f.Handle);
                int err = NextClipboardViewer == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;

                if (err != 0)
                {
                    Log($"Trace: {nameof(NativeMethods.SetClipboardViewer)}: GetLastError = {err}");
                }
            }

            Log($"Trace: Clipboard monitor method {(addClipboardFormatListenerResult ? nameof(NativeMethods.AddClipboardFormatListener) : NextClipboardViewer != IntPtr.Zero ? nameof(NativeMethods.SetClipboardViewer) : "(none)")} is used.");
        }

        internal static void UnhookClipboard()
        {
            if (addClipboardFormatListenerResult)
            {
                addClipboardFormatListenerResult = false;
                _ = NativeMethods.RemoveClipboardFormatListener(helperForm.Handle);
            }
            else
            {
                _ = NativeMethods.ChangeClipboardChain(helperForm.Handle, NextClipboardViewer);
                NextClipboardViewer = IntPtr.Zero;
            }
        }

        private static void ReHookClipboard()
        {
            UnhookClipboard();
            HookClipboard(helperForm);
        }

        internal static bool UpdateNextClipboardViewer(Message m)
        {
            if (m.WParam == NextClipboardViewer)
            {
                NextClipboardViewer = m.LParam;
                return true;
            }

            return false;
        }

        internal static void PassMessageToTheNextViewer(Message m)
        {
            if (NextClipboardViewer != IntPtr.Zero && NextClipboardViewer != helperForm.Handle)
            {
                _ = NativeMethods.SendMessage(NextClipboardViewer, m.Msg, m.WParam, m.LParam);
            }
        }

        internal enum SharedContent { LocalOnly, Text, Image }

        internal static SharedContent ShareableContent()
        {
            try
            {
                return IpcChannelHelper.Retry(nameof(ShareableContent), () =>
                {
                    // A shell selection can also expose its names or a bitmap preview.
                    // Never read its paths or fall through to a secondary format.
                    if (SystemClipboard.ContainsFileDropList()) return SharedContent.LocalOnly;
                    if (SystemClipboard.ContainsText()) return SharedContent.Text;
                    return SystemClipboard.ContainsImage() ? SharedContent.Image : SharedContent.LocalOnly;
                }, Log);
            }
            catch (Exception e) when (e is ExternalException or ThreadStateException)
            {
                Log(e);
                ReHookClipboard();
                return SharedContent.LocalOnly;
            }
        }

        public static bool ContainsImage()
        {
            bool rv = false;

            try
            {
                rv = IpcChannelHelper.Retry(nameof(SystemClipboard.ContainsImage), () => { return SystemClipboard.ContainsImage(); }, (log) => Log(log));
            }
            catch (ExternalException e)
            {
                Log(e);
                ReHookClipboard();
            }
            catch (ThreadStateException e)
            {
                Log(e);
                ReHookClipboard();
            }

            return rv;
        }

        public static Image GetImage()
        {
            Image rv = null;

            try
            {
                rv = IpcChannelHelper.Retry(nameof(SystemClipboard.GetImage), () => { return SystemClipboard.GetImage(); }, (log) => Log(log));
            }
            catch (ExternalException e)
            {
                Log(e);
                ReHookClipboard();
            }
            catch (ThreadStateException e)
            {
                Log(e);
                ReHookClipboard();
            }

            return rv;
        }

        public static string GetText(TextDataFormat format)
        {
            string rv = null;

            try
            {
                rv = IpcChannelHelper.Retry(nameof(SystemClipboard.GetText), () => { return SystemClipboard.GetText(format); }, (log) => Log(log));
            }
            catch (ExternalException e)
            {
                Log(e);
                ReHookClipboard();
            }
            catch (ThreadStateException e)
            {
                Log(e);
                ReHookClipboard();
            }
            catch (System.ComponentModel.InvalidEnumArgumentException e)
            {
                Log(e);
            }

            return rv;
        }

        public static void SetImage(Image image)
        {
            try
            {
                _ = IpcChannelHelper.Retry(
                    nameof(SystemClipboard.SetImage),
                    () =>
                {
                    SystemClipboard.SetImage(image);
                    return true;
                },
                    (log) => Log(log));
            }
            catch (ExternalException e)
            {
                Log(e);
                ReHookClipboard();
            }
            catch (ThreadStateException e)
            {
                Log(e);
                ReHookClipboard();
            }
            catch (ArgumentNullException e)
            {
                Log(e);
            }
        }

        public static void SetText(string text)
        {
            try
            {
                _ = IpcChannelHelper.Retry(
                    nameof(SystemClipboard.SetText),
                    () =>
                {
                    SystemClipboard.SetText(text);
                    return true;
                },
                    (log) => Log(log));
            }
            catch (ExternalException e)
            {
                Log(e);
                ReHookClipboard();
            }
            catch (ThreadStateException e)
            {
                Log(e);
                ReHookClipboard();
            }
            catch (ArgumentNullException e)
            {
                Log(e);
            }
        }
    }

#endif

    internal static class IpcNativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr OpenProcess(uint desiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);
    }

    internal sealed class SharedConst
    {
        internal const int QUIT_CMD = 0x409;
        internal const int END_REMOTE_DRAG = 0x40A;
    }
}
