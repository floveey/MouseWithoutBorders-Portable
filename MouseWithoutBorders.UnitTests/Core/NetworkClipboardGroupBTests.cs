// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;
using Clipboard = MouseWithoutBorders.Core.Clipboard;

namespace MouseWithoutBorders.UnitTests.Core;

// Group B (network/clipboard) hardening: failed-attempt rate limiting on
// every failure path, absolute trickle deadlines, inline-clipboard
// recursion guard, accept-loop recovery, async reverse DNS, and helper
// pipe heartbeat/supervision.
[TestClass]
[DoNotParallelize]
public sealed class NetworkClipboardGroupBTests
{
    // ---- 4. FailedAttempt rate limiting covers every failure path ----

    [TestMethod]
    public void EveryUnauthenticatedFailureKindIsRecorded()
    {
        foreach (UnauthenticatedFailureKind kind in
            Enum.GetValues<UnauthenticatedFailureKind>())
        {
            // The one inbound exception: a clipboard header that
            // decrypted with the shared key but arrived without a
            // trusted main connection proves the key, so it never
            // counts (see SelfReviewRegressionTests).
            bool expected =
                kind != UnauthenticatedFailureKind.ClipboardNoTrustedMainConnection;
            Assert.AreEqual(
                expected,
                UnauthenticatedFailurePolicy.ShouldRecord(
                    kind, authenticated: false, isClient: false, receivedAnyBytes: true),
                kind.ToString());
        }

        // Authenticated failures never count.
        foreach (UnauthenticatedFailureKind kind in
            Enum.GetValues<UnauthenticatedFailureKind>())
        {
            Assert.IsFalse(
                UnauthenticatedFailurePolicy.ShouldRecord(
                    kind, authenticated: true, isClient: false, receivedAnyBytes: true),
                kind.ToString());
        }

        // A clean close (error package, no bytes) is not a guess.
        Assert.IsFalse(UnauthenticatedFailurePolicy.ShouldRecord(
            UnauthenticatedFailureKind.Error,
            authenticated: false, isClient: false, receivedAnyBytes: false));

        // Outbound failures never count, wrong key included: counting
        // our own reconnect loop rate-limited the legitimate peer's
        // inbound attempts and kept refreshing its cooldown.
        Assert.IsFalse(UnauthenticatedFailurePolicy.ShouldRecord(
            UnauthenticatedFailureKind.Timeout,
            authenticated: false, isClient: true, receivedAnyBytes: true));
        Assert.IsFalse(UnauthenticatedFailurePolicy.ShouldRecord(
            UnauthenticatedFailureKind.ConnectionFailed,
            authenticated: false, isClient: true, receivedAnyBytes: true));
        Assert.IsFalse(UnauthenticatedFailurePolicy.ShouldRecord(
            UnauthenticatedFailureKind.InvalidKey,
            authenticated: false, isClient: true, receivedAnyBytes: true));
        Assert.IsTrue(UnauthenticatedFailurePolicy.ShouldRecord(
            UnauthenticatedFailureKind.ClipboardHandshake,
            authenticated: false, isClient: false, receivedAnyBytes: true));
    }

    [TestMethod]
    public void MixedFailurePathsAccumulateToRateLimit()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 10_000_000;
            string endpoint = "192.0.2.44:51000";
            // Message-bucket kinds only: ClipboardHandshake failures count in
            // their own bucket since 1.3.5 (desktop switching must not
            // double-count), covered by Review135GroupBTests.
            var kinds = new[]
            {
                UnauthenticatedFailureKind.InvalidKey,
                UnauthenticatedFailureKind.Timeout,
                UnauthenticatedFailureKind.Error,
                UnauthenticatedFailureKind.UnexpectedPackage,
                UnauthenticatedFailureKind.ConnectionFailed,
            };

            // Rotating source ports and failure kinds must not reset the count.
            int count = 0;
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold; i++)
            {
                count = SocketStuff.RecordUnauthenticatedFailure(
                    $"192.0.2.44:{51000 + i}", kinds[i % kinds.Length], nowTick: now);
            }

            Assert.AreEqual(FailedAttemptTracker.RateLimitThreshold, count);
            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(endpoint, now));

            // The 11th failure is log-only (no dialog, no quit) and logging
            // is throttled after that.
            Assert.AreEqual(
                FailedAttemptTracker.RateLimitThreshold + 1,
                SocketStuff.RecordUnauthenticatedFailure(
                    endpoint, UnauthenticatedFailureKind.InvalidKey, nowTick: now));
            Assert.IsTrue(UnauthenticatedFailurePolicy.ShouldLogConnectionLimit(11));
            Assert.IsFalse(UnauthenticatedFailurePolicy.ShouldLogConnectionLimit(12));
            Assert.IsFalse(UnauthenticatedFailurePolicy.ShouldLogConnectionLimit(49));
            Assert.IsTrue(UnauthenticatedFailurePolicy.ShouldLogConnectionLimit(50));

            // Monotonic cooldown: still limited just before it expires,
            // free just after, regardless of wall clock.
            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(
                endpoint, now + FailedAttemptTracker.RateLimitCooldownMilliseconds - 1));
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited(
                endpoint, now + FailedAttemptTracker.RateLimitCooldownMilliseconds + 1));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void InvalidKeySocketsArePurgedInBatchKeepingNewest()
    {
        var sockets = new List<TcpSk>();
        for (int i = 0; i < 10; i++)
        {
            sockets.Add(new TcpSk(false, null, SocketStatus.InvalidKey, "peer" + i)
            {
                BirthTime = 1000 + i,
            });
        }

        sockets.Add(new TcpSk(false, null, SocketStatus.Connected, "good")
        {
            BirthTime = 500,
        });

        List<TcpSk> purge = SocketStuff.SelectInvalidKeySocketsToPurge(sockets);
        Assert.AreEqual(10 - SocketStuff.MaxRetainedInvalidKeySockets, purge.Count);
        // Oldest go first; the connected socket is never selected.
        Assert.IsTrue(purge.All(t => t.Status == SocketStatus.InvalidKey));
        Assert.AreEqual(1000, purge[0].BirthTime);
        Assert.IsFalse(purge.Any(t => t.MachineName == "good"));

        // The socket being updated is preserved even if it is the oldest.
        TcpSk preserve = sockets[0];
        List<TcpSk> purgePreserving =
            SocketStuff.SelectInvalidKeySocketsToPurge(sockets, preserve);
        Assert.IsFalse(purgePreserving.Contains(preserve));
        Assert.AreEqual(10 - SocketStuff.MaxRetainedInvalidKeySockets, purgePreserving.Count);

        // At or under the cap nothing is purged.
        Assert.AreEqual(
            0,
            SocketStuff.SelectInvalidKeySocketsToPurge(
                sockets.Take(SocketStuff.MaxRetainedInvalidKeySockets).ToList()).Count);
    }

    // ---- 5. Absolute trickle deadlines ----

    [TestMethod]
    public void HandshakeTimeoutShrinksToRemainingBudget()
    {
        long deadline = 1_000_000 + SocketStuff.HandshakeDeadlineMilliseconds;
        Assert.AreEqual(
            SocketStuff.HandshakeReceiveTimeoutMs,
            SocketStuff.HandshakeReceiveTimeoutMilliseconds(deadline, 1_000_000));
        Assert.AreEqual(
            250,
            SocketStuff.HandshakeReceiveTimeoutMilliseconds(deadline, deadline - 250));
        Assert.IsTrue(
            SocketStuff.HandshakeReceiveTimeoutMilliseconds(deadline, deadline) <= 0);
        Assert.AreEqual(
            0, SocketDeadlineWatchdog.RemainingMilliseconds(deadline, deadline + 5));
    }

    [TestMethod]
    public async Task DeadlineWatchdogClosesSocketAtDeadlineUnlessDisarmed()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            // Trickle case: socket stays open and silent past the deadline;
            // the watchdog must close it anyway.
            using var client = new TcpClient();
            Task<Socket> accept = listener.AcceptSocketAsync();
            await client.ConnectAsync(IPAddress.Loopback, port);
            using Socket accepted = await accept;
            using (SocketDeadlineWatchdog.Arm(
                accepted, Environment.TickCount64 + 150))
            {
                await Task.Delay(600);
            }

            Assert.IsFalse(accepted.Connected);

            // Disarmed (handshake completed in time): socket survives.
            using var client2 = new TcpClient();
            Task<Socket> accept2 = listener.AcceptSocketAsync();
            await client2.ConnectAsync(IPAddress.Loopback, port);
            using Socket accepted2 = await accept2;
            using (SocketDeadlineWatchdog watchdog = SocketDeadlineWatchdog.Arm(
                accepted2, Environment.TickCount64 + 150))
            {
                watchdog.Disarm();
                await Task.Delay(400);
            }

            Assert.IsTrue(accepted2.Connected);
        }
        finally
        {
            listener.Stop();
        }
    }

    // ---- 6. Inline clipboard recursion guard ----

    [TestMethod]
    public void InlineClipboardDepthGuardRejectsNesting()
    {
        Assert.IsFalse(Clipboard.InlineDepthExceeded(0));
        Assert.IsTrue(Clipboard.InlineDepthExceeded(Clipboard.MaxInlineClipboardDepth));
        Assert.AreEqual(0, Clipboard.CurrentInlineClipboardDepth);
        Assert.IsTrue(Clipboard.TryEnterInlineClipboard());
        try
        {
            Assert.AreEqual(1, Clipboard.CurrentInlineClipboardDepth);
            // Nested entry (the Receiver.ProcessPackage re-entry path) is
            // refused instead of recursing with a fresh deadline/cap.
            Assert.IsFalse(Clipboard.TryEnterInlineClipboard());
        }
        finally
        {
            Clipboard.ExitInlineClipboard();
        }

        Assert.AreEqual(0, Clipboard.CurrentInlineClipboardDepth);
        Assert.IsTrue(Clipboard.TryEnterInlineClipboard());
        Clipboard.ExitInlineClipboard();
    }

    // ---- 7. Accept recovery + reverse DNS ----

    [TestMethod]
    public void AcceptLoopRetriesTransientButNotFatalErrors()
    {
        Assert.IsTrue(AcceptLoopPolicy.ShouldRetry(SocketError.ConnectionReset, 1));
        Assert.IsTrue(AcceptLoopPolicy.ShouldRetry(SocketError.ConnectionAborted, 1));
        Assert.IsTrue(AcceptLoopPolicy.ShouldRetry(SocketError.Interrupted, 1));
        Assert.IsTrue(AcceptLoopPolicy.ShouldRetry(
            SocketError.NoBufferSpaceAvailable,
            AcceptLoopPolicy.MaxConsecutiveTransientFailures));
        Assert.IsFalse(AcceptLoopPolicy.ShouldRetry(
            SocketError.ConnectionReset,
            AcceptLoopPolicy.MaxConsecutiveTransientFailures + 1));

        Assert.IsFalse(AcceptLoopPolicy.ShouldRetry(SocketError.NotSocket, 1));
        Assert.IsFalse(AcceptLoopPolicy.ShouldRetry(SocketError.AccessDenied, 1));
        Assert.IsFalse(AcceptLoopPolicy.ShouldRetry(SocketError.AddressAlreadyInUse, 1));

        // Unknown errors get a few retries, then the loop gives up.
        Assert.IsTrue(AcceptLoopPolicy.ShouldRetry(
            SocketError.SocketError, AcceptLoopPolicy.MaxConsecutiveUnknownFailures));
        Assert.IsFalse(AcceptLoopPolicy.ShouldRetry(
            SocketError.SocketError, AcceptLoopPolicy.MaxConsecutiveUnknownFailures + 1));

        // Backoff grows and is capped; logging is throttled.
        Assert.AreEqual(100, AcceptLoopPolicy.RetryDelayMilliseconds(1));
        Assert.AreEqual(200, AcceptLoopPolicy.RetryDelayMilliseconds(2));
        Assert.AreEqual(2000, AcceptLoopPolicy.RetryDelayMilliseconds(50));
        Assert.IsTrue(AcceptLoopPolicy.ShouldLog(1));
        Assert.IsFalse(AcceptLoopPolicy.ShouldLog(2));
        Assert.IsTrue(AcceptLoopPolicy.ShouldLog(5));
    }

    [TestMethod]
    public async Task ReverseDnsWaitIsBoundedWithFallback()
    {
        var slow = Task.Delay(10_000).ContinueWith(_ => "slow-host");
        string result = await SocketStuff.WithTimeoutAsync(slow, 100, "192.0.2.1");
        Assert.AreEqual("192.0.2.1", result);

        string fast = await SocketStuff.WithTimeoutAsync(
            Task.FromResult("peer"), 1000, "192.0.2.1");
        Assert.AreEqual("peer", fast);

        Assert.AreEqual("peer", SocketStuff.StripDomain("peer.example.com", "192.0.2.1"));
        Assert.AreEqual("peer", SocketStuff.StripDomain("peer", "192.0.2.1"));
        Assert.AreEqual("192.0.2.1", SocketStuff.StripDomain(null, "192.0.2.1"));
        Assert.AreEqual("192.0.2.1", SocketStuff.StripDomain("", "192.0.2.1"));
    }

    // ---- 8. Helper pipe heartbeat + server loop backoff ----

    [TestMethod]
    public void PipeStaleDisconnectTickFromPreviousChildDoesNotKillNewChild()
    {
        // G-P0 timing regression (milliseconds): previous child launched at
        // T=90s, pipe disconnected at T=100s, supervisor kills it at
        // T=110s (reconnect grace elapsed) and relaunches at T=111s. The
        // old disconnect tick must not make the new child instantly stale.
        long firstStarted = 90_000;
        long disconnected = 100_000;
        Assert.IsTrue(PortableClipboardProcess.IsPipeStale(
            childAlive: true, firstStarted, pipeConnected: false,
            disconnected, pipeHeartbeatTick: 0, nowTick: 110_000));

        long relaunched = 111_000;
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            childAlive: true, relaunched, pipeConnected: false,
            disconnected, pipeHeartbeatTick: 0, nowTick: 111_200));
        // Still within the fresh child's connect grace just before it ends.
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            childAlive: true, relaunched, pipeConnected: false,
            disconnected, pipeHeartbeatTick: 0,
            nowTick: relaunched + PortableClipboardProcess.PipeConnectGraceMilliseconds - 1));
        // But a new child that never connects is eventually restarted.
        Assert.IsTrue(PortableClipboardProcess.IsPipeStale(
            childAlive: true, relaunched, pipeConnected: false,
            disconnected, pipeHeartbeatTick: 0,
            nowTick: relaunched + PortableClipboardProcess.PipeConnectGraceMilliseconds));

        // A disconnect during this child's own lifetime uses the shorter
        // reconnect grace.
        long ownDisconnect = relaunched + 60_000;
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            childAlive: true, relaunched, pipeConnected: false,
            ownDisconnect, pipeHeartbeatTick: 0,
            nowTick: ownDisconnect + PortableClipboardProcess.PipeReconnectGraceMilliseconds - 1));
        Assert.IsTrue(PortableClipboardProcess.IsPipeStale(
            childAlive: true, relaunched, pipeConnected: false,
            ownDisconnect, pipeHeartbeatTick: 0,
            nowTick: ownDisconnect + PortableClipboardProcess.PipeReconnectGraceMilliseconds));
    }

    [TestMethod]
    public void ConnectedPipeWithStaleHeartbeatIsStale()
    {
        long started = 1_000_000;
        long heartbeat = started + 50_000;
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            childAlive: true, started, pipeConnected: true,
            pipeDisconnectedTick: 0, pipeHeartbeatTick: heartbeat,
            nowTick: heartbeat + PortableClipboardProcess.PipeHeartbeatTimeoutMilliseconds - 1));
        Assert.IsTrue(PortableClipboardProcess.IsPipeStale(
            childAlive: true, started, pipeConnected: true,
            pipeDisconnectedTick: 0, pipeHeartbeatTick: heartbeat,
            nowTick: heartbeat + PortableClipboardProcess.PipeHeartbeatTimeoutMilliseconds));

        // A heartbeat left over from a previous child does not condemn the
        // new one; its connect grace applies until it heartbeats itself.
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            childAlive: true, started, pipeConnected: true,
            pipeDisconnectedTick: 0, pipeHeartbeatTick: started - 500_000,
            nowTick: started + 1000));
        // Connected but never heartbeated: stale after the connect grace.
        Assert.IsTrue(PortableClipboardProcess.IsPipeStale(
            childAlive: true, started, pipeConnected: true,
            pipeDisconnectedTick: 0, pipeHeartbeatTick: 0,
            nowTick: started + PortableClipboardProcess.PipeConnectGraceMilliseconds));

        // Dead child is the exit path's business, never the pipe check's.
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            childAlive: false, started, pipeConnected: true,
            pipeDisconnectedTick: 0, pipeHeartbeatTick: heartbeat,
            nowTick: heartbeat + 10_000_000));
    }

    [TestMethod]
    public void PipeHealthResetClearsPreviousChildStamps()
    {
        IpcHelper.NotePipeHeartbeat();
        Assert.IsTrue(IpcHelper.PipeHeartbeatTick > 0);
        IpcHelper.ResetPipeHealthForNewChild();
        Assert.IsFalse(IpcHelper.PipeConnected);
        Assert.AreEqual(0, IpcHelper.PipeConnectedTick);
        Assert.AreEqual(0, IpcHelper.PipeDisconnectedTick);
        Assert.AreEqual(0, IpcHelper.PipeHeartbeatTick);
    }

    [TestMethod]
    public void IpcServerLoopBacksOffAndThrottlesLogsAndBalloons()
    {
        Assert.AreEqual(1000, IpcChannel<object>.RestartDelayMilliseconds(1));
        Assert.AreEqual(2000, IpcChannel<object>.RestartDelayMilliseconds(2));
        Assert.AreEqual(30_000, IpcChannel<object>.RestartDelayMilliseconds(50));
        Assert.IsTrue(IpcChannel<object>.ShouldLogFailure(1));
        Assert.IsFalse(IpcChannel<object>.ShouldLogFailure(2));
        Assert.IsTrue(IpcChannel<object>.ShouldLogFailure(5));

        Assert.AreEqual(1000, IpcHelper.ServerRestartDelayMilliseconds(1));
        Assert.AreEqual(60_000, IpcHelper.ServerRestartDelayMilliseconds(50));
        Assert.IsFalse(IpcHelper.ShouldRestartIpcServer(nowTick: 1000, nextAllowedTick: 2000));
        Assert.IsTrue(IpcHelper.ShouldRestartIpcServer(nowTick: 2000, nextAllowedTick: 2000));

        Assert.IsTrue(IpcHelper.ShouldShowServerTooltip(nowTick: 1000, lastShownTick: 0));
        Assert.IsFalse(IpcHelper.ShouldShowServerTooltip(nowTick: 2000, lastShownTick: 1000));
        Assert.IsTrue(IpcHelper.ShouldShowServerTooltip(
            nowTick: 1000 + IpcHelper.ServerTooltipThrottleMilliseconds,
            lastShownTick: 1000));

        Assert.IsTrue(IpcHelper.ShouldScheduleServerRetry(
            IpcHelper.MaxAutomaticServerRestarts));
        Assert.IsFalse(IpcHelper.ShouldScheduleServerRetry(
            IpcHelper.MaxAutomaticServerRestarts + 1));

        Assert.IsTrue(PortableClipboardProcess.ShouldShowStaleTooltip(1000, 0));
        Assert.IsFalse(PortableClipboardProcess.ShouldShowStaleTooltip(2000, 1000));
        Assert.IsTrue(PortableClipboardProcess.ShouldShowStaleTooltip(
            1000 + PortableClipboardProcess.StaleTooltipThrottleMilliseconds, 1000));
    }
}
