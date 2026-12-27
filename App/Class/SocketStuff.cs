// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MouseWithoutBorders.Core;

// <summary>
//     Socket code.
// </summary>
// <history>
//     2008 created by Truong Do (ductdo).
//     2009-... modified by Truong Do (TruongDo).
//     2023- Included in PowerToys.
// </history>
using MouseWithoutBorders.Exceptions;

using Clipboard = MouseWithoutBorders.Core.Clipboard;
using Thread = MouseWithoutBorders.Core.Thread;

[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#SendData(System.Byte[])", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#Close()", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#CreateSocket(System.Boolean)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#SendData(System.Byte[],MouseWithoutBorders.IP)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#SendData(System.Object)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#SendFile(System.Net.Sockets.Socket,System.String)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#MainTCPRoutine(System.Net.Sockets.Socket,System.String)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#TCPServerThread(System.Object)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#SendClipboardData(System.Object)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#StartNewTcpClient(MouseWithoutBorders.MachineInf)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#StartNewTcpServer(System.Net.Sockets.Socket,System.String)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#UpdateTCPClients()", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#UpdateTcpSockets(System.Net.Sockets.Socket,MouseWithoutBorders.SocketStatus)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Usage", "CA2201:DoNotRaiseReservedExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#.ctor(System.Int32,System.Boolean)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.SocketStuff.#SendData(System.Byte[],MouseWithoutBorders.IP,System.Int32)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1001:TypesThatOwnDisposableFieldsShouldBeDisposable", Scope = "type", Target = "MouseWithoutBorders.SocketStuff", Justification = "Dotnet port with style preservation")]

namespace MouseWithoutBorders.Class
{
    internal enum SocketStatus : int
    {
        NA = 0,
        Resolving = 1,
        Connecting = 2,
        Handshaking = 3,
        Error = 4,
        ForceClosed = 5,
        InvalidKey = 6,
        Timeout = 7,
        SendError = 8,
        Connected = 9,
    }

    internal class TcpSk : IDisposable
    {
        public TcpSk(bool isClient, Socket s, SocketStatus status, string machineName, IPAddress address = null)
        {
            IsClient = isClient;
            BackingSocket = s;
            Status = status;
            MachineName = machineName;
            Address = address;
            BirthTime = Common.GetTick();
        }

        public bool IsClient { get; set; }

        public Socket BackingSocket { get; set; }

        public SocketStatus Status { get; set; }

        public string MachineName { get; set; }

        public long BirthTime { get; set; }

        public uint MachineId { get; set; }

        public IPAddress Address { get; set; }

        internal LiteLink Link;
        internal byte[] OutboundSeed, InboundSeed;
        private Stream encryptedStream;
        private Stream decryptedStream;
        private Stream socketStream;

        public Stream EncryptedStream
        {
            get
            {
                if (encryptedStream == null && BackingSocket.Connected)
                {
                    encryptedStream = Encryption.GetEncryptedStream(new NetworkStream(BackingSocket), out OutboundSeed);
                    Common.SendOrReceiveARandomDataBlockPerInitialIV(encryptedStream);
                }

                return encryptedStream;
            }
        }

        public Stream DecryptedStream
        {
            get
            {
                if (decryptedStream == null && BackingSocket.Connected)
                {
                    decryptedStream = Encryption.GetDecryptedStream(new NetworkStream(BackingSocket), out InboundSeed);
                    Common.SendOrReceiveARandomDataBlockPerInitialIV(decryptedStream, false);
                }

                return decryptedStream;
            }
        }

        public Stream SocketStream
        {
            get
            {
                if (socketStream == null && BackingSocket.Connected)
                {
                    socketStream = new NetworkStream(BackingSocket);
                }

                return socketStream;
            }
        }

        public void Dispose()
        {
            encryptedStream?.Dispose();

            decryptedStream?.Dispose();

            socketStream?.Dispose();
        }
    }

    /// <summary>
    /// Counts invalid-handshake attempts per remote IP (not per endpoint:
    /// rotating source ports must not reset the count), with a hard cap on
    /// tracked addresses and expiry, so a flood from many addresses cannot
    /// grow the table without bound. Counting alone does not slow an
    /// attacker down, so it also rate-limits: once an address reaches
    /// <see cref="RateLimitThreshold"/> failures, new unauthenticated
    /// connections from it are refused for <see cref="RateLimitCooldown"/>
    /// after the last failure (refused connections record nothing, so the
    /// cooldown is not extended by hammering; the next attempt after it
    /// either authenticates -- clearing the entry -- or fails and starts a
    /// fresh cooldown, i.e. about one guess per minute). Pure/lock-guarded
    /// so it is unit-testable.
    /// </summary>
    internal static class FailedAttemptTracker
    {
        internal const int MaxEntries = 256;
        internal const int MaxCount = 1000;
        internal const int RateLimitThreshold = 10;
        internal static readonly TimeSpan RateLimitCooldown = TimeSpan.FromSeconds(60);
        internal const long RateLimitCooldownMilliseconds = 60_000;
        private const long EntryLifetimeMilliseconds = 10 * 60_000;

        // Last-seen stamps are monotonic ticks (Environment.TickCount64 in
        // production): a wall-clock jump must not extend or erase a
        // cooldown. The DateTime overloads below only convert to the same
        // millisecond scale for callers/tests that already have a UTC time.
        private static readonly Dictionary<string, (int Count, long LastSeenTick)> Entries = new();
        private static readonly object EntriesLock = new();

        internal static int TrackedCount
        {
            get
            {
                lock (EntriesLock)
                {
                    return Entries.Count;
                }
            }
        }

        internal static void ResetForTests()
        {
            lock (EntriesLock)
            {
                Entries.Clear();
            }
        }

        /// <summary>Strips the port from an endpoint string, keeping the IP.</summary>
        internal static string NormalizeIp(string remoteEndPoint)
        {
            if (string.IsNullOrWhiteSpace(remoteEndPoint))
            {
                return string.Empty;
            }

            string value = remoteEndPoint.Trim();
            string host;
            if (value.StartsWith("[", StringComparison.Ordinal))
            {
                int closing = value.IndexOf(']');
                host = closing > 1 ? value.Substring(1, closing - 1) : value;
            }
            else
            {
                int lastColon = value.LastIndexOf(':');
                int firstColon = value.IndexOf(':');
                // IPv4:port has exactly one colon; a bare IPv6 address has
                // many and no port to strip.
                host = lastColon > 0 && lastColon == firstColon
                    ? value.Substring(0, lastColon)
                    : value;
            }

            // Canonicalise parseable addresses so the same peer cannot
            // split its count (or dodge a cooldown) across spellings:
            // the dual-mode listener reports IPv4 peers as v4-mapped
            // IPv6 ("::ffff:192.0.2.1") while a socket to the same peer
            // reports plain IPv4, and IPv6 has many equivalent
            // expanded/compressed/upper-case forms. A zone id
            // ("fe80::1%12") is interface-local, not identity.
            string unzoned = host;
            int zone = unzoned.IndexOf('%');
            if (zone > 0)
            {
                unzoned = unzoned.Substring(0, zone);
            }

            if (IPAddress.TryParse(unzoned, out IPAddress address))
            {
                if (address.IsIPv4MappedToIPv6)
                {
                    address = address.MapToIPv4();
                }

                return address.ToString();
            }

            return host;
        }

        internal static int Record(string remoteEndPoint, DateTime utcNow) =>
            Record(remoteEndPoint, utcNow.Ticks / TimeSpan.TicksPerMillisecond);

        internal static int Record(string remoteEndPoint, long nowTick)
        {
            string ip = NormalizeIp(remoteEndPoint);
            if (ip.Length == 0)
            {
                return 0;
            }

            lock (EntriesLock)
            {
                PruneExpired(nowTick);
                if (Entries.TryGetValue(ip, out var entry))
                {
                    int count = Math.Min(entry.Count + 1, MaxCount);
                    Entries[ip] = (count, nowTick);
                    return count;
                }

                if (Entries.Count >= MaxEntries)
                {
                    EvictOldest();
                }

                Entries[ip] = (1, nowTick);
                return 1;
            }
        }

        /// <summary>
        /// True when new unauthenticated connections from this address must
        /// be refused outright (see class summary).
        /// </summary>
        internal static bool IsRateLimited(string remoteEndPoint, DateTime utcNow) =>
            IsRateLimited(remoteEndPoint, utcNow.Ticks / TimeSpan.TicksPerMillisecond);

        internal static bool IsRateLimited(string remoteEndPoint, long nowTick)
        {
            string ip = NormalizeIp(remoteEndPoint);
            if (ip.Length == 0)
            {
                return false;
            }

            lock (EntriesLock)
            {
                PruneExpired(nowTick);
                return Entries.TryGetValue(ip, out var entry)
                    && entry.Count >= RateLimitThreshold
                    && nowTick - entry.LastSeenTick < RateLimitCooldownMilliseconds;
            }
        }

        /// <summary>
        /// A successful authentication clears the address's failures, so a
        /// peer that fixed its security key is not kept out by old attempts
        /// (beyond at most one cooldown already in progress).
        /// </summary>
        internal static void Clear(string remoteEndPoint)
        {
            string ip = NormalizeIp(remoteEndPoint);
            if (ip.Length == 0)
            {
                return;
            }

            lock (EntriesLock)
            {
                Entries.Remove(ip);
            }
        }

        private static void PruneExpired(long nowTick)
        {
            List<string> expired = null;
            foreach (var pair in Entries)
            {
                if (nowTick - pair.Value.LastSeenTick > EntryLifetimeMilliseconds)
                {
                    (expired ??= new List<string>()).Add(pair.Key);
                }
            }

            if (expired != null)
            {
                foreach (string ip in expired)
                {
                    Entries.Remove(ip);
                }
            }
        }

        private static void EvictOldest()
        {
            string oldestIp = null;
            long oldest = long.MaxValue;
            foreach (var pair in Entries)
            {
                if (pair.Value.LastSeenTick < oldest)
                {
                    oldest = pair.Value.LastSeenTick;
                    oldestIp = pair.Key;
                }
            }

            if (oldestIp != null)
            {
                Entries.Remove(oldestIp);
            }
        }
    }

    /// <summary>
    /// Bounds concurrent unauthenticated inbound connections (message and
    /// clipboard sockets share the budget): at most
    /// <see cref="MaxGlobal"/> in total and <see cref="MaxPerIp"/> per
    /// remote IP. Without it, a flood of connections that never complete
    /// the handshake each pin a thread/socket until the receive timeout,
    /// and the accept loop spawns unbounded tasks. A lease is held from
    /// accept until the peer authenticates (or the connection ends), then
    /// disposed exactly once. Pure/lock-guarded so it is unit-testable.
    /// </summary>
    internal static class UnauthenticatedConnectionGate
    {
        internal const int MaxGlobal = 16;
        internal const int MaxPerIp = 4;

        private static readonly Dictionary<string, int> PerIp = new();
        private static readonly object GateLock = new();
        private static int _global;

        internal static int GlobalCount
        {
            get
            {
                lock (GateLock)
                {
                    return _global;
                }
            }
        }

        internal static void ResetForTests()
        {
            lock (GateLock)
            {
                PerIp.Clear();
                _global = 0;
            }
        }

        internal static bool TryAcquire(string remoteEndPoint, out IDisposable lease)
        {
            lease = null;
            string ip = FailedAttemptTracker.NormalizeIp(remoteEndPoint);
            lock (GateLock)
            {
                if (_global >= MaxGlobal)
                {
                    return false;
                }

                if (ip.Length > 0
                    && PerIp.TryGetValue(ip, out int count)
                    && count >= MaxPerIp)
                {
                    return false;
                }

                _global++;
                if (ip.Length > 0)
                {
                    PerIp[ip] = PerIp.TryGetValue(ip, out int existing) ? existing + 1 : 1;
                }

                lease = new Lease(ip);
                return true;
            }
        }

        private sealed class Lease : IDisposable
        {
            private string _ip;

            internal Lease(string ip) => _ip = ip;

            public void Dispose()
            {
                string ip = Interlocked.Exchange(ref _ip, null);
                if (ip == null)
                {
                    return;
                }

                lock (GateLock)
                {
                    if (_global > 0)
                    {
                        _global--;
                    }

                    if (ip.Length > 0 && PerIp.TryGetValue(ip, out int count))
                    {
                        if (count <= 1)
                        {
                            PerIp.Remove(ip);
                        }
                        else
                        {
                            PerIp[ip] = count - 1;
                        }
                    }
                }
            }
        }
    }

    /// <summary>How an unauthenticated connection failed.</summary>
    internal enum UnauthenticatedFailureKind
    {
        InvalidKey,
        Timeout,
        Error,
        ClipboardHandshake,

        // The clipboard header decrypted with the shared key and named
        // a machine, but no trusted main connection to that machine is
        // active (it is reconnecting, asleep, or the main socket was
        // just reopened). That is a key holder arriving out of order,
        // not a guessing attempt.
        ClipboardNoTrustedMainConnection,
        UnexpectedPackage,
        ConnectionFailed,
    }

    /// <summary>
    /// Which unauthenticated failures feed <see cref="FailedAttemptTracker"/>.
    /// Every inbound failure path counts -- wrong key, handshake timeout,
    /// error packages, clipboard handshake, dropped connection -- otherwise
    /// an attacker just switches to whichever path is not counted and
    /// guesses forever. Authenticated failures never count (a trusted peer
    /// that sleeps/wakes must not lock itself out), an error package with
    /// no bytes is a clean close, and outbound failures never count at
    /// all: a connection we initiated failing -- wrong key on either
    /// side, timeout, drop -- is our own reconnect loop, and counting it
    /// let that loop rate-limit the legitimate peer's inbound attempts
    /// (and keep refreshing the cooldown) when our key was the wrong
    /// one. A clipboard header that decrypted correctly but arrived
    /// without a trusted main connection likewise proves the key and
    /// must not count.
    /// </summary>
    internal static class UnauthenticatedFailurePolicy
    {
        internal static bool ShouldRecord(
            UnauthenticatedFailureKind kind,
            bool authenticated,
            bool isClient,
            bool receivedAnyBytes)
        {
            if (authenticated || isClient)
            {
                return false;
            }

            return kind switch
            {
                UnauthenticatedFailureKind.Error => receivedAnyBytes,
                UnauthenticatedFailureKind.ClipboardNoTrustedMainConnection => false,
                _ => true,
            };
        }

        // Crossing the threshold (the 11th failure and beyond) is log-only:
        // rate limiting already refuses new attempts, so there is never a
        // dialog to dismiss and never a reason to quit -- a remote attacker
        // must not be able to pop UI or kill the app (least of all the
        // lock-screen service instance) with invalid handshakes. Logging is
        // throttled so the flood cannot flood the log either.
        internal static bool ShouldLogConnectionLimit(int failedAttempts) =>
            failedAttempts == FailedAttemptTracker.RateLimitThreshold + 1
            || (failedAttempts > FailedAttemptTracker.RateLimitThreshold
                && failedAttempts % 50 == 0);
    }

    /// <summary>
    /// Absolute deadline for a blocking socket phase. A per-read receive
    /// timeout alone does not bound a trickle: a peer sending one byte just
    /// before each timeout keeps every individual read "in time" while the
    /// frame/handshake never finishes. This watchdog closes the socket at
    /// the deadline (monotonic tick), which unblocks whatever read/write is
    /// in progress; disarm it once the phase completes so later traffic on
    /// the same socket is unaffected.
    /// </summary>
    internal sealed class SocketDeadlineWatchdog : IDisposable
    {
        private readonly System.Threading.Timer timer;
        private int disarmed;

        private SocketDeadlineWatchdog(Socket socket, long deadlineTick, Func<bool> shouldClose)
        {
            long remaining = RemainingMilliseconds(deadlineTick, Environment.TickCount64);
            timer = new System.Threading.Timer(
                _ =>
                {
                    if (Volatile.Read(ref disarmed) != 0
                        || (shouldClose != null && !shouldClose()))
                    {
                        return;
                    }

                    try { socket.Close(); }
                    catch (Exception) { /* Already gone; the deadline still held. */ }
                },
                null,
                remaining,
                Timeout.Infinite);
        }

        internal static long RemainingMilliseconds(long deadlineTick, long nowTick) =>
            Math.Max(0, deadlineTick - nowTick);

        internal static SocketDeadlineWatchdog Arm(
            Socket socket, long deadlineTick, Func<bool> shouldClose = null) =>
            new(socket, deadlineTick, shouldClose);

        internal void Disarm()
        {
            if (Interlocked.Exchange(ref disarmed, 1) == 0)
            {
                timer.Dispose();
            }
        }

        public void Dispose() => Disarm();
    }

    /// <summary>
    /// Accept-loop fault policy. A single transient accept error (a client
    /// that resets before accept completes, momentary resource pressure)
    /// must not kill the listener thread for the rest of the session;
    /// equally, a stopped listener must not spin. Transient errors retry
    /// with backoff, unknown errors retry only a few times, and errors
    /// that mean the listener itself is gone stop the loop. If the
    /// listener was stopped, the next accept fails fatally
    /// (InvalidOperationException), so retrying Interrupted/Aborted once
    /// is safe.
    /// </summary>
    internal static class AcceptLoopPolicy
    {
        internal const int MaxConsecutiveTransientFailures = 10;
        internal const int MaxConsecutiveUnknownFailures = 3;

        internal static bool IsTransient(SocketError error) => error is
            SocketError.Interrupted
            or SocketError.ConnectionAborted
            or SocketError.ConnectionReset
            or SocketError.NoBufferSpaceAvailable
            or SocketError.TooManyOpenSockets
            or SocketError.WouldBlock
            or SocketError.NetworkDown
            or SocketError.NetworkUnreachable
            or SocketError.HostUnreachable
            or SocketError.TimedOut
            or SocketError.OperationAborted;

        internal static bool IsFatal(SocketError error) => error is
            SocketError.NotSocket
            or SocketError.InvalidArgument
            or SocketError.AccessDenied
            or SocketError.AddressAlreadyInUse
            or SocketError.AddressNotAvailable
            or SocketError.ProtocolNotSupported
            or SocketError.OperationNotSupported;

        internal static bool ShouldRetry(SocketError error, int consecutiveFailures)
        {
            if (IsFatal(error))
            {
                return false;
            }

            return IsTransient(error)
                ? consecutiveFailures <= MaxConsecutiveTransientFailures
                : consecutiveFailures <= MaxConsecutiveUnknownFailures;
        }

        internal static int RetryDelayMilliseconds(int consecutiveFailures) =>
            Math.Min(2000, 100 << Math.Clamp(consecutiveFailures - 1, 0, 5));

        internal static bool ShouldLog(int consecutiveFailures) =>
            consecutiveFailures == 1 || consecutiveFailures % 5 == 0;
    }

    internal class SocketStuff
    {
        private readonly int bASE_PORT;
        private TcpServer skClipboardServer;
        private TcpServer skMessageServer;
        internal object TcpSocketsLock = new();
        internal static bool InvalidKeyFound;
        internal static bool InvalidKeyFoundOnClientSocket;

        internal const int CONNECT_TIMEOUT = 60000;

        internal List<TcpSk> TcpSockets
        {
            get; private set;

            // set { tcpSockets = value; }
        }

        internal int TcpPort
        {
            get;

            // set { tcpPort = value; }
        }

        // Unauthenticated inbound admission (rate limit + concurrency gate),
        // checked at accept time before any DNS lookup or task/thread is
        // spawned for the connection. Rejections are logged throttled so a
        // flood cannot flood the log either.
        private static int unauthenticatedRejections;

        internal static bool TryAdmitUnauthenticated(Socket socket, out IDisposable lease)
        {
            lease = null;
            string remoteEndPoint;
            try
            {
                remoteEndPoint = socket.RemoteEndPoint?.ToString() ?? string.Empty;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException
                or InvalidOperationException)
            {
                return false;
            }

            if (FailedAttemptTracker.IsRateLimited(remoteEndPoint, Environment.TickCount64))
            {
                LogUnauthenticatedRejection(remoteEndPoint, "rate-limited after repeated invalid handshakes");
                return false;
            }

            if (!UnauthenticatedConnectionGate.TryAcquire(remoteEndPoint, out lease))
            {
                LogUnauthenticatedRejection(remoteEndPoint, "too many concurrent unauthenticated connections");
                return false;
            }

            return true;
        }

        // Cheap pre-check used before the reverse-DNS lookup: a rate-limited
        // address is refused immediately, without a lookup or a gate slot.
        // TryAdmitUnauthenticated re-checks when the slot is taken.
        internal static bool IsRateLimitedRemote(Socket socket)
        {
            try
            {
                string remoteEndPoint = socket.RemoteEndPoint?.ToString() ?? string.Empty;
                return FailedAttemptTracker.IsRateLimited(remoteEndPoint, Environment.TickCount64);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException
                or InvalidOperationException)
            {
                return true; // Already gone; nothing to admit.
            }
        }

        /// <summary>
        /// Records one unauthenticated failure (see
        /// <see cref="UnauthenticatedFailurePolicy"/>) and returns the new
        /// count for the address, or 0 when the failure does not count.
        /// Crossing the limit only logs (throttled): no dialog, no quit.
        /// </summary>
        internal static int RecordUnauthenticatedFailure(
            string remoteEndPoint,
            UnauthenticatedFailureKind kind,
            bool authenticated = false,
            bool isClient = false,
            bool receivedAnyBytes = true,
            long nowTick = 0)
        {
            if (!UnauthenticatedFailurePolicy.ShouldRecord(
                    kind, authenticated, isClient, receivedAnyBytes))
            {
                return 0;
            }

            int failedAttempts = FailedAttemptTracker.Record(
                remoteEndPoint, nowTick == 0 ? Environment.TickCount64 : nowTick);
            if (UnauthenticatedFailurePolicy.ShouldLogConnectionLimit(failedAttempts))
            {
                Logger.Log($"Too many invalid connection attempts from "
                    + $"[{FailedAttemptTracker.NormalizeIp(remoteEndPoint)}] "
                    + $"({failedAttempts}, last: {kind}); rate-limiting further "
                    + "attempts. The app keeps running.");
            }

            return failedAttempts;
        }

        private static void LogUnauthenticatedRejection(string remoteEndPoint, string reason)
        {
            int count = Interlocked.Increment(ref unauthenticatedRejections);
            if (count == 1 || count % 50 == 0)
            {
                Logger.Log($"Refusing unauthenticated connection from "
                    + $"[{FailedAttemptTracker.NormalizeIp(remoteEndPoint)}]: {reason} "
                    + $"({count} refusals so far).");
            }
        }

        private static bool firstRun;
        internal readonly LiteHub Hub = new();
        private static int restartCount;

        internal SocketStuff(int port, bool byUser)
        {
            Logger.LogDebug("SocketStuff started.");

            bASE_PORT = port;
            Encryption.Ran = new Random();

            Logger.LogDebug("Validating session...");

            if (Common.CurrentProcess.SessionId != NativeMethods.WTSGetActiveConsoleSessionId())
            {
                if (Common.DesMachineID != Common.MachineID)
                {
                    MachineStuff.SwitchToMultipleMode(false, true);
                }

                if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
                {
                    Common.MainForm.SetTrayIconText("Not physical console session.");
                    if (byUser)
                    {
                        Common.ShowToolTip("Not physical console session.", 5000);
                    }
                }

                Common.MMSleep(1);
                Logger.Log("Not physical console session.");

                throw new NotPhysicalConsoleException("Not physical console session.");
            }

            Logger.LogDebug("Creating socket list and mutex...");

            try
            {
                lock (TcpSocketsLock)
                {
                    TcpSockets = new List<TcpSk>();
                }

                bool dummy1 = Setting.Values.MatrixOneRow; // Reading from reg to variable
                dummy1 = Setting.Values.MatrixCircle;

                if (Setting.Values.IsMyKeyRandom)
                {
                    Setting.Values.MyKey = Encryption.MyKey;
                }

                Encryption.MagicNumber = Encryption.Get24BitHash(Encryption.MyKey);
                Package.PackageID = Setting.Values.PackageID;

                TcpPort = bASE_PORT;

                if (Common.SocketMutex == null)
                {
                    firstRun = true;
                    // Explicit ACL (SYSTEM + interactive users); null when the
                    // name was squatted with a restrictive ACL, in which case
                    // AcquireSocketMutex is a no-op instead of this instance
                    // dying on an access-denied open.
                    Common.SocketMutex = Common.CreateGlobalMutex(
                        $"Global\\{Application.ProductName}-{FrmAbout.AssemblyVersion}-FF7CDABE-1015-0904-1103-24670FA5D16E",
                        out _);
                }

                Common.AcquireSocketMutex();
            }
            catch (AbandonedMutexException e)
            {
                Logger.TelemetryLogTrace($"{nameof(SocketStuff)}: {e.Message}", SeverityLevel.Warning);
            }

            WinAPI.GetScreenConfig();

            if (firstRun && Common.RunOnScrSaverDesktop)
            {
                firstRun = false;
            }

            // JUST_GOT_BACK_FROM_SCREEN_SAVER: For bug: monitor does not turn off after logon screen saver exits
            else if (!Common.RunOnScrSaverDesktop)
            {
                if (Setting.Values.LastX == Common.JUST_GOT_BACK_FROM_SCREEN_SAVER)
                {
                    MachineStuff.NewDesMachineID = Common.DesMachineID = Common.MachineID;
                }
                else
                {
                    // Common.Log("Getting IP: " + Setting.Values.DesMachineID.ToString(CultureInfo.CurrentCulture));
                    Common.LastX = Setting.Values.LastX;
                    Common.LastY = Setting.Values.LastY;

                    if (Common.RunOnLogonDesktop && Setting.Values.DesMachineID == (uint)ID.ALL)
                    {
                        MachineStuff.SwitchToMultipleMode(true, false);
                    }
                    else
                    {
                        MachineStuff.SwitchToMultipleMode(false, false);
                    }
                }
            }

            Exception openSocketErr;

            /*
             * The machine might be getting a new IP address from its DHCP server
             * for ex, when a laptop with a wireless connection just wakes up, might take long time:(
             * */

            Common.GetMachineName(); // IPs might have been changed
            InitAndCleanup.UpdateMachineTimeAndID();

            Logger.LogDebug("Creating sockets...");

            openSocketErr = CreateSocket();

            int sleepSecs = 0, errCode = 0;

            if (openSocketErr != null)
            {
                ConnectionActivity.Current.Record(Common.MachineName, "Could not open network sockets");
                if (openSocketErr is SocketException)
                {
                    errCode = (openSocketErr as SocketException).ErrorCode;

                    switch (errCode)
                    {
                        case 0: // No error.
                            break;

                        case 10048: // WSAEADDRINUSE
                            sleepSecs = 10;

                            // It is reasonable to give a try on restarting MwB processes in other sessions.
                            if (restartCount++ < 5 && WinAPI.IsMyDesktopActive() && !Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
                            {
                                Logger.TelemetryLogTrace("Restarting the service dues to WSAEADDRINUSE.", SeverityLevel.Warning);
                                Program.StartService();
                                InitAndCleanup.PleaseReopenSocket = InitAndCleanup.REOPEN_WHEN_WSAECONNRESET;
                            }

                            break;

                        case 10049: // WSAEADDRNOTAVAIL
                            sleepSecs = 1;
                            break;

                        default:
                            sleepSecs = 5;
                            break;
                    }
                }
                else
                {
                    sleepSecs = 10;
                }

                if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
                {
                    if (byUser)
                    {
                        Common.ShowToolTip(errCode.ToString(CultureInfo.CurrentCulture) + ": " + openSocketErr.Message, 5000, ToolTipIcon.Warning, Setting.Values.ShowClipNetStatus);
                    }
                }

                Common.MMSleep(sleepSecs);
                Common.ReleaseSocketMutex();
                throw new ExpectedSocketException(openSocketErr.Message);
            }
            else
            {
                restartCount = 0;

                if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
                {
                    IpcHelper.CreateIpcServer(false);
                }

                Common.MainForm.UpdateNotifyIcon();
            }
        }

        internal void Close(bool sentWait)
        {
            Hub.Close();
            try
            {
                if (!Common.RunOnScrSaverDesktop)
                {
                    Setting.Values.LastX = Common.LastX;
                    Setting.Values.LastY = Common.LastY;
                    Setting.Values.PackageID = Package.PackageID;

                    // Common.Log("Saving IP: " + Setting.Values.DesMachineID.ToString(CultureInfo.CurrentCulture));
                    Setting.Values.DesMachineID = (uint)Common.DesMachineID;
                }

                _ = Common.ExecuteAndTrace(
                    "Closing sockets",
                    () =>
                    {
                        Logger.LogDebug($"Closing socket [{skMessageServer?.Name}].");
                        skMessageServer?.Close(); // The original ones, not the socket instances produced by the accept() method.
                        skMessageServer = null;

                        Logger.LogDebug($"Closing socket [{skClipboardServer?.Name}].");
                        skClipboardServer?.Close();
                        skClipboardServer = null;
                        try
                        {
                            // If these sockets are failed to be closed then the tool would not function properly, more logs are added for debugging.
                            lock (TcpSocketsLock)
                            {
                                int c = 0;

                                if (TcpSockets != null)
                                {
                                    Logger.LogDebug("********** Closing Sockets: " + TcpSockets.Count.ToString(CultureInfo.InvariantCulture));

                                    List<TcpSk> notClosedSockets = new();

                                    foreach (TcpSk t in TcpSockets)
                                    {
                                        if (t != null && t.BackingSocket != null && t.Status != SocketStatus.Resolving)
                                        {
                                            try
                                            {
                                                t.MachineName = "$*NotUsed*$";
                                                t.Status = t.Status >= 0 ? 0 : t.Status - 1;

                                                if (sentWait)
                                                {
                                                    t.BackingSocket.Close(1);
                                                }
                                                else
                                                {
                                                    t.BackingSocket.Close();
                                                }

                                                c++;

                                                continue;
                                            }
                                            catch (SocketException e)
                                            {
                                                string log = $"Socket.Close error: {e.GetType()}/{e.Message}. This is expected when the socket is already closed by remote host.";
                                                Logger.Log(log);
                                            }
                                            catch (ObjectDisposedException e)
                                            {
                                                string log = $"Socket.Close error: {e.GetType()}/{e.Message}. This is expected when the socket is already disposed.";
                                                Logger.Log(log);
                                            }
                                            catch (Exception e)
                                            {
                                                Logger.Log(e);
                                            }

                                            // If there was an error closing the socket:
                                            if ((int)t.Status > -5)
                                            {
                                                notClosedSockets.Add(t); // Try to give a few times to close the socket later on.
                                            }
                                        }
                                    }

                                    TcpSockets = notClosedSockets;
                                }

                                Logger.LogDebug("********** Sockets Closed: " + c.ToString(CultureInfo.CurrentCulture));
                            }
                        }
                        catch (Exception e)
                        {
                            Logger.Log(e);
                        }
                    },
                    TimeSpan.FromSeconds(3),
                    true);
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
            finally
            {
                Common.ReleaseSocketMutex();
            }

        }

        private Exception CreateSocket()
        {
            try
            {
                skMessageServer = new TcpServer(TcpPort + 1, new ParameterizedThreadStart(TCPServerThread));
                skClipboardServer = new TcpServer(TcpPort, new ParameterizedThreadStart(AcceptConnectionAndSendClipboardData));
            }
            catch (SocketException e)
            {
                Logger.Log(e);
                return e;
            }
            catch (Exception e)
            {
                Logger.Log(e);
                return e;
            }

            Logger.LogDebug("==================================================");
            return null;
        }

        private static int TcpSendData(TcpSk tcp, Span<byte> bytes)
        {
            Stream encryptedStream = tcp.EncryptedStream;

            if (tcp.BackingSocket == null || !tcp.BackingSocket.Connected || encryptedStream == null)
            {
                string log = $"{nameof(TcpSendData)}: The socket is no longer connected, it could have been closed by the remote host.";
                Logger.Log(log);
                throw new ExpectedSocketException(log);
            }

            bytes[3] = (byte)((Encryption.MagicNumber >> 24) & 0xFF);
            bytes[2] = (byte)((Encryption.MagicNumber >> 16) & 0xFF);
            bytes[1] = 0;
            for (int i = 2; i < Package.PACKAGE_SIZE; i++)
            {
                bytes[1] = (byte)(bytes[1] + bytes[i]);
            }

            try
            {
                encryptedStream.Write(bytes);
            }
            catch (IOException e)
            {
                string log = $"{nameof(TcpSendData)}: Exception writing to the socket: {tcp.MachineName}: {e.InnerException?.GetType()}/{e.Message}. (This is expected when the remote machine closes the connection during desktop switch or reconnection.)";
                Logger.Log(log);

                throw e.InnerException is SocketException se ? new ExpectedSocketException(se) : new ExpectedSocketException(log);
            }

            return bytes.Length;
        }

        private static void ProcessReceivedDataEx(byte[] buf)
        {
            int magic;
            byte checksum = 0;

            magic = (buf[3] << 24) + (buf[2] << 16);

            if (magic != (Encryption.MagicNumber & 0xFFFF0000))
            {
                Logger.Log("Magic number invalid!");
                buf[0] = (byte)PackageType.Invalid;
            }

            for (int i = 2; i < Package.PACKAGE_SIZE; i++)
            {
                checksum = (byte)(checksum + buf[i]);
            }

            if (buf[1] != checksum)
            {
                Logger.Log("Checksum invalid!");
                buf[0] = (byte)PackageType.Invalid;
            }

            buf[3] = buf[2] = buf[1] = 0;
        }

        internal static DATA TcpReceiveData(TcpSk tcp, out int bytesReceived)
        {
            byte[] buf = new byte[Package.PACKAGE_SIZE_EX];
            Stream decryptedStream = tcp.DecryptedStream;

            if (tcp.BackingSocket == null || !tcp.BackingSocket.Connected || decryptedStream == null)
            {
                string log = $"{nameof(TcpReceiveData)}: The socket is no longer connected, it could have been closed by the remote host.";
                Logger.Log(log);
                throw new ExpectedSocketException(log);
            }

            DATA package;

            try
            {
                bytesReceived = decryptedStream.ReadEx(buf, 0, Package.PACKAGE_SIZE);

                if (bytesReceived != Package.PACKAGE_SIZE)
                {
                    buf[0] = bytesReceived == 0 ? (byte)PackageType.Error : (byte)PackageType.Invalid;
                }
                else
                {
                    ProcessReceivedDataEx(buf);
                }

                package = new DATA(buf);

                if (package.IsBigPackage)
                {
                    bytesReceived = decryptedStream.ReadEx(buf, Package.PACKAGE_SIZE, Package.PACKAGE_SIZE);

                    if (bytesReceived != Package.PACKAGE_SIZE)
                        throw new ExpectedSocketException("Incomplete extended packet.");
                    package.Bytes = buf;
                }
            }
            catch (IOException e)
            {
                string log = $"{nameof(TcpReceiveData)}: Exception reading from the socket: {tcp.MachineName}: {e.InnerException?.GetType()}/{e.Message}. (This is expected when the remote machine closes the connection during desktop switch or reconnection.)";
                Logger.Log(log);

                throw e.InnerException is SocketException se ? new ExpectedSocketException(se) : new ExpectedSocketException(log);
            }

            return package;
        }

        private static void PreProcessData(PackageType type)
        {
            switch (type)
            {
                case PackageType.Keyboard:
                    Package.PackageSent.Keyboard++;
                    break;

                case PackageType.Mouse:
                    Package.PackageSent.Mouse++;
                    break;

                case PackageType.Heartbeat:
                case PackageType.Heartbeat_ex:
                    Package.PackageSent.Heartbeat++;
                    break;

                case PackageType.Hello:
                    Package.PackageSent.Hello++;
                    break;

                case PackageType.ByeBye:
                    Package.PackageSent.ByeBye++;
                    break;

                case PackageType.Matrix:
                    Package.PackageSent.Matrix++;
                    break;

                default:
                    byte subtype = (byte)((uint)type & 0x000000FF);
                    switch (subtype)
                    {
                        case (byte)PackageType.ClipboardText:
                            Package.PackageSent.ClipboardText++;
                            break;

                        case (byte)PackageType.ClipboardImage:
                            Package.PackageSent.ClipboardImage++;
                            break;

                        default:
                            // Common.Log("Send: Other type (1-17)");
                            break;
                    }

                    break;
            }
        }

        internal int TcpSend(TcpSk tcp, DATA data)
        {
            PreProcessData(data.Type);

            if (data.Src == ID.NONE)
            {
                data.Src = Common.MachineID;
            }

            Span<byte> dataAsBytes = stackalloc byte[data.WireSize];
            data.CopyTo(dataAsBytes);
            int rv;
            lock (tcp) rv = TcpSendData(tcp, dataAsBytes);
            if (rv < dataAsBytes.Length)
            {
                Logger.Log("TcpSend error! Length of sent data is unexpected.");
                UpdateTcpSockets(tcp, SocketStatus.SendError);
                throw new SocketException((int)SocketStatus.SendError);
            }

            return rv;
        }

        private void TCPServerThread(object param)
        {
            // SuppressFlow fixes an issue on service mode, where the helper process can't get enough permissions to be started again.
            // More details can be found on: https://github.com/microsoft/PowerToys/pull/36892
            using var asyncFlowControl = ExecutionContext.SuppressFlow();

            TcpListener server = param as TcpListener;
            int consecutiveFailures = 0;
            while (true)
            {
                Socket s;
                try
                {
                    Logger.LogDebug("TCPServerThread: Waiting for request...");
                    s = server.AcceptSocket();
                    consecutiveFailures = 0;
                }
                catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
                {
                    // Listener stopped (socket reopen/shutdown): the loop's
                    // job is done, this is not a transient fault.
                    Logger.Log($"TCPServerThread.AcceptSocket: The server socket could have been closed. {e.Message}");
                    return;
                }
                catch (SocketException e)
                {
                    consecutiveFailures++;
                    if (!AcceptLoopPolicy.ShouldRetry(e.SocketErrorCode, consecutiveFailures))
                    {
                        Logger.Log($"TCPServerThread.AcceptSocket: giving up after "
                            + $"{consecutiveFailures} consecutive failures ({e.SocketErrorCode}).");
                        Logger.Log(e);
                        return;
                    }

                    // Transient (e.g. a client reset before accept finished):
                    // back off briefly and keep listening instead of leaving
                    // the machine unreachable until the next socket reopen.
                    if (AcceptLoopPolicy.ShouldLog(consecutiveFailures))
                    {
                        Logger.Log($"TCPServerThread.AcceptSocket: transient failure "
                            + $"{consecutiveFailures} ({e.SocketErrorCode}: {e.Message}); retrying.");
                    }

                    Thread.Sleep(AcceptLoopPolicy.RetryDelayMilliseconds(consecutiveFailures));
                    continue;
                }
                catch (Exception e)
                {
                    consecutiveFailures++;
                    if (consecutiveFailures > AcceptLoopPolicy.MaxConsecutiveUnknownFailures)
                    {
                        Logger.Log(e);
                        return;
                    }

                    if (AcceptLoopPolicy.ShouldLog(consecutiveFailures))
                    {
                        Logger.Log(e);
                    }

                    Thread.Sleep(AcceptLoopPolicy.RetryDelayMilliseconds(consecutiveFailures));
                    continue;
                }

                // Refuse rate-limited addresses before any lookup; the gate
                // slot itself is only taken after the reverse-DNS lookup so
                // a slow resolver cannot pin unauthenticated slots.
                if (IsRateLimitedRemote(s))
                {
                    try { s.Close(); } catch (Exception) { /* Already gone. */ }
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await AddSocketAsync(s).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        try { s.Close(); } catch (Exception) { /* Already gone. */ }
                        Logger.Log(e);
                    }
                });
            }
        }

        // Reverse DNS is only a display/identity hint (the claimed machine
        // name from the handshake replaces it), so it must never block
        // admission: bounded wait, bounded concurrency, IP fallback.
        internal const int ReverseDnsTimeoutMilliseconds = 2000;
        private static readonly SemaphoreSlim ReverseDnsGate = new(8, 8);

        /// <summary>
        /// Awaits <paramref name="task"/> for at most
        /// <paramref name="timeoutMilliseconds"/>, returning
        /// <paramref name="fallback"/> on timeout. The abandoned task's
        /// eventual fault is observed so it cannot surface as unobserved.
        /// </summary>
        internal static async Task<T> WithTimeoutAsync<T>(
            Task<T> task, int timeoutMilliseconds, T fallback)
        {
            Task completed = await Task.WhenAny(
                task, Task.Delay(timeoutMilliseconds)).ConfigureAwait(false);
            if (completed != task)
            {
                _ = task.ContinueWith(
                    t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted);
                return fallback;
            }

            return await task.ConfigureAwait(false);
        }

        internal static string StripDomain(string hostName, string fallback)
        {
            if (string.IsNullOrEmpty(hostName))
            {
                return fallback;
            }

            int dotPos = hostName.IndexOf('.');
            return dotPos > 0 ? hostName[..dotPos] : hostName;
        }

        private static async Task<string> GetMachineNameFromSocketAsync(Socket socket)
        {
            string stringIP;
            IPAddress address;
            try
            {
                stringIP = socket.RemoteEndPoint?.ToString() ?? string.Empty;
                address = (socket.RemoteEndPoint as IPEndPoint)?.Address;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException
                or InvalidOperationException)
            {
                return string.Empty;
            }

            if (address == null || !ReverseDnsGate.Wait(0))
            {
                // No address, or too many lookups already in flight: the IP
                // is enough until the handshake claims a name.
                return stringIP;
            }

            bool gateReleased = false;
            try
            {
                Task<IPHostEntry> lookup = Dns.GetHostEntryAsync(address);
                // Hold the lookup slot until the resolver actually finishes,
                // even if we stop waiting for it, so abandoned lookups stay
                // bounded too.
                _ = lookup.ContinueWith(
                    _ => ReverseDnsGate.Release(),
                    TaskScheduler.Default);
                gateReleased = true;

                IPHostEntry entry = await WithTimeoutAsync(
                    lookup, ReverseDnsTimeoutMilliseconds, null).ConfigureAwait(false);
                return StripDomain(entry?.HostName, stringIP);
            }
            catch (Exception e) when (e is SocketException or ArgumentException)
            {
                Logger.Log($"{nameof(GetMachineNameFromSocketAsync)}: {e.Message}");
                return stringIP;
            }
            finally
            {
                if (!gateReleased)
                {
                    ReverseDnsGate.Release();
                }
            }
        }

        private async Task AddSocketAsync(Socket s)
        {
            string machineName = await GetMachineNameFromSocketAsync(s).ConfigureAwait(false);

            // Admission (rate limit + concurrency gate) after DNS: the
            // lookup above held no unauthenticated slot.
            if (!TryAdmitUnauthenticated(s, out IDisposable lease))
            {
                try { s.Close(); } catch (Exception) { /* Already gone. */ }
                return;
            }

            try
            {
                Logger.Log($"New connection from client: [{machineName}].");
                TcpSk tcp = AddTcpSocket(false, s, SocketStatus.Connecting, machineName);
                StartNewTcpServer(tcp, machineName, lease);
            }
            catch (Exception)
            {
                lease.Dispose();
                throw;
            }
        }

        private void StartNewTcpServer(TcpSk tcp, string machineName, IDisposable unauthenticatedLease)
        {
            void ServerThread()
            {
                // SuppressFlow fixes an issue on service mode, where the helper process can't get enough permissions to be started again.
                // More details can be found on: https://github.com/microsoft/PowerToys/pull/36892
                using var asyncFlowControl = ExecutionContext.SuppressFlow();

                try
                {
                    // Receiving packages
                    MainTCPRoutine(tcp, machineName, false, unauthenticatedLease);
                }
                catch (Exception e)
                {
                    Logger.Log(e);
                }
            }

            Thread t = new(ServerThread, "TCP Server Thread " + tcp.BackingSocket.LocalEndPoint.ToString() + " : " + machineName);

            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        private bool StillMissing(string name) => ReferenceEquals(Common.Sk, this) && !InvalidKeyFound &&
            MachineStuff.InMachineMatrix(name) && !string.Equals(name, Common.MachineName, StringComparison.OrdinalIgnoreCase) &&
            !Hub.Active.Any(l => l.Alive && string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));

        internal void RetryLostPeers()
        {
            if (InvalidKeyFound || !ReferenceEquals(Common.Sk, this)) return;
            foreach (string name in Hub.Retries.Due(Environment.TickCount64))
            {
                if (!StillMissing(name))
                {
                    Hub.Retries.Forget(name);
                    continue;
                }

                lock (TcpSocketsLock)
                {
                    // A prior DNS lookup, connect, or handshake can outlive a retry interval.
                    if (TcpSockets == null || TcpSockets.Any(s => s.IsClient &&
                        string.Equals(s.MachineName, name, StringComparison.OrdinalIgnoreCase) &&
                        (s.Status == SocketStatus.Connected || (s.Status is SocketStatus.Resolving or SocketStatus.Connecting or SocketStatus.Handshaking
                            && Common.GetTick() - s.BirthTime < CONNECT_TIMEOUT)))) continue;
                }

                StartNewTcpClient(name, recovering: true);
            }
        }

        internal void UpdateTCPClients()
        {
            if (InvalidKeyFound)
            {
                return;
            }

            Logger.LogDebug("!!!!! UpdateTCPClients !!!!!");

            try
            {
                if (MachineStuff.MachineMatrix != null)
                {
                    Logger.LogDebug("MachineMatrix = " + string.Join(", ", MachineStuff.MachineMatrix));

                    foreach (string st in MachineStuff.MachineMatrix)
                    {
                        string machineName = st.Trim();
                        if (!string.IsNullOrEmpty(machineName) &&
                            !machineName.Equals(Common.MachineName.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            bool found = false;

                            found = Common.IsConnectedByAClientSocketTo(machineName);

                            if (found)
                            {
                                Logger.LogDebug(machineName + " is already connected! ^^^^^^^^^^^^^^^^^^^^^");
                                continue;
                            }

                            StartNewTcpClient(machineName);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
        }

        // Reverse lookup is optional. A failed resolver must not blacklist a
        // PC for the lifetime of the application, or across interface changes.
        private static readonly Dictionary<(string Name, IPAddress Address), long> BadIPs = new();
        internal static bool IsBadIP(string machineName, IPAddress ip, long now)
        {
            var key = (machineName.ToUpperInvariant(), ip);
            lock (BadIPs)
            {
                if (!BadIPs.TryGetValue(key, out long expiry)) return false;
                if (now < expiry) return true;
                BadIPs.Remove(key);
                return false;
            }
        }

        internal static void AddBadIP(string machineName, IPAddress ip, long now)
        {
            lock (BadIPs)
            {
                if (BadIPs.Count >= 128) BadIPs.Clear();
                BadIPs[(machineName.ToUpperInvariant(), ip)] = now + 15000;
            }
        }

        internal static void ClearBadIPs()
        {
            lock (BadIPs) BadIPs.Clear();
        }

        internal static List<IPAddress> ParseIpMappings(string machineName, string policy, string manual)
        {
            // Read each source independently. Neither list needs a trailing newline.
            var addresses = new List<IPAddress>();
            AddLines(policy);
            AddLines(manual);
            return addresses;

            void AddLines(string rules)
            {
                if (string.IsNullOrEmpty(rules)) return;
                using var reader = new StringReader(rules);
                while (reader.ReadLine() is string line)
                {
                    var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length >= 2 && fields[0].Trim().Equals(machineName, StringComparison.OrdinalIgnoreCase)
                        && IPAddress.TryParse(fields[1].Trim(), out var ip) && !addresses.Contains(ip))
                    {
                        addresses.Add(ip);
                    }
                }
            }
        }

        internal void StartNewTcpClient(string machineName, bool recovering = false)
        {
            void ClientThread(object obj)
            {
                // SuppressFlow fixes an issue on service mode, where the helper process can't get enough permissions to be started again.
                // More details can be found on: https://github.com/microsoft/PowerToys/pull/36892
                using var asyncFlowControl = ExecutionContext.SuppressFlow();

                IPHostEntry host;
                bool useName2IP = false;
                List<IPAddress> validAddresses = new();

                // Add a dummy socket to show the status.
                if (recovering && !StillMissing(machineName)) return;
                using Socket dummySocket = new(AddressFamily.Unspecified, SocketType.Stream, ProtocolType.Tcp);
                TcpSk dummyTcp = AddTcpSocket(true, dummySocket, SocketStatus.Resolving, machineName);

                Logger.LogDebug("Connecting to: " + machineName);

                var validatedAddresses = ParseIpMappings(machineName, Setting.Values.Name2IpPolicyList, Setting.Values.Name2IP);
                // Keep mapped addresses out of the later DNS pass, even after filtering.
                var seen = validatedAddresses.ToHashSet();
                if (validatedAddresses.Count > 0)
                {
                    Logger.LogDebug("Using both user-defined Name-to-IP mappings and DNS result for " + machineName);

                    Common.ShowToolTip(UiLanguage.Format("Using both user-defined Name-to-IP mappings and DNS result for {0}", machineName), 3000, ToolTipIcon.Info, false);

                    FilterSubnets(validatedAddresses, machineName);
                    useName2IP = validatedAddresses.Count > 0;

                    foreach (IPAddress vip in validatedAddresses)
                    {
                        StartNewTcpClientThread(machineName, vip, recovering);
                    }

                    validatedAddresses.Clear();
                }

                try
                {
                    host = Dns.GetHostEntry(machineName);
                }
                catch (SocketException e)
                {
                    host = null;

                    UpdateTcpSockets(dummyTcp, SocketStatus.Timeout);

                    // Report once after checking the mapping fallback below.
                    Logger.Log($"{nameof(StartNewTcpClient)}.{nameof(Dns.GetHostEntry)}: {e.Message}");
                }

                UpdateTcpSockets(dummyTcp, SocketStatus.NA);

                if (!MachineStuff.InMachineMatrix(machineName))
                {
                    // While Resolving from name to IP, user may have changed the machine name and clicked on Apply.
                    return;
                }

                if (host != null)
                {
                    string ipLog = string.Empty;

                    foreach (IPAddress ip in host.AddressList)
                    {
                        ipLog += "<" + ip.ToString() + ">";

                        if ((ip.AddressFamily == AddressFamily.InterNetwork || ip.AddressFamily == AddressFamily.InterNetworkV6) && seen.Add(ip))
                        {
                            validAddresses.Add(ip);
                        }
                    }

                    Logger.LogDebug(machineName + ipLog);
                }

                if (validAddresses.Count > 0)
                {
                    if (!Setting.Values.ReverseLookup)
                    {
                        validatedAddresses = validAddresses;
                        ClearBadIPs();
                    }
                    else
                    {
                        foreach (IPAddress ip in validAddresses)
                        {
                            if (IsBadIP(machineName, ip, Environment.TickCount64))
                            {
                                Logger.Log($"Skip bad IP address: {ip}");
                                continue;
                            }

                            try
                            {
                                // Reverse lookup to validate the IP Address.
                                string hn = Dns.GetHostEntry(ip).HostName;

                                if (hn.StartsWith(machineName, StringComparison.CurrentCultureIgnoreCase) || hn.Equals(ip.ToString(), StringComparison.OrdinalIgnoreCase))
                                {
                                    validatedAddresses.Add(ip);
                                }
                                else
                                {
                                    Logger.Log($"DNS information of machine not matched: {machineName} => {ip} => {hn}.");
                                    AddBadIP(machineName, ip, Environment.TickCount64);
                                }
                            }
                            catch (SocketException se)
                            {
                                Logger.Log($"{nameof(StartNewTcpClient)}: DNS information of machine not matched: {machineName} => {ip} => {se.Message}.");
                                AddBadIP(machineName, ip, Environment.TickCount64);
                            }
                            catch (ArgumentException ae)
                            {
                                Logger.Log($"{nameof(StartNewTcpClient)}: DNS information of machine not matched: {machineName} => {ip} => {ae.Message}.");
                                AddBadIP(machineName, ip, Environment.TickCount64);
                            }
                        }
                    }
                }

                if (validatedAddresses.Count > 0)
                {
                    FilterSubnets(validatedAddresses, machineName);
                    if (!useName2IP && validatedAddresses.Count == 0)
                        Hub.ReportFailure(machineName, "No address on the allowed subnet");

                    foreach (IPAddress ip in validatedAddresses)
                    {
                        StartNewTcpClientThread(machineName, ip, recovering);
                    }
                }
                else
                {
                    Logger.Log("Cannot resolve IPv4 Addresses of machine: " + machineName);

                    if (!useName2IP && Hub.ReportFailure(machineName, "Cannot resolve address"))
                    {
                        Common.ShowToolTip(UiLanguage.Format("Cannot resolve IP Address of the remote machine: {0}.\r\nPlease fix your DNS or use the Mapping option in the Settings form.", machineName), 10000, ToolTipIcon.Warning, Setting.Values.ShowClipNetStatus);
                    }
                }
            }

            Thread t = new(
                ClientThread, "StartNewTcpClient." + machineName);

            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        internal static bool OnPrefix(IPAddress remote, IPAddress local, int bits)
        {
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            if (remote.AddressFamily != local.AddressFamily || bits <= 0) return false;
            if (remote.IsIPv6LinkLocal && remote.ScopeId != 0 && remote.ScopeId != local.ScopeId) return false;
            var a = remote.GetAddressBytes();
            var b = local.GetAddressBytes();
            if (bits > a.Length * 8 || !a.AsSpan(0, bits / 8).SequenceEqual(b.AsSpan(0, bits / 8))) return false;
            int partial = bits % 8;
            return partial == 0 || ((a[bits / 8] ^ b[bits / 8]) >> (8 - partial)) == 0;
        }

        private static void FilterSubnets(List<IPAddress> addresses, string machineName)
        {
            if (!Setting.Values.SameSubNetOnly) return;
            try
            {
                var prefixes = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback && n.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                    .Select(u => (u.Address, u.PrefixLength)).ToArray();
                addresses.RemoveAll(remote => !prefixes.Any(p => OnPrefix(remote, p.Address, p.PrefixLength)));
                if (addresses.Count == 0) Logger.Log($"No on-link addresses found for {machineName}.");
            }
            catch (Exception error) when (error is NetworkInformationException or NotSupportedException or SocketException)
            {
                addresses.Clear();
                Logger.Log(error);
            }
        }

        private void StartNewTcpClientThread(string machineName, IPAddress ip, bool recovering)
        {
            void NewTcpClient()
            {
                // SuppressFlow fixes an issue on service mode, where the helper process can't get enough permissions to be started again.
                // More details can be found on: https://github.com/microsoft/PowerToys/pull/36892
                using var asyncFlowControl = ExecutionContext.SuppressFlow();

                TcpClient tcpClient = null;

                try
                {
                    if (recovering && !StillMissing(machineName)) return;
                    tcpClient = new TcpClient(AddressFamily.InterNetworkV6);
                    tcpClient.Client.DualMode = true;

                    if (Common.IsConnectedByAClientSocketTo(machineName))
                    {
                        Logger.LogDebug(machineName + " is already connected by another client socket.");
                        return;
                    }

                    if (Common.IsConnectingByAClientSocketTo(machineName, ip))
                    {
                        Logger.LogDebug($"{machineName}:{ip} is already being connected by another client socket.");
                        return;
                    }

                    TcpSk tcp = AddTcpSocket(true, tcpClient.Client, SocketStatus.Connecting, machineName, ip);

                    // Update the other server socket's machine name based on this corresponding client socket.
                    UpdateTcpSockets(tcp, SocketStatus.Connecting);

                    Logger.LogDebug(string.Format(CultureInfo.CurrentCulture, "=====> Connecting to: {0}:{1}", machineName, ip.ToString()));

                    long connectTimeout = Environment.TickCount64 + CONNECT_TIMEOUT / 2;
                    int retryMs = 180;
                    long timeoutLeft;

                    do
                    {
                        if (recovering && !StillMissing(machineName))
                        {
                            UpdateTcpSockets(tcp, SocketStatus.NA);
                            return;
                        }
                        try
                        {
                            tcpClient.Connect(ip, TcpPort + 1);
                        }
                        catch (ObjectDisposedException)
                        {
                            // When user reconnects.
                            Logger.LogDebug($"tcpClient.Connect: The socket has already been disposed: {machineName}:{ip}");
                            return;
                        }
                        catch (SocketException e)
                        {
                            timeoutLeft = connectTimeout - Environment.TickCount64;

                            if (timeoutLeft > 0)
                            {
                                Logger.LogDebug($"tcpClient.Connect: {timeoutLeft}: {e.Message}");
                                Thread.Sleep(Math.Min((int)timeoutLeft, retryMs + Random.Shared.Next(100)));
                                retryMs = Math.Min(2400, retryMs * 2);
                                continue;
                            }
                            else
                            {
                                Logger.Log($"tcpClient.Connect: Unable to connect after a timeout: {machineName}:{ip} : {e.Message}");

                                string message = UiLanguage.Format("Connection timed out: {0}:{1}", machineName, ip);

                                if (Hub.ReportFailure(machineName, "Connection timed out"))
                                    Common.ShowToolTip(message, 5000, ToolTipIcon.Warning, Setting.Values.ShowClipNetStatus);

                                UpdateTcpSockets(tcp, SocketStatus.Timeout);
                                return;
                            }
                        }

                        break;
                    }
                    while (true);

                    Logger.LogDebug($"=====> Connected: {tcpClient.Client.LocalEndPoint} => {machineName}: {ip}");

                    // A reverse connection may have authenticated while Connect blocked.
                    if (recovering && !StillMissing(machineName))
                    {
                        UpdateTcpSockets(tcp, SocketStatus.NA);
                        return;
                    }
                    MainTCPRoutine(tcp, machineName, true);
                }
                catch (ObjectDisposedException e)
                {
                    Logger.Log($"{nameof(StartNewTcpClientThread)}: The socket could have been closed/disposed due to machine switch: {e.Message}");
                }
                catch (SocketException e)
                {
                    // DHCP error, etc.
                    string localIP = tcpClient?.Client?.LocalEndPoint?.ToString();

                    if (localIP != null && (localIP.StartsWith("169.254", StringComparison.InvariantCulture) || localIP.ToString().StartsWith("0.0", StringComparison.InvariantCulture)))
                    {
                        if (Hub.ReportFailure(machineName, "Limited network connectivity"))
                            Common.ShowToolTip(UiLanguage.Format("Error: The machine has limited connectivity on [{0}].", localIP), 5000, ToolTipIcon.Warning, Setting.Values.ShowClipNetStatus);
                    }
                    else
                    {
                        Hub.ReportFailure(machineName, "Connection failed");
                        Logger.TelemetryLogTrace($"{nameof(StartNewTcpClientThread)}: Error: {e.Message} on the IP Address: {localIP}", SeverityLevel.Error);
                    }
                }
                catch (Exception e)
                {
                    Logger.Log(e);
                }
                finally { tcpClient?.Dispose(); }
            }

            Thread t = new(NewTcpClient, "TCP Client Thread " + machineName + " " + ip.ToString());

            t.SetApartmentState(ApartmentState.STA);
            t.Start();
        }

        private void FlagReopenSocketIfNeeded(Exception e)
        {
            /* SCENARIO: MachineA has MM blocked by firewall but MachineA can connect to MachineB so the tool would work normally (MM is not blocked by firewall in MachineB).
            * 1. a connection from A to B is working. Mouse/Keyboard is connected to A.
            * 2. User moves Mouse to B and lock B by Ctrl+Alt+L.
            * 3. B closes all sockets before switches to logon desktop. The client socket in A gets reset by B (the only connection between A and B).
            * 4. B is now on the logon desktop and tries to connect to A, connection fails since it is block by firewall in A.
            * 5. When the client socket gets reset in A, it should retry to connect to B => this is the fix implemented by few lines of code below.
            * */

            // WSAECONNRESET
            if (e is ExpectedSocketException se && se.ShouldReconnect)
            {
                InitAndCleanup.PleaseReopenSocket = InitAndCleanup.REOPEN_WHEN_WSAECONNRESET;
                Logger.Log($"MainTCPRoutine: {nameof(FlagReopenSocketIfNeeded)}");
            }
        }

        private long lastRemoteMachineID;

        // Unauthenticated phase bounds: a peer that never completes the
        // handshake must not pin this thread/socket indefinitely. Each
        // receive waits at most HandshakeReceiveTimeoutMs and the whole
        // handshake must finish within HandshakeDeadline; both are lifted
        // once the peer is trusted (an authenticated idle connection may
        // legitimately stay silent between heartbeats/sleep).
        internal const int HandshakeReceiveTimeoutMs = 15_000;
        internal const long HandshakeDeadlineMilliseconds = 30_000;

        /// <summary>
        /// Receive timeout for the next handshake frame: the idle bound,
        /// shortened to whatever is left of the absolute deadline. Zero or
        /// negative means the deadline is already exhausted.
        /// </summary>
        internal static int HandshakeReceiveTimeoutMilliseconds(
            long deadlineTick, long nowTick) =>
            (int)Math.Min(
                HandshakeReceiveTimeoutMs,
                SocketDeadlineWatchdog.RemainingMilliseconds(deadlineTick, nowTick));

        private void MainTCPRoutine(
            TcpSk tcp, string machineName, bool isClient,
            IDisposable unauthenticatedLease = null)
        {
            // Released early on authentication; the using also covers every
            // early return/exception path (lease disposal is idempotent).
            using IDisposable leaseGuard = unauthenticatedLease;
            // Monotonic absolute deadline: wall-clock jumps must not extend
            // or shorten the unauthenticated window.
            long handshakeDeadlineTick =
                Environment.TickCount64 + HandshakeDeadlineMilliseconds;
            int packageCount = 0;
            int trusted = 0;
            DATA d;
            string remoteMachine = string.Empty;
            string strIP = string.Empty;
            ID remoteID = ID.NONE;

            byte[] buf = RandomNumberGenerator.GetBytes(Package.PACKAGE_SIZE_EX);
            d = new DATA(buf);

            TcpSk currentTcp = tcp;
            Socket currentSocket = currentTcp.BackingSocket;

            if (currentSocket == null)
            {
                Logger.LogDebug($"{nameof(MainTCPRoutine)}: The socket could have been closed/disposed by other threads.");
                return;
            }

            // Capture the endpoint once, while the socket is alive: failure
            // recording must not depend on RemoteEndPoint still being
            // readable after the socket is closed.
            string remoteEndPoint;
            try
            {
                remoteEndPoint = currentSocket.RemoteEndPoint?.ToString() ?? string.Empty;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException
                or InvalidOperationException)
            {
                remoteEndPoint = string.Empty;
            }

            // Absolute handshake deadline, enforced even against a peer
            // trickling one byte per receive-timeout window: the watchdog
            // closes the socket at the deadline unless it authenticated.
            using SocketDeadlineWatchdog handshakeWatchdog = SocketDeadlineWatchdog.Arm(
                currentSocket,
                handshakeDeadlineTick,
                () => Volatile.Read(ref trusted) == 0);

            try
            {
                currentSocket.SendBufferSize = 8192;
                currentSocket.ReceiveBufferSize = Package.PACKAGE_SIZE * 10000;
                currentSocket.NoDelay = true; // This is very interesting to know:(
                currentSocket.SendTimeout = 500;
                currentSocket.ReceiveTimeout = HandshakeReceiveTimeoutMs;
                currentSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                try
                {
                    currentSocket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 3);
                    currentSocket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
                    currentSocket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
                }
                catch (SocketException) { /* Basic keepalive on older Windows versions. */ }
                d.MachineName = Common.MachineName;

                d.Type = PackageType.Handshake;

                for (int i = 0; i < 10; i++)
                {
                    _ = TcpSend(currentTcp, d);
                }

                d.Machine1 = ~d.Machine1;
                d.Machine2 = ~d.Machine2;
                d.Machine3 = ~d.Machine3;
                d.Machine4 = ~d.Machine4;

                UpdateTcpSockets(currentTcp, SocketStatus.Handshaking);

                strIP = Common.GetRemoteStringIP(currentSocket, true);
                // No reverse DNS here: it would pin the unauthenticated
                // gate slot on a slow resolver. The IP identifies the peer
                // until the handshake claims a machine name.
                remoteMachine = string.IsNullOrEmpty(machineName) ? strIP : machineName;

                Logger.LogDebug($"MainTCPRoutine: Remote machineName/IP = {remoteMachine}/{strIP}");
            }
            catch (ObjectDisposedException e)
            {
                InitAndCleanup.PleaseReopenSocket = InitAndCleanup.REOPEN_WHEN_WSAECONNRESET;
                UpdateTcpSockets(currentTcp, SocketStatus.ForceClosed);
                currentSocket.Close();
                Logger.Log($"{nameof(MainTCPRoutine)}: The socket could have been closed/disposed by other threads: {e.Message}");
            }
            catch (Exception e)
            {
                UpdateTcpSockets(currentTcp, SocketStatus.ForceClosed);
                FlagReopenSocketIfNeeded(e);
                currentSocket.Close();
                Logger.Log(e);
            }

            int errCount = 0;

            while (true)
            {
                try
                {
                    if (packageCount >= 0)
                    {
                        int receiveTimeout = HandshakeReceiveTimeoutMilliseconds(
                            handshakeDeadlineTick, Environment.TickCount64);
                        if (receiveTimeout <= 0)
                        {
                            Logger.Log($"Handshake with {remoteMachine}/{strIP} did not "
                                + "complete in time; closing the unauthenticated connection.");
                            _ = RecordUnauthenticatedFailure(
                                remoteEndPoint, UnauthenticatedFailureKind.Timeout,
                                isClient: isClient);
                            UpdateTcpSockets(currentTcp, SocketStatus.Timeout);
                            currentSocket.Close();
                            break;
                        }

                        // Shrink the idle timeout to the remaining budget so
                        // a frame started near the deadline cannot block a
                        // full idle window past it (the watchdog covers
                        // trickling inside the frame itself).
                        try { currentSocket.ReceiveTimeout = receiveTimeout; }
                        catch (Exception e) when (e is SocketException
                            or ObjectDisposedException) { /* Closed below by the read. */ }
                    }

                    DATA package = TcpReceiveData(currentTcp, out int receivedCount);
                    remoteID = package.Src;

                    if (package.Type == PackageType.Error)
                    {
                        errCount++;

                        string log = $"{nameof(MainTCPRoutine)}.TcpReceive error, invalid package from {remoteMachine}: {receivedCount}";
                        Logger.Log(log);

                        if (receivedCount > 0 && Hub.ReportFailure(remoteMachine, "Invalid data. Check the security key."))
                        {
                            Common.ShowToolTip(UiLanguage.Format("Invalid package from {0}. Ensure the security keys are the same in both machines.", remoteMachine), 5000, ToolTipIcon.Warning, false);
                        }

                        if (errCount > 5)
                        {
                            _ = RecordUnauthenticatedFailure(
                                remoteEndPoint, UnauthenticatedFailureKind.Error,
                                authenticated: packageCount < 0,
                                isClient: isClient,
                                receivedAnyBytes: receivedCount > 0);
                            Common.MMSleep(1);

                            UpdateTcpSockets(currentTcp, SocketStatus.Error);
                            currentSocket.Close();

                            /*
                             * Sometimes when the peer machine closes the connection, we do not actually get an exception.
                             * Socket status is still connected and a read on the socket stream returns 0 byte.
                             * In this case, we should give ONE try to reconnect.
                             */

                            // Authenticated links schedule their own targeted retry in Detach.
                            if (currentTcp.Link == null && InitAndCleanup.ReopenSocketDueToReadError)
                            {
                                InitAndCleanup.PleaseReopenSocket = InitAndCleanup.REOPEN_WHEN_WSAECONNRESET;
                                InitAndCleanup.ReopenSocketDueToReadError = false;
                            }

                            break;
                        }
                    }
                    else
                    {
                        errCount = 0;
                    }

                    if (package.Type == PackageType.Handshake)
                    {
                        // Common.Log("Got a Handshake signal!");
                        package.Type = PackageType.HandshakeAck;
                        package.Src = ID.NONE;
                        package.MachineName = Common.MachineName;

                        package.Machine1 = ~package.Machine1;
                        package.Machine2 = ~package.Machine2;
                        package.Machine3 = ~package.Machine3;
                        package.Machine4 = ~package.Machine4;

                        _ = TcpSend(currentTcp, package);
                    }
                    else
                    {
                        if (packageCount >= 0)
                        {
                            if (++packageCount >= 10)
                            {
                                // Common.ShowToolTip("Invalid Security Key from " + remoteMachine, 5000);
                                Logger.Log("More than 10 invalid packages received!");

                                package.Type = PackageType.Invalid;

                                for (int i = 0; i < 10; i++)
                                {
                                    _ = TcpSend(currentTcp, package);
                                }

                                Common.MMSleep(2);

                                _ = RecordUnauthenticatedFailure(
                                    remoteEndPoint, UnauthenticatedFailureKind.InvalidKey,
                                    isClient: isClient);
                                UpdateTcpSockets(currentTcp, SocketStatus.InvalidKey);
                                currentSocket.Close();
                                break;
                            }
                            else if (package.Type == PackageType.HandshakeAck)
                            {
                                if (package.Machine1 == d.Machine1 && package.Machine2 == d.Machine2 &&
                                   package.Machine3 == d.Machine3 && package.Machine4 == d.Machine4)
                                {
                                    string claimedMachineName = package.MachineName;

                                    if (!remoteMachine.Equals(claimedMachineName, StringComparison.Ordinal))
                                    {
                                        Logger.LogDebug($"DNS.RemoteMachineName({remoteMachine}) <> Claimed.MachineName({claimedMachineName}), using the claimed machine name.");
                                        remoteMachine = claimedMachineName;
                                        currentTcp.MachineName = remoteMachine;
                                    }

                                    // Double check to avoid a redundant client socket.
                                    if (isClient && Common.IsConnectedByAClientSocketTo(remoteMachine))
                                    {
                                        Logger.LogDebug("=====> Duplicate connected client socket for: " + remoteMachine + ":" + strIP + " is being removed.");
                                        UpdateTcpSockets(currentTcp, SocketStatus.ForceClosed);
                                        currentSocket.Close();
                                        return;
                                    }

                                    if (remoteMachine.Equals(Common.MachineName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        Logger.LogDebug("Connected to/from local socket: " + strIP + (isClient ? "-Client" : "-Server"));
                                        UpdateTcpSockets(currentTcp, SocketStatus.NA);
                                        Common.MMSleep(1);
                                        currentSocket.Close();
                                        return;
                                    }

                                    packageCount = -1; // Trusted
                                    Volatile.Write(ref trusted, 1);
                                    handshakeWatchdog.Disarm();
                                    // Authenticated: lift the unauthenticated
                                    // bounds and free the concurrency slot.
                                    try { currentSocket.ReceiveTimeout = 0; }
                                    catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
                                    unauthenticatedLease?.Dispose();
                                    FailedAttemptTracker.Clear(remoteEndPoint);
                                    InvalidKeyFound = false;
                                    currentTcp.MachineId = (uint)remoteID;
                                    currentTcp.Status = SocketStatus.Connected;
                                    UpdateTcpSockets(currentTcp, SocketStatus.Connected);
                                    Hub.Attach(this, currentTcp);
                                    Logger.LogDebug("))))))))))))))) Machine got trusted: " + remoteMachine + ":" + strIP + ", Is client: " + isClient);

                                    if (Math.Abs(Common.GetTick() - Common.LastReconnectByHotKeyTime) < 5000)
                                    {
                                        Common.ShowToolTip(UiLanguage.Format("Connected to {0}", remoteMachine), 1000, ToolTipIcon.Info, Setting.Values.ShowClipNetStatus);
                                    }

                                    Common.SendHeartBeat(initial: true);

                                    if (MachineStuff.MachinePool.TryFindMachineByName(remoteMachine, out MachineInf machineInfo))
                                    {
                                        Logger.LogDebug("Machine updated: " + remoteMachine + "/" + remoteID.ToString());

                                        if (machineInfo.Name.Equals(MachineStuff.DesMachineName, StringComparison.OrdinalIgnoreCase))
                                        {
                                            Logger.LogDebug("Des ID updated: " + Common.DesMachineID.ToString() +
                                                "/" + remoteID.ToString());
                                            MachineStuff.NewDesMachineID = Common.DesMachineID = remoteID;
                                        }

                                        _ = MachineStuff.MachinePool.TryUpdateMachineID(remoteMachine, remoteID, true);
                                        MachineStuff.UpdateMachinePoolStringSetting();
                                    }
                                    else
                                    {
                                        Logger.LogDebug("New machine connected: {0}.", remoteMachine);

                                        if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
                                        {
                                            Common.ShowToolTip(UiLanguage.Format("Connected to new machine {0}", remoteMachine), 1000, ToolTipIcon.Info, Setting.Values.ShowClipNetStatus);
                                        }
                                    }

                                    if (!isClient)
                                    {
                                        MachineStuff.UpdateClientSockets("MainTCPRoutine");
                                    }
                                }
                                else
                                {
                                    Logger.LogDebug("Invalid ACK from " + remoteMachine);
                                    UpdateTcpSockets(currentTcp, SocketStatus.InvalidKey);

                                    // Counted toward rate limiting like every
                                    // other unauthenticated failure. Crossing
                                    // the limit never pops a dialog and never
                                    // quits (see UnauthenticatedFailurePolicy):
                                    // new attempts are simply refused for the
                                    // cooldown, on every instance.
                                    _ = RecordUnauthenticatedFailure(
                                        remoteEndPoint, UnauthenticatedFailureKind.InvalidKey,
                                        isClient: isClient);

                                    currentSocket.Close();
                                    break;
                                }
                            }
                            else if (package.Type == PackageType.Mouse)
                            {
                                if (packageCount > 5)
                                {
                                    packageCount--;
                                }
                            }
                            else if (package.Type is PackageType.Heartbeat or PackageType.Heartbeat_ex)
                            {
                                if (packageCount > 5)
                                {
                                    packageCount--;
                                }
                            }
                            else
                            {
                                // Unexpected type during the handshake. Do
                                // not latch the InvalidKey status here: the
                                // package counter closes and records the
                                // connection at the limit above, and latching
                                // InvalidKeyFound on one stray package would
                                // block legitimate reconnects.
                                Logger.Log(string.Format(
                                    CultureInfo.CurrentCulture,
                                    "Unexpected package, size = {0}, type = {1}",
                                    receivedCount,
                                    package.Type));
                            }
                        }
                        else if (receivedCount > 0)
                        {
                            // Add some log when remote machine switches.
                            if (lastRemoteMachineID != (long)remoteID)
                            {
                                _ = Interlocked.Exchange(ref lastRemoteMachineID, (long)remoteID);
                                Logger.LogDebug($"MainTCPRoutine: Remote machine = {strIP}/{lastRemoteMachineID}");
                            }

                            if (package.Type == PackageType.HandshakeAck)
                            {
                                Logger.LogDebug("Skipping the rest of the Handshake packages.");
                            }
                            else
                            {
                                Receiver.ProcessPackage(package, currentTcp);
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    // An unauthenticated connection that dies mid-handshake
                    // (receive timeout, reset, watchdog deadline) counts
                    // toward rate limiting; otherwise a scanner/trickler
                    // could hold gate slots forever without ever recording
                    // a failure. Skip when this socket instance was already
                    // replaced (our own reopen closed it, not the peer).
                    if (packageCount >= 0 && ReferenceEquals(Common.Sk, this))
                    {
                        _ = RecordUnauthenticatedFailure(
                            remoteEndPoint,
                            UnauthenticatedFailureKind.ConnectionFailed,
                            isClient: isClient);
                    }

                    UpdateTcpSockets(currentTcp, SocketStatus.Error);
                    if (currentTcp.Link == null) FlagReopenSocketIfNeeded(e);
                    currentSocket.Close();
                    Logger.Log(e);
                    break;
                }
            }

            currentTcp.Link?.Stop();
            // A healthy standby may already be serving this peer.
            if (remoteID != ID.NONE && !Hub.Connected(remoteID) && ReferenceEquals(Common.Sk, this))
            {
                _ = MachineStuff.RemoveDeadMachines(remoteID);
            }
        }

        private static void AcceptConnectionAndSendClipboardData(object param)
        {
            // SuppressFlow fixes an issue on service mode, where the helper process can't get enough permissions to be started again.
            // More details can be found on: https://github.com/microsoft/PowerToys/pull/36892
            using var asyncFlowControl = ExecutionContext.SuppressFlow();

            TcpListener server = param as TcpListener;
            int consecutiveFailures = 0;
            while (true)
            {
                Socket s;
                try
                {
                    Logger.LogDebug("SendClipboardData: Waiting for request...");
                    s = server.AcceptSocket();
                    consecutiveFailures = 0;
                }
                catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException)
                {
                    Logger.Log($"The clipboard socket could have been closed. {e.Message}");
                    return;
                }
                catch (SocketException e)
                {
                    consecutiveFailures++;
                    if (!AcceptLoopPolicy.ShouldRetry(e.SocketErrorCode, consecutiveFailures))
                    {
                        Logger.Log($"AcceptConnectionAndSendClipboardData.AcceptSocket: giving up after "
                            + $"{consecutiveFailures} consecutive failures ({e.SocketErrorCode}).");
                        Logger.Log(e);
                        return;
                    }

                    // Transient accept fault: back off and keep listening
                    // (previously any non-Interrupted error ended clipboard
                    // sharing for the session, and Interrupted spun).
                    if (AcceptLoopPolicy.ShouldLog(consecutiveFailures))
                    {
                        Logger.Log($"AcceptConnectionAndSendClipboardData.AcceptSocket: transient failure "
                            + $"{consecutiveFailures} ({e.SocketErrorCode}: {e.Message}); retrying.");
                    }

                    Thread.Sleep(AcceptLoopPolicy.RetryDelayMilliseconds(consecutiveFailures));
                    continue;
                }
                catch (Exception e)
                {
                    consecutiveFailures++;
                    if (consecutiveFailures > AcceptLoopPolicy.MaxConsecutiveUnknownFailures)
                    {
                        Logger.Log(e);
                        return;
                    }

                    if (AcceptLoopPolicy.ShouldLog(consecutiveFailures))
                    {
                        Logger.Log(e);
                    }

                    Thread.Sleep(AcceptLoopPolicy.RetryDelayMilliseconds(consecutiveFailures));
                    continue;
                }

                // Same unauthenticated admission as the message socket:
                // rate limit + shared concurrency gate, before spawning a
                // task. The clipboard handshake itself has an absolute
                // deadline (Clipboard.ShakeHand).
                if (!TryAdmitUnauthenticated(s, out IDisposable lease))
                {
                    try { s.Close(); } catch (Exception) { /* Already gone. */ }
                    continue;
                }

                try
                {
                    new Task(() =>
                    {
                        // SuppressFlow fixes an issue on service mode, where the helper process can't get enough permissions to be started again.
                        // More details can be found on: https://github.com/microsoft/PowerToys/pull/36892
                        using var asyncFlowControl = ExecutionContext.SuppressFlow();

                        System.Threading.Thread thread = Thread.CurrentThread;
                        thread.Name = $"{nameof(SendOrReceiveClipboardData)}.{thread.ManagedThreadId}";
                        Thread.UpdateThreads(thread);
                        SendOrReceiveClipboardData(s, lease);
                    }).Start();
                }
                catch (Exception e)
                {
                    lease.Dispose();
                    try { s.Close(); } catch (Exception) { /* Already gone. */ }
                    Logger.Log(e);
                }
            }
        }

        internal static void SendOrReceiveClipboardData(Socket s, IDisposable unauthenticatedLease = null)
        {
            // Released once ShakeHand authenticates the peer (a long file
            // transfer must not occupy an unauthenticated slot); the using
            // covers the failure paths. Disposal is idempotent.
            using IDisposable leaseGuard = unauthenticatedLease;
            string acceptedEndPoint = string.Empty;
            bool handShaken = false;
            try
            {
                string remoteEndPoint = s.RemoteEndPoint.ToString();
                acceptedEndPoint = remoteEndPoint;
                Logger.LogDebug("SendClipboardData: Request accepted: " + s.LocalEndPoint.ToString() + "/" + remoteEndPoint);

                bool clientPushData = true;
                ClipboardPostAction postAction = ClipboardPostAction.Other;
                handShaken = Clipboard.ShakeHand(
                    ref remoteEndPoint, s, out Stream enStream, out Stream deStream,
                    ref clientPushData, ref postAction,
                    out bool noTrustedMainConnection);

                if (!handShaken)
                {
                    // Clipboard handshake failures count toward the same
                    // rate limit as message-socket failures; otherwise the
                    // clipboard port is an uncounted guessing oracle. The
                    // exception is a header that decrypted with the shared
                    // key but arrived while no trusted main connection to
                    // that machine is active: counting it locked out a
                    // legitimate peer whose main socket was reconnecting.
                    _ = RecordUnauthenticatedFailure(
                        acceptedEndPoint,
                        noTrustedMainConnection
                            ? UnauthenticatedFailureKind.ClipboardNoTrustedMainConnection
                            : UnauthenticatedFailureKind.ClipboardHandshake);
                    s.Close();
                    return;
                }

                else
                {
                    unauthenticatedLease?.Dispose();
                    FailedAttemptTracker.Clear(acceptedEndPoint);
                    Logger.LogDebug($"{nameof(SendOrReceiveClipboardData)}: Clipboard connection accepted: " + remoteEndPoint);
                    Common.SetToggleIcon(new int[Common.TOGGLE_ICONS_SIZE] { Common.ICON_SMALL_CLIPBOARD, -1, -1, -1 });
                }

                if (clientPushData && postAction == ClipboardPostAction.DurableFiles)
                {
                    DurableTransfers.Serve(remoteEndPoint, s, enStream, deStream);
                }
                else if (clientPushData && postAction == ClipboardPostAction.QueuedFiles)
                {
                    QueuedFileTransfer.Receive(s, enStream, deStream, remoteEndPoint);
                }
                else if (clientPushData)
                {
                    Clipboard.ReceiveAndProcessClipboardData(remoteEndPoint, s, deStream, postAction);
                }
                else
                {
                    SendClipboardData(s, enStream, remoteEndPoint, postAction);
                }
            }
            catch (Exception e)
            {
                if (!handShaken)
                {
                    _ = RecordUnauthenticatedFailure(
                        acceptedEndPoint, UnauthenticatedFailureKind.ClipboardHandshake);
                }

                Logger.Log(e);
            }
            finally { s.Close(); }
        }

        internal static void SendClipboardData(Socket s, Stream ecStream, string peer, ClipboardPostAction action)
        {
            if (!Setting.Values.ShareClipboard || (Common.RunWithNoAdminRight && Setting.Values.OneWayClipboardMode))
            {
                s?.Close();
                return;
            }

            const int CLOSE_TIMEOUT = 10;
            // A clipboard pull can arrive during a drag. It must never read the drag source.
            if (action is ClipboardPostAction.Desktop or ClipboardPostAction.Mspaint)
            {
                string fileName = Clipboard.LastDragDropFile;
                if (fileName == null || !Setting.Values.TransferFile) { s.Close(); return; }
                try { _ = SendFile(s, ecStream, fileName, peer); }
                finally { s.Close(); }
            }
            else if (action == ClipboardPostAction.Other && Clipboard.Published is { } copy)
            {
                try
                {
                    ecStream.Write(new TransferHeader(copy.Bytes.Length, copy.Image ? "image" : "text").Encode());
                    _ = SendData(s, ecStream, copy.Bytes);
                }
                catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException)
                {
                    Logger.Log("Clipboard connection closed: " + error.Message);
                }
                finally { s.Close(CLOSE_TIMEOUT); }
            }
            else
            {
                Logger.Log("No data available in clipboard or LastDragDropFile!");
                s.Close();
            }
        }

        private static bool SendFileEx(Socket s, Stream ecStream, string fileName, string peer)
        {
            FileTransferSession transfer = null;
            try
            {
                using var source = new FileStream(fileName, FileMode.Open, FileAccess.Read, FileShare.Read,
                    FileTransferEngine.ChunkSize, FileOptions.SequentialScan);
                transfer = new FileTransferSession(fileName, source.Length, sending: true, s) { Peer = peer };
                FileTransferForm.ShowTransfer(transfer);
                s.SendTimeout = 30000;
                s.SendBufferSize = FileTransferEngine.ChunkSize;
                byte[] header = TransferHeader.EncodeFile(source.Length, fileName);
                ecStream.Write(header, 0, header.Length);
                long reported = 0;
                FileTransferEngine.CopyExactly(source, ecStream, source.Length, transfer.Token, total =>
                    {
                        LinkMetrics.Transfer((int)(total - reported));
                        reported = total;
                        transfer.Report(total);
                    },
                    (bytes, token) =>
                    {
                        if (!Setting.Values.ShareClipboard || !Setting.Values.TransferFile)
                            throw new OperationCanceledException("File sharing was turned off.");
                        TransferPacing.WaitForBudget(peer, bytes, token);
                    });
                // Preserve MWB's framing, using a 64-bit file length rather than an overflowing int.
                FileTransferEngine.WritePadding(ecStream, source.Length);
                transfer.Complete();
                return true;
            }
            catch (Exception error)
            {
                transfer?.Fail(error);
                Logger.Log(error);
                if (transfer == null) TransferCenter.ReportFailure("Could not send file: " + error.Message);
                return false;
            }
            finally
            {
                transfer?.Dispose();
                s.Close();
            }
        }

        private static bool SendFile(Socket s, Stream ecStream, string fileName, string peer)
        {
            bool r = false;

            if (Common.RunOnLogonDesktop || Common.RunOnScrSaverDesktop)
            {
                if (fileName.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\" + Common.BinaryName + @"\ScreenCaptures\", StringComparison.CurrentCultureIgnoreCase))
                {
                    r = SendFileEx(s, ecStream, fileName, peer);
                }
            }
            else
            {
                _ = Launch.ImpersonateLoggedOnUserAndDoSomething(() => { r = SendFileEx(s, ecStream, fileName, peer); });
            }

            return r;
        }

        private static bool SendData(Socket s, Stream ecStream, byte[] data)
        {
            bool r = false;

            try
            {
                using MemoryStream f = new(data);
                byte[] buf = new byte[Common.NETWORK_STREAM_BUF_SIZE];
                int rv, sentCount = 0;

                do
                {
                    if ((rv = f.Read(buf, 0, Common.NETWORK_STREAM_BUF_SIZE)) > 0)
                    {
                        ecStream.Write(buf, 0, rv);
                        sentCount += rv;
                    }
                }
                while (rv > 0);

                FileTransferEngine.WritePadding(ecStream, sentCount);
                Logger.LogDebug("Data sent: " + data.Length.ToString(CultureInfo.InvariantCulture));
                r = true;
            }
            catch (Exception e)
            {
                if (e is IOException)
                {
                    string log = $"{nameof(SendData)}: Exception accessing the socket: {e.InnerException?.GetType()}/{e.Message}. (This is expected when the remote machine closes the connection during desktop switch or reconnection.)";
                    Logger.Log(log);
                }
                else
                {
                    Logger.Log(e);
                }

                Common.ShowToolTip(e.Message, 1000, ToolTipIcon.Warning, Setting.Values.ShowClipNetStatus);
                ecStream.Close();
                s.Close();
            }

            return r;
        }

        private TcpSk AddTcpSocket(bool isClient, Socket s, SocketStatus status, string machineName)
        {
            Common.CloseAnUnusedSocket();
            TcpSk tcp = new(isClient, s, status, machineName);

            lock (TcpSocketsLock)
            {
#if ENABLE_LEGACY_DOS_PROTECTION
                PreventDoS(TcpSockets);
#endif
                TcpSockets.Add(tcp);
            }

            return tcp;
        }

        private TcpSk AddTcpSocket(bool isClient, Socket s, SocketStatus status, string machineName, IPAddress ip)
        {
            Common.CloseAnUnusedSocket();
            TcpSk tcp = new(isClient, s, status, machineName, ip);

            lock (TcpSocketsLock)
            {
#if ENABLE_LEGACY_DOS_PROTECTION
                PreventDoS(TcpSockets);
#endif
                TcpSockets.Add(tcp);
            }

            return tcp;
        }

        // InvalidKey sockets are kept briefly so the UI can show which
        // machine mismatched, but they must not accumulate without bound
        // under a flood of wrong-key connections: keep the newest few and
        // purge the rest in one batch on each update.
        internal const int MaxRetainedInvalidKeySockets = 4;

        internal static List<TcpSk> SelectInvalidKeySocketsToPurge(
            IReadOnlyList<TcpSk> sockets,
            TcpSk preserve = null,
            int keep = MaxRetainedInvalidKeySockets)
        {
            List<TcpSk> invalid = sockets
                .Where(t => t != null && t.Status == SocketStatus.InvalidKey
                    && !ReferenceEquals(t, preserve))
                .OrderBy(t => t.BirthTime)
                .ToList();
            int excess = invalid.Count - Math.Max(0, keep - (preserve?.Status == SocketStatus.InvalidKey ? 1 : 0));
            return excess > 0 ? invalid.Take(excess).ToList() : new List<TcpSk>();
        }

        private void UpdateTcpSockets(TcpSk tcp, SocketStatus status)
        {
            if (status == SocketStatus.InvalidKey)
            {
                InvalidKeyFound = true;
                Hub.ReportFailure(tcp.MachineName, ConnectionActivity.KeyMismatch);
            }

            InvalidKeyFoundOnClientSocket = tcp.IsClient && InvalidKeyFound;

            try
            {
                lock (TcpSocketsLock)
                {
                    if (TcpSockets != null)
                    {
                        if (status == SocketStatus.Connected && tcp.IsClient)
                        {
                            List<TcpSk> tobeRemovedSockets = TcpSockets;

                            if (tcp.MachineId == Setting.Values.MachineId)
                            {
                                tcp = null;
                                Setting.Values.MachineId = Encryption.Ran.Next();
                                InitAndCleanup.UpdateMachineTimeAndID();
                                InitAndCleanup.PleaseReopenSocket = InitAndCleanup.REOPEN_WHEN_HOTKEY;

                                Logger.TelemetryLogTrace("MachineID conflict.", SeverityLevel.Information);
                            }
                            else
                            {
                                // Keep the first connected one.
                                tobeRemovedSockets = TcpSockets.Where(item => item.IsClient && !ReferenceEquals(item, tcp) && item.MachineName.Equals(tcp.MachineName, StringComparison.OrdinalIgnoreCase)).ToList();
                            }

                            foreach (TcpSk t in tobeRemovedSockets)
                            {
                                t.Status = SocketStatus.ForceClosed;
                                Logger.LogDebug($"Closing duplicated socket {t.MachineName}: {t.Address}");
                            }
                        }

                        List<TcpSk> toBeRemoved = new();

                        foreach (TcpSk t in TcpSockets)
                        {
                            if (t.Status is SocketStatus.Error or
                                SocketStatus.ForceClosed or

                                // SocketStatus.InvalidKey or
                                SocketStatus.NA or
                                SocketStatus.Timeout or
                                SocketStatus.SendError)
                            {
                                try
                                {
                                    if (t.BackingSocket != null)
                                    {
                                        t.MachineName = "$*NotUsed*$";
                                        t.Status = t.Status >= 0 ? 0 : t.Status - 1; // If error closing, the socket will be closed again at SocketStuff.Close().
                                        t.BackingSocket.Close();
                                    }

                                    toBeRemoved.Add(t);
                                }
                                catch (SocketException e)
                                {
                                    string log = $"{nameof(UpdateTcpSockets)}: {e.GetType()}/{e.Message}. This is expected when the connection is closed by the remote host.";
                                    Logger.Log(log);
                                }
                                catch (ObjectDisposedException e)
                                {
                                    string log = $"{nameof(UpdateTcpSockets)}: {e.GetType()}/{e.Message}. This is expected when the socket is disposed by a machine switch for ex..";
                                    Logger.Log(log);
                                }
                            }
                        }

                        if (tcp != null)
                        {
                            tcp.Status = status;

                            if (status == SocketStatus.Connected)
                            {
                                // Update the socket's machine name based on its corresponding client/server socket.
                                foreach (TcpSk t in TcpSockets)
                                {
                                    if (t.MachineId == tcp.MachineId && t.IsClient != tcp.IsClient)
                                    {
                                        if ((string.IsNullOrEmpty(tcp.MachineName) || tcp.MachineName.Contains('.') || tcp.MachineName.Contains(':'))
                                            && !(string.IsNullOrEmpty(t.MachineName) || t.MachineName.Contains('.') || t.MachineName.Contains(':')))
                                        {
                                            tcp.MachineName = t.MachineName;
                                        }
                                        else if ((string.IsNullOrEmpty(t.MachineName) || t.MachineName.Contains('.') || t.MachineName.Contains(':'))
                                            && !(string.IsNullOrEmpty(tcp.MachineName) || tcp.MachineName.Contains('.') || tcp.MachineName.Contains(':')))
                                        {
                                            t.MachineName = tcp.MachineName;
                                        }
                                    }
                                }

                                if (string.IsNullOrEmpty(tcp.MachineName) || tcp.MachineName.Contains('.') || tcp.MachineName.Contains(':'))
                                {
                                    tcp.MachineName = MachineStuff.NameFromID((ID)tcp.MachineId);
                                }

                                if (string.IsNullOrEmpty(tcp.MachineName) || tcp.MachineName.Contains('.') || tcp.MachineName.Contains(':'))
                                {
                                    tcp.MachineName = Common.GetRemoteStringIP(tcp.BackingSocket);
                                }
                            }
                        }
                        else
                        {
                            Logger.Log("UpdateTcpSockets.Exception: Socket not found!");
                        }

                        // Batch-purge excess InvalidKey sockets (see
                        // SelectInvalidKeySocketsToPurge); the newest ones
                        // stay for the UI's mismatch indication.
                        foreach (TcpSk t in SelectInvalidKeySocketsToPurge(TcpSockets, tcp))
                        {
                            try
                            {
                                t.MachineName = "$*NotUsed*$";
                                t.Status = SocketStatus.NA;
                                t.BackingSocket?.Close();
                            }
                            catch (Exception e) when (e is SocketException
                                or ObjectDisposedException)
                            {
                                Logger.LogDebug($"Purging InvalidKey socket: {e.Message}");
                            }

                            if (!toBeRemoved.Contains(t))
                            {
                                toBeRemoved.Add(t);
                            }
                        }

                        foreach (TcpSk t in toBeRemoved)
                        {
                            _ = TcpSockets.Remove(t);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
        }

        private void PreventDoS(List<TcpSk> sockets)
        {
            if (sockets.Count > 100)
            {
                TcpSk tcp;

                try
                {
                    string msg = Application.ProductName + " has been terminated, too many connections.";

                    for (int i = 0; i < 10; i++)
                    {
                        tcp = sockets[i * 10];

                        if (tcp != null)
                        {
                            msg += $"\r\n{Common.MachineName}{(tcp.IsClient ? "=>" : "<=")}{tcp.MachineName}:{tcp.Status}";
                        }
                    }

                    if (Common.RunOnLogonDesktop || Common.RunOnScrSaverDesktop
                        || !Common.RunWithNoAdminRight)
                    {
                        // Service instance: no dialog on the sign-in desktop;
                        // quitting is enough, the monitor relaunches it.
                        Logger.Log(msg);
                        return; // finally below quits; the monitor relaunches.
                    }

                    _ = Launch.CreateLowIntegrityProcess(
#if PORTABLE_SINGLE_FILE
                        $"\"{Application.ExecutablePath}\"",
                        PortableApplication.ClipboardHelperArgument + " InternalError \"" + msg + "\"",
#else
                        $"\"{Path.GetDirectoryName(Application.ExecutablePath)}\\{Helper.HelperProcessName}.exe\"",
                        "InternalError" + " \"" + msg + "\"",
#endif
                        0,
                        false,
                        0,
                        (short)ProcessWindowStyle.Hidden);
                }
                finally
                {
                    Common.MainForm.Quit(true, false);
                }
            }
        }
    }
}
