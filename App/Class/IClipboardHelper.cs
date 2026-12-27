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

        // Liveness ping from the helper's UI thread (see
        // IpcHelper.StartHeartbeat): a connected pipe alone does not prove
        // the helper is responsive.
        void Heartbeat();
    }

#if !MM_HELPER
    public class ClipboardHelper : IClipboardHelper
    {
        // The pipe-health generation this RPC connection belongs to,
        // captured when the accept loop creates this instance (just
        // after OnPipeConnected advanced the generation). Heartbeats
        // arriving on a superseded connection are ignored instead of
        // refreshing the new child's health stamps.
        private readonly int pipeHealthGeneration =
            IpcHelper.CurrentPipeHealthGeneration;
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

        public void Heartbeat() => IpcHelper.NotePipeHeartbeat(pipeHealthGeneration);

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

        // Restart backoff for the accept loop: a persistent fault (pipe
        // name squatted, ACL failure) must neither spin nor flood the log.
        // A healthy connection resets the failure count, so the normal
        // helper-exit/reconnect cycle still retries after one second.
        internal static int RestartDelayMilliseconds(int consecutiveFailures) =>
            Math.Min(30_000, 1000 << Math.Clamp(consecutiveFailures - 1, 0, 5));

        internal static bool ShouldLogFailure(int consecutiveFailures) =>
            consecutiveFailures == 1 || consecutiveFailures % 5 == 0;

        // Returns the accept-loop task so callers can tell a dead loop from
        // a live one and restart it; previously the task was discarded and
        // a faulted loop left clipboard sync silently dead. The optional
        // callbacks report pipe connection state for health checks:
        // onConnected returns the health generation for this connection
        // and onDisconnected receives it back, so a late disconnect from
        // a superseded connection cannot clear the new one's stamps.
        public static Task StartIpcServer(
            string pipeName,
            CancellationToken cancellationToken,
            Func<int> onConnected = null,
            Action<int> onDisconnected = null)
        {
            return Task.Run(async () =>
            {
                int consecutiveFailures = 0;
                while (!cancellationToken.IsCancellationRequested)
                {
                    bool connected = false;
                    int connectionGeneration = 0;
                    try
                    {
                        using var server = CreateServer(pipeName);
                        await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                        VerifyClientSid(server);
                        LocalSelection.VerifyClient(server, typeof(T) == typeof(ClipboardHelper));
                        connected = true;
                        consecutiveFailures = 0;
                        try { connectionGeneration = onConnected?.Invoke() ?? 0; }
                        catch { /* Health reporting must not kill the loop. */ }
                        using var rpc = JsonRpc.Attach(server, new T());
                        await rpc.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
                        Logger.Log("Local IPC disconnected: client closed the pipe.");
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                    catch (Exception e)
                    {
                        consecutiveFailures++;
                        if (ShouldLogFailure(consecutiveFailures))
                        {
                            Logger.Log($"Local IPC disconnected ({consecutiveFailures} consecutive "
                                + $"failures, retrying in {RestartDelayMilliseconds(consecutiveFailures)} ms): "
                                + e.Message);
                        }
                    }
                    finally
                    {
                        if (connected)
                        {
                            try { onDisconnected?.Invoke(connectionGeneration); }
                            catch { /* Health reporting must not kill the loop. */ }
                        }
                    }

                    int delay = consecutiveFailures == 0
                        ? 1000
                        : RestartDelayMilliseconds(consecutiveFailures);
                    try
                    {
                        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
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
        // Every stamp belongs to a generation: connecting, disconnecting
        // and resetting for a new child each advance it, and writes
        // carrying an older generation (a heartbeat or disconnect from
        // the previous child's connection arriving after the new child
        // connected) are dropped instead of being attributed to the new
        // child. All fields are guarded by PipeHealthLock so a stamp and
        // its generation can never be observed torn.
        private static readonly object PipeHealthLock = new();
        private static int pipeHealthGeneration;
        private static bool pipeConnected;
        private static long pipeConnectedTick;
        private static long pipeDisconnectedTick;
        private static long pipeHeartbeatTick;

        internal static int CurrentPipeHealthGeneration
        {
            get { lock (PipeHealthLock) { return pipeHealthGeneration; } }
        }

        internal static bool PipeConnected
        {
            get { lock (PipeHealthLock) { return pipeConnected; } }
        }

        internal static long PipeConnectedTick
        {
            get { lock (PipeHealthLock) { return pipeConnectedTick; } }
        }

        // When the pipe last went from connected to disconnected, or 0 if
        // it has not disconnected since the server (re)started.
        internal static long PipeDisconnectedTick
        {
            get { lock (PipeHealthLock) { return pipeDisconnectedTick; } }
        }

        // Last heartbeat from the helper's UI thread, or 0 if none since
        // the pipe (re)connected. A connected pipe with a stale heartbeat
        // means a hung helper, which the supervisor restarts.
        internal static long PipeHeartbeatTick
        {
            get { lock (PipeHealthLock) { return pipeHeartbeatTick; } }
        }

        internal static void NotePipeHeartbeat() =>
            NotePipeHeartbeat(CurrentPipeHealthGeneration);

        internal static void NotePipeHeartbeat(int generation)
        {
            lock (PipeHealthLock)
            {
                if (generation == pipeHealthGeneration)
                {
                    pipeHeartbeatTick = Environment.TickCount64;
                }
            }
        }

        // Called by the supervisor immediately before launching a fresh
        // helper, so health stamps left by the previous child (above all
        // an old disconnect tick) cannot make the new child look stale
        // before it has had a chance to connect.
        internal static void ResetPipeHealthForNewChild()
        {
            lock (PipeHealthLock)
            {
                // Advance the generation so any stamp still in flight
                // from the previous child is dropped on arrival.
                pipeHealthGeneration++;
                pipeConnected = false;
                pipeConnectedTick = 0;
                pipeDisconnectedTick = 0;
                pipeHeartbeatTick = 0;
            }
        }

        // Returns the generation for this connection; the matching
        // disconnect and its heartbeats must present it.
        internal static int OnPipeConnected()
        {
            long now = Environment.TickCount64;
            int generation;
            lock (PipeHealthLock)
            {
                generation = ++pipeHealthGeneration;
                pipeConnectedTick = now;
                pipeDisconnectedTick = 0;
                // Grace starts at connect: the first heartbeat is due
                // within one heartbeat interval of the helper hooking
                // its UI.
                pipeHeartbeatTick = now;
                pipeConnected = true;
            }

            Logger.LogDebug("Clipboard helper pipe connected.");
            return generation;
        }

        internal static void OnPipeDisconnected(int generation)
        {
            lock (PipeHealthLock)
            {
                if (generation != pipeHealthGeneration)
                {
                    // A superseded connection disconnecting late must
                    // not mark the current child disconnected.
                    return;
                }

                pipeHealthGeneration++;
                pipeConnected = false;
                pipeDisconnectedTick = Environment.TickCount64;
                pipeHeartbeatTick = 0;
            }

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
            ResetPipeHealthForNewChild();
            // Invalidate any scheduled automatic retry: a cleanup during
            // shutdown must not be undone by a pending restart.
            Interlocked.Increment(ref serverGeneration);
            serverRestartFailures = 0;
            nextServerRestartTick = 0;
            IpcChannelHelper.IpcChannelCreated = false;
        }

        private static CancellationTokenSource _serverTaskCancellationSource;
        private static Task _serverTask;

        // True when the accept loop is running. A completed loop (fault or
        // cancellation outside cleanup) is restarted by CreateIpcServer
        // instead of leaving clipboard sync dead for the process lifetime.
        internal static bool IpcServerRunning =>
            _serverTask is { IsCompleted: false };

        // Restart discipline for a faulting server loop: exponential
        // backoff between restarts and at most one error balloon per
        // throttle window, so a persistent fault cannot spin restarts or
        // spam the user. A loop found running resets the failure count.
        private static int serverRestartFailures;
        private static long nextServerRestartTick;
        private static long lastServerTooltipTick;

        internal const long ServerTooltipThrottleMilliseconds = 5 * 60_000;

        internal static long ServerRestartDelayMilliseconds(int consecutiveFailures) =>
            Math.Min(60_000, 1000 << Math.Clamp(consecutiveFailures - 1, 0, 6));

        internal static bool ShouldRestartIpcServer(long nowTick, long nextAllowedTick) =>
            nowTick >= nextAllowedTick;

        internal static bool ShouldShowServerTooltip(long nowTick, long lastShownTick) =>
            lastShownTick == 0
            || nowTick - lastShownTick >= ServerTooltipThrottleMilliseconds;

        // Automatic retries are bounded: after this many consecutive
        // restarts the loop stays down until the next explicit socket
        // reopen, instead of restarting forever in the background.
        internal const int MaxAutomaticServerRestarts = 10;
        private static int serverRetryScheduled;
        private static int serverGeneration;

        internal static bool ShouldScheduleServerRetry(int consecutiveFailures) =>
            consecutiveFailures <= MaxAutomaticServerRestarts;

        private static void ScheduleIpcServerRetry(long delayMilliseconds)
        {
            if (!ShouldScheduleServerRetry(serverRestartFailures)
                || Interlocked.Exchange(ref serverRetryScheduled, 1) != 0)
            {
                return;
            }

            int generation = Volatile.Read(ref serverGeneration);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(
                        (int)Math.Clamp(delayMilliseconds, 1, 60_000)).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Exchange(ref serverRetryScheduled, 0);
                }

                if (Volatile.Read(ref serverGeneration) == generation)
                {
                    CreateIpcServer(cleanup: false);
                }
            });
        }

        internal static void CreateIpcServer(bool cleanup)
        {
            try
            {
                if (cleanup)
                {
                    CleanupStream();
                    return;
                }

                if (IpcServerRunning)
                {
                    serverRestartFailures = 0;
                    return;
                }

                long now = Environment.TickCount64;
                if (_serverTask != null)
                {
                    if (!ShouldRestartIpcServer(now, nextServerRestartTick))
                    {
                        // Nobody may call again after the backoff expires;
                        // schedule the retry so IPC recovers on its own.
                        Logger.LogDebug("Clipboard IPC server loop restart is backing off.");
                        ScheduleIpcServerRetry(nextServerRestartTick - now);
                        return;
                    }

                    serverRestartFailures++;
                    nextServerRestartTick = now
                        + ServerRestartDelayMilliseconds(serverRestartFailures);
                    if (serverRestartFailures == 1 || serverRestartFailures % 5 == 0)
                    {
                        Logger.Log($"Clipboard IPC server loop had stopped; restarting it "
                            + $"({serverRestartFailures} consecutive restarts).");
                    }

                    int failures = serverRestartFailures;
                    CleanupStream();
                    // CleanupStream resets the backoff state; restore it so
                    // repeated instant faults keep backing off.
                    serverRestartFailures = failures;
                    nextServerRestartTick = now
                        + ServerRestartDelayMilliseconds(serverRestartFailures);
                }

                _serverTaskCancellationSource = new CancellationTokenSource();
                CancellationToken cancellationToken = _serverTaskCancellationSource.Token;
                ResetPipeHealthForNewChild();

                _serverTask = IpcChannel<ClipboardHelper>.StartIpcServer(
                    CurrentPipeName, cancellationToken, OnPipeConnected, OnPipeDisconnected);
                IpcChannelHelper.IpcChannelCreated = true;
            }
            catch (Exception e)
            {
                IpcChannelHelper.IpcChannelCreated = false;
                long now = Environment.TickCount64;
                serverRestartFailures++;
                nextServerRestartTick = now
                    + ServerRestartDelayMilliseconds(serverRestartFailures);
                if (ShouldShowServerTooltip(now, lastServerTooltipTick))
                {
                    lastServerTooltipTick = now;
                    Common.ShowToolTip("Error setting up clipboard sharing, clipboard sharing will not work!", 5000, ToolTipIcon.Error);
                }

                Logger.Log(e);
                ScheduleIpcServerRetry(ServerRestartDelayMilliseconds(serverRestartFailures));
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
                    IClipboardHelper proxy = JsonRpc.Attach<IClipboardHelper>(stream);
                    StartHeartbeat(proxy);
                    return proxy;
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

        internal const int HeartbeatIntervalMilliseconds = 5000;

        // The proxy the running heartbeat loop pings, or null. The latch
        // is per proxy, not a one-shot for the process: CreateIpcClient
        // can hand out a fresh proxy after a reconnect, and the old
        // one-shot latch left that proxy unpinged (its loop had stopped
        // on the dead channel, or kept pinging the dead proxy), so the
        // supervisor saw a connected pipe with a stale heartbeat and
        // restarted a healthy helper.
        private static object heartbeatProxy;

        // Claims the heartbeat loop for this proxy. False only when a
        // loop for this same proxy is already running; a different
        // proxy supersedes the old loop, which notices it is no longer
        // current and stops.
        internal static bool TryClaimHeartbeat(object proxy)
        {
            if (proxy == null)
            {
                return false;
            }

            while (true)
            {
                object current = Volatile.Read(ref heartbeatProxy);
                if (ReferenceEquals(current, proxy))
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref heartbeatProxy, proxy, current)
                    == current)
                {
                    return true;
                }
            }
        }

        internal static bool IsCurrentHeartbeat(object proxy) =>
            ReferenceEquals(Volatile.Read(ref heartbeatProxy), proxy);

        // Releases the latch, but only for the proxy that owns it: after
        // an exception the same proxy can claim a fresh loop instead of
        // heartbeats being dead for the process lifetime.
        internal static void ReleaseHeartbeat(object proxy) =>
            Interlocked.CompareExchange(ref heartbeatProxy, null, proxy);

        // One-probe-at-a-time gate for the heartbeat loop. The gate is
        // claimed before anything is posted to the UI thread and released
        // only when the whole probe -- UI callback and RPC -- has
        // finished (or, on a timeout, when the abandoned half actually
        // completes), so a hung UI or a hung pipe can never accumulate
        // queued pings.
        //
        // Claims carry a lease, though: a posted UI callback can be
        // silently dropped (handle recreated/disposed between BeginInvoke
        // and pumping), in which case the abandoned half never completes
        // and an unbounded claim would stop heartbeats for the process
        // lifetime even though the UI recovered. After
        // HeartbeatGateLeaseMilliseconds a new probe may take the gate
        // over and post again; the claim id ensures the abandoned half,
        // if it ever does run, cannot release its successor's claim.
        // Takeover posts at most one extra callback per lease period, so
        // a genuinely hung UI still cannot accumulate a queue.
        internal const int HeartbeatGateLeaseMilliseconds = 15_000;

        internal sealed class HeartbeatPingGate
        {
            private readonly object gateLock = new();
            private long currentClaimId;
            private long claimExpiryTick;
            private long nextClaimId;

            internal bool IsClaimed
            {
                get
                {
                    lock (gateLock)
                    {
                        return currentClaimId != 0;
                    }
                }
            }

            internal bool TryClaim() =>
                TryClaim(
                    Environment.TickCount64,
                    HeartbeatGateLeaseMilliseconds,
                    out _);

            internal bool TryClaim(
                long nowTick, long leaseMilliseconds, out long claimId)
            {
                lock (gateLock)
                {
                    if (currentClaimId != 0 && nowTick < claimExpiryTick)
                    {
                        claimId = 0;
                        return false;
                    }

                    // Free, or the previous claim's lease expired (its
                    // callback/RPC was dropped or wedged): take over.
                    claimId = ++nextClaimId;
                    currentClaimId = claimId;
                    claimExpiryTick = nowTick + Math.Max(1, leaseMilliseconds);
                    return true;
                }
            }

            // Releases only the caller's own claim; a stale abandoned
            // half must not free a successor that took over after the
            // lease expired.
            internal void Release(long claimId)
            {
                lock (gateLock)
                {
                    if (claimId != 0 && currentClaimId == claimId)
                    {
                        currentClaimId = 0;
                        claimExpiryTick = 0;
                    }
                }
            }

            internal void Release()
            {
                lock (gateLock)
                {
                    currentClaimId = 0;
                    claimExpiryTick = 0;
                }
            }
        }

        internal enum HeartbeatProbeOutcome
        {
            // UI answered and the RPC completed.
            Sent,

            // A previous probe is still in flight; nothing was posted.
            Skipped,

            // The UI callback did not run within the timeout (hung UI,
            // or the post was dropped). The gate stays claimed until it
            // eventually runs or its lease expires, so no further posts
            // pile up behind it meanwhile; the server-side heartbeat
            // goes stale and the supervisor restarts the helper if the
            // UI really is hung.
            UiTimeout,

            // Superseded by a newer proxy before the RPC was sent.
            Superseded,

            // Posting to the UI failed because the form is gone/disposed.
            UiUnavailable,

            // Posting to the UI threw something unexpected. That is a
            // UI-side failure, not evidence the pipe is dead: the loop
            // keeps probing instead of stopping permanently.
            UiPostFailed,

            // The RPC did not complete within its timeout. Distinct
            // from ChannelDead: one slow/wedged call (busy server,
            // scheduling stall) must not stop the loop forever; only
            // MaxConsecutiveHeartbeatRpcTimeouts in a row do.
            RpcTimeout,

            // The RPC threw: the pipe is gone.
            ChannelDead,
        }

        // Consecutive RPC timeouts that declare the channel dead. A
        // single 5s stall is recoverable; three in a row (with no Sent
        // between) is a wedged pipe, and by then the supervisor's 20s
        // stale bound has long since restarted the helper anyway --
        // stopping just keeps this loop from pinging a corpse if it
        // has not.
        internal const int MaxConsecutiveHeartbeatRpcTimeouts = 3;

        /// <summary>
        /// Loop-stop decision for one probe outcome, keeping the
        /// consecutive-RPC-timeout count. Sent resets the count;
        /// Skipped/UiTimeout/UiUnavailable/UiPostFailed/Superseded
        /// neither count nor reset (a Skipped between timeouts is the
        /// same wedged RPC still holding the gate, not a recovery);
        /// ChannelDead stops immediately.
        /// </summary>
        internal static bool ShouldStopHeartbeatLoop(
            HeartbeatProbeOutcome outcome,
            ref int consecutiveRpcTimeouts)
        {
            switch (outcome)
            {
                case HeartbeatProbeOutcome.Sent:
                    consecutiveRpcTimeouts = 0;
                    return false;
                case HeartbeatProbeOutcome.RpcTimeout:
                    consecutiveRpcTimeouts++;
                    return consecutiveRpcTimeouts
                        >= MaxConsecutiveHeartbeatRpcTimeouts;
                case HeartbeatProbeOutcome.ChannelDead:
                    return true;
                default:
                    return false;
            }
        }

        // Bounds for one probe. The supervisor declares the heartbeat
        // stale after 20s and probes run every
        // HeartbeatIntervalMilliseconds (5s), so even a probe that uses
        // both full timeouts lands its heartbeat about 15s after the
        // previous one, inside the stale bound; the RPC timeout keeps a
        // wedged pipe from pinning the probe (and its gate) forever.
        internal const int HeartbeatUiTimeoutMilliseconds = 5_000;
        internal const int HeartbeatRpcTimeoutMilliseconds = 5_000;

        /// <summary>
        /// One heartbeat probe, decoupled from the UI thread. Only a
        /// lightweight liveness callback is posted to the UI thread --
        /// it just completes a <see cref="TaskCompletionSource{TResult}"/>
        /// -- so a slow or wedged pipe can no longer block
        /// WM_CLIPBOARDUPDATE handling there. Once the UI proves it is
        /// pumping messages, the Heartbeat RPC itself runs on a
        /// background thread with a timeout. (The StreamJsonRpc proxy is
        /// thread-safe -- it forwards to the JsonRpc connection, whose
        /// public surface is safe for concurrent calls -- and the other
        /// proxy calls already arrive from more than one thread; the
        /// gate additionally keeps at most one Heartbeat RPC in flight
        /// at a time, except that an RPC abandoned past the gate lease
        /// may briefly overlap its successor.)
        /// </summary>
        internal static async Task<HeartbeatProbeOutcome> ProbeHeartbeatAsync(
            HeartbeatPingGate gate,
            Func<Action, bool> postToUi,
            Action sendHeartbeat,
            Func<bool> isCurrent,
            int uiTimeoutMilliseconds,
            int rpcTimeoutMilliseconds,
            long gateLeaseMilliseconds = HeartbeatGateLeaseMilliseconds,
            Func<long> nowTick = null)
        {
            nowTick ??= () => Environment.TickCount64;
            if (!gate.TryClaim(nowTick(), gateLeaseMilliseconds, out long claimId))
            {
                return HeartbeatProbeOutcome.Skipped;
            }

            // Set when gate ownership is handed to an abandoned half of
            // the probe (a UI callback or RPC that outlived its timeout):
            // the finally must not release it early, or the next probe
            // would post/call concurrently with the abandoned one.
            bool gateTransferred = false;
            try
            {
                var uiAlive = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                bool posted;
                try
                {
                    posted = postToUi(() => uiAlive.TrySetResult(true));
                }
                catch (Exception e) when (e is InvalidOperationException
                    or ObjectDisposedException)
                {
                    return HeartbeatProbeOutcome.UiUnavailable;
                }
                catch (Exception)
                {
                    // Unexpected post failure: a UI-side problem, not
                    // proof the pipe is dead. Report it distinctly so
                    // the loop keeps probing (and the gate is freed by
                    // the finally) instead of stopping permanently.
                    return HeartbeatProbeOutcome.UiPostFailed;
                }

                if (!posted)
                {
                    return HeartbeatProbeOutcome.UiUnavailable;
                }

                // Cancel the losing delay so a resident helper does
                // not leave two idle timers behind every probe.
                using var uiDelayCts = new CancellationTokenSource();
                Task completed = await Task.WhenAny(
                    uiAlive.Task,
                    Task.Delay(uiTimeoutMilliseconds, uiDelayCts.Token))
                    .ConfigureAwait(false);
                if (completed == uiAlive.Task)
                {
                    uiDelayCts.Cancel();
                }
                else
                {
                    // Hung UI (or a dropped post). The queued callback
                    // owns the gate until it runs or the claim lease
                    // expires; when it finally does run, it only
                    // completes the TCS (no stale RPC is sent for this
                    // probe) and releases its own claim. Until then
                    // every probe is Skipped, so at most one post per
                    // lease period is ever queued -- but a dropped
                    // callback can no longer hold the gate forever.
                    gateTransferred = true;
                    _ = uiAlive.Task.ContinueWith(
                        _ => gate.Release(claimId),
                        TaskScheduler.Default);
                    return HeartbeatProbeOutcome.UiTimeout;
                }

                if (!isCurrent())
                {
                    return HeartbeatProbeOutcome.Superseded;
                }

                Task rpc = Task.Run(sendHeartbeat);
                using var rpcDelayCts = new CancellationTokenSource();
                completed = await Task.WhenAny(
                    rpc, Task.Delay(rpcTimeoutMilliseconds, rpcDelayCts.Token))
                    .ConfigureAwait(false);
                if (completed == rpc)
                {
                    rpcDelayCts.Cancel();
                }
                else
                {
                    // Slow/wedged pipe. The RPC thread keeps the gate
                    // until it actually returns or the claim lease
                    // expires, so no second Heartbeat call overlaps it
                    // meanwhile; observing the task also keeps its
                    // eventual fault from going unobserved. This is a
                    // timeout, not yet a dead channel: the loop counts
                    // consecutive timeouts and only stops at the limit.
                    gateTransferred = true;
                    _ = rpc.ContinueWith(
                        t =>
                        {
                            _ = t.Exception;
                            gate.Release(claimId);
                        },
                        TaskScheduler.Default);
                    return HeartbeatProbeOutcome.RpcTimeout;
                }

                try
                {
                    await rpc.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The RPC itself threw: pipe is gone. The helper's
                    // other RPC paths own quitting; the loop stops
                    // pinging a dead channel and releases the latch so a
                    // later client can restart the heartbeat.
                    return HeartbeatProbeOutcome.ChannelDead;
                }

                return HeartbeatProbeOutcome.Sent;
            }
            catch (Exception)
            {
                // Anything else (isCurrent, TCS plumbing) is not
                // evidence the pipe is dead either; keep probing.
                return HeartbeatProbeOutcome.UiPostFailed;
            }
            finally
            {
                if (!gateTransferred)
                {
                    gate.Release(claimId);
                }
            }
        }

        // The liveness callback is posted to the helper's UI thread: if
        // that thread is hung, the queued callback never runs, no RPC is
        // sent, the server's heartbeat goes stale, and the supervisor
        // restarts the helper. A background-only ping would keep
        // succeeding while clipboard sync is dead. At most one probe is
        // ever in flight (see HeartbeatPingGate), so a hung UI does not
        // accumulate posts -- previously pingQueued was cleared at the
        // start of the UI callback, before the synchronous RPC ran on
        // the UI thread, which both blocked clipboard updates behind a
        // slow pipe and let BeginInvoke posts pile up.
        private static void StartHeartbeat(IClipboardHelper proxy)
        {
            if (!TryClaimHeartbeat(proxy))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                var gate = new HeartbeatPingGate();
                int consecutiveRpcTimeouts = 0;
                try
                {
                    while (IsCurrentHeartbeat(proxy))
                    {
                        await Task.Delay(HeartbeatIntervalMilliseconds)
                            .ConfigureAwait(false);
                        FormHelper form = ClipboardMMHelper.HelperForm;
                        if (form == null || form.IsDisposed
                            || !form.IsHandleCreated)
                        {
                            // UI not hooked yet (startup grace on the
                            // server) or shutting down.
                            continue;
                        }

                        HeartbeatProbeOutcome outcome =
                            await ProbeHeartbeatAsync(
                                gate,
                                postToUi: callback =>
                                {
                                    form.BeginInvoke(callback);
                                    return true;
                                },
                                sendHeartbeat: () => proxy.Heartbeat(),
                                isCurrent: () => IsCurrentHeartbeat(proxy),
                                HeartbeatUiTimeoutMilliseconds,
                                HeartbeatRpcTimeoutMilliseconds)
                            .ConfigureAwait(false);

                        if (ShouldStopHeartbeatLoop(
                                outcome, ref consecutiveRpcTimeouts))
                        {
                            // Dead channel (RPC threw, or RPC timeouts
                            // reached the consecutive limit): stop. The
                            // finally releases the latch (only if still
                            // ours) so a later client -- or this proxy
                            // again -- can restart the heartbeat instead
                            // of it staying latched off for the process
                            // lifetime. A single RPC timeout no longer
                            // ends the loop permanently.
                            return;
                        }

                        // Sent / Skipped / UiTimeout / Superseded /
                        // UiUnavailable / UiPostFailed / RpcTimeout
                        // (below the consecutive limit): keep looping.
                        // UiUnavailable can be a handle-recreation race between the form
                        // check and BeginInvoke; the next interval
                        // re-checks the form, and a permanently disposed
                        // form is filtered there. Skipped and UiTimeout
                        // mean a probe is still in flight behind a hung
                        // UI; the gate prevents any further posts until
                        // it resolves, and Superseded exits via the loop
                        // condition.
                    }
                }
                finally
                {
                    // However the loop ends -- superseded, dead channel,
                    // UI gone -- the latch must not stay claimed by a
                    // loop that no longer runs. CompareExchange inside
                    // keeps a newer proxy's claim intact.
                    ReleaseHeartbeat(proxy);
                }
            });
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

        // For the heartbeat sender: pings must run on this form's UI thread.
        internal static FormHelper HelperForm => helperForm;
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
