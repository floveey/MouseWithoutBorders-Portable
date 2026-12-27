// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;
using Clipboard = MouseWithoutBorders.Core.Clipboard;

namespace MouseWithoutBorders.UnitTests.Core;

// Review 1.3.5 group B (network/clipboard): invalid-key outbound latch
// expiry/scoping, clipboard payload timeout restoration, failed-attempt
// sliding window + bucketing + authenticated bypass, and the decoupled
// clipboard-helper heartbeat probe.
[TestClass]
[DoNotParallelize]
public sealed class Review135GroupBTests
{
    // ---- 3. Invalid-key latch must not block outbound forever ----

    [TestMethod]
    public void InboundInvalidKeyNeverBlocksOutbound()
    {
        SocketStuff.InvalidKeyFound = false;
        try
        {
            long now = 10_000_000;

            // One inbound wrong-key/garbage connection raises the
            // notification latch but must not stop this machine dialling
            // out -- outbound is the only path when inbound is
            // firewalled, and it is how a peer that fixed its key is
            // reached again.
            SocketStuff.NoteInvalidKey(isClient: false, "PEER", now);
            Assert.IsTrue(SocketStuff.InvalidKeyFound);
            Assert.IsFalse(SocketStuff.InvalidKeyFoundOnClientSocket);
            Assert.IsFalse(
                SocketStuff.IsOutboundBlockedByInvalidKey("PEER", now));
            Assert.IsFalse(
                SocketStuff.IsOutboundBlockedByInvalidKey("OTHER", now));
        }
        finally
        {
            SocketStuff.InvalidKeyFound = false;
        }
    }

    [TestMethod]
    public void OutboundInvalidKeyBlocksOnlyThatMachineAndExpires()
    {
        SocketStuff.InvalidKeyFound = false;
        try
        {
            long now = 10_000_000;
            SocketStuff.NoteInvalidKey(isClient: true, "PEER", now);
            Assert.IsTrue(SocketStuff.InvalidKeyFound);
            Assert.IsTrue(SocketStuff.InvalidKeyFoundOnClientSocket);
            Assert.IsTrue(
                SocketStuff.IsOutboundBlockedByInvalidKey("PEER", now));
            Assert.IsTrue(
                SocketStuff.IsOutboundBlockedByInvalidKey("peer", now));

            // A mismatched peer does not pace dialling the others.
            Assert.IsFalse(
                SocketStuff.IsOutboundBlockedByInvalidKey("OTHER", now));

            // The block always expires: after it, the peer is retried
            // without any manual reset, so a key fixed on the far side
            // recovers on its own.
            Assert.IsTrue(SocketStuff.IsOutboundBlockedByInvalidKey(
                "PEER",
                now + SocketStuff.InvalidKeyOutboundBlockMilliseconds - 1));
            Assert.IsFalse(SocketStuff.IsOutboundBlockedByInvalidKey(
                "PEER",
                now + SocketStuff.InvalidKeyOutboundBlockMilliseconds));

            // An unrelated inbound failure must not clear the client
            // flag the setup flow polls.
            SocketStuff.NoteInvalidKey(isClient: false, "192.0.2.9", now);
            Assert.IsTrue(SocketStuff.InvalidKeyFoundOnClientSocket);
        }
        finally
        {
            SocketStuff.InvalidKeyFound = false;
        }
    }

    [TestMethod]
    public void InvalidKeyResetAndResolutionClearBlocks()
    {
        SocketStuff.InvalidKeyFound = false;
        try
        {
            long now = 10_000_000;
            SocketStuff.NoteInvalidKey(isClient: true, "PEER-A", now);
            SocketStuff.NoteInvalidKey(isClient: true, "PEER-B", now);

            // PEER-A authenticating clears its own block and the
            // notification, but PEER-B stays paced.
            SocketStuff.NoteInvalidKeyResolved("PEER-A");
            Assert.IsFalse(SocketStuff.InvalidKeyFound);
            Assert.IsFalse(
                SocketStuff.IsOutboundBlockedByInvalidKey("PEER-A", now));
            Assert.IsTrue(
                SocketStuff.IsOutboundBlockedByInvalidKey("PEER-B", now));

            // An explicit reset (key change / user reconnect / setup,
            // which all assign InvalidKeyFound = false) clears every
            // block so the requested retry is not delayed.
            SocketStuff.InvalidKeyFound = false;
            Assert.IsFalse(
                SocketStuff.IsOutboundBlockedByInvalidKey("PEER-B", now));
            Assert.IsFalse(SocketStuff.InvalidKeyFoundOnClientSocket);
        }
        finally
        {
            SocketStuff.InvalidKeyFound = false;
        }
    }

    // ---- 4. Clipboard handshake must not shrink the payload timeout ----

    [TestMethod]
    public void PayloadTimeoutsAreRestoredAfterHandshakeBudget()
    {
        using var socket = new Socket(
            AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        // What a slow handshake leaves behind: only the remaining
        // budget, a few seconds of idle timeout for the payload.
        socket.ReceiveTimeout = socket.SendTimeout = 5_000;
        Clipboard.RestorePayloadTimeouts(socket);

        Assert.AreEqual(
            Clipboard.PayloadIdleTimeoutMilliseconds, socket.ReceiveTimeout);
        Assert.AreEqual(
            Clipboard.PayloadIdleTimeoutMilliseconds, socket.SendTimeout);

        // The payload idle bound is far above the handshake frame
        // deadline (weak-network chunk gaps, peer preparation time) but
        // still finite, so a stalled authenticated peer cannot hold the
        // receive gate forever.
        Assert.IsTrue(
            Clipboard.PayloadIdleTimeoutMilliseconds
                > Clipboard.ClipboardFrameDeadlineMilliseconds);
    }

    // ---- 8. Rate limiting: sliding window, buckets, bypass ----

    [TestMethod]
    public void FailureCountDecaysInSlidingWindow()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 10_000_000;
            string endpoint = "192.0.2.60:51000";

            // A burst trips the limit.
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold; i++)
            {
                FailedAttemptTracker.Record(endpoint, now);
            }

            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(endpoint, now));

            // One refreshing failure per cooldown keeps the cooldown
            // while the burst is still inside the window...
            long tick = now;
            for (int i = 0; i < 4; i++)
            {
                tick += FailedAttemptTracker.RateLimitCooldownMilliseconds + 1000;
                FailedAttemptTracker.Record(endpoint, tick);
                Assert.IsTrue(
                    FailedAttemptTracker.IsRateLimited(endpoint, tick),
                    $"refresh {i}");
            }

            // ...but the original burst ages out of the sliding window,
            // so single-failure refreshes cannot maintain the lockout
            // indefinitely.
            tick += FailedAttemptTracker.RateLimitCooldownMilliseconds + 1000;
            int count = FailedAttemptTracker.Record(endpoint, tick);
            Assert.IsTrue(count < FailedAttemptTracker.RateLimitThreshold);
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited(endpoint, tick));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void SpreadOutFailuresNeverAccumulateToLimit()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 10_000_000;
            string endpoint = "192.0.2.61:51000";

            // Legitimate failures spread over time (sleep/wake, desktop
            // switches) decay instead of summing to a lockout.
            for (int i = 0; i < 30; i++)
            {
                long tick = now + (i * 61_000L);
                int count = FailedAttemptTracker.Record(endpoint, tick);
                Assert.IsTrue(
                    count < FailedAttemptTracker.RateLimitThreshold,
                    $"failure {i} counted {count}");
                Assert.IsFalse(
                    FailedAttemptTracker.IsRateLimited(endpoint, tick));
            }
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void ClipboardFailuresBucketSeparatelyFromMessage()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 10_000_000;
            string endpoint = "192.0.2.62:51000";

            // A desktop switch dropping both sockets repeatedly must not
            // double-count: nine failures on each socket limits neither.
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold - 1; i++)
            {
                SocketStuff.RecordUnauthenticatedFailure(
                    endpoint, UnauthenticatedFailureKind.InvalidKey,
                    nowTick: now);
                SocketStuff.RecordUnauthenticatedFailure(
                    endpoint, UnauthenticatedFailureKind.ClipboardHandshake,
                    nowTick: now);
            }

            Assert.IsFalse(FailedAttemptTracker.IsRateLimited(
                endpoint, FailedAttemptBucket.Message, now));
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited(
                endpoint, FailedAttemptBucket.Clipboard, now));

            // The tenth clipboard failure limits only the clipboard
            // socket; the message socket stays reachable (and vice
            // versa below).
            SocketStuff.RecordUnauthenticatedFailure(
                endpoint, UnauthenticatedFailureKind.ClipboardHandshake,
                nowTick: now);
            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(
                endpoint, FailedAttemptBucket.Clipboard, now));
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited(
                endpoint, FailedAttemptBucket.Message, now));

            SocketStuff.RecordUnauthenticatedFailure(
                endpoint, UnauthenticatedFailureKind.InvalidKey,
                nowTick: now);
            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(
                endpoint, FailedAttemptBucket.Message, now));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void AuthenticatedAddressGetsQuotaBoundedBypass()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 10_000_000;
            string endpoint = "192.0.2.63:51000";

            // Never authenticated: no bypass, however limited.
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold; i++)
            {
                FailedAttemptTracker.Record(endpoint, now);
            }

            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(endpoint, now));
            Assert.IsFalse(
                FailedAttemptTracker.HasAuthenticatedBypass(endpoint, now));
            Assert.IsFalse(
                FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                    endpoint, now));

            // The legitimate peer authenticated from this (shared-egress)
            // address before the attacker's burst: it can still be
            // admitted, but only up to the quota -- anyone sharing the
            // address gets at most that many guesses per window.
            FailedAttemptTracker.MarkAuthenticated(endpoint, now - 1000);
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold; i++)
            {
                FailedAttemptTracker.Record(endpoint, now);
            }

            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(endpoint, now));
            Assert.IsTrue(
                FailedAttemptTracker.HasAuthenticatedBypass(endpoint, now));

            // Peeking does not consume.
            Assert.IsTrue(
                FailedAttemptTracker.HasAuthenticatedBypass(endpoint, now));

            for (int i = 0;
                i < FailedAttemptTracker.AuthenticatedBypassMaxAdmissions;
                i++)
            {
                Assert.IsTrue(
                    FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                        endpoint, now),
                    $"bypass {i}");
            }

            Assert.IsFalse(
                FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                    endpoint, now));
            Assert.IsFalse(
                FailedAttemptTracker.HasAuthenticatedBypass(endpoint, now));

            // Failures admitted through the bypass still count.
            int count = FailedAttemptTracker.Record(endpoint, now);
            Assert.AreEqual(
                FailedAttemptTracker.RateLimitThreshold + 1, count);

            // The quota refills after its window.
            long later = now
                + FailedAttemptTracker.AuthenticatedBypassWindowMilliseconds;
            Assert.IsTrue(
                FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                    endpoint, later));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void AuthenticatedBypassExpiresAndReauthResetsQuota()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 10_000_000;
            string endpoint = "192.0.2.64:51000";

            // An authentication older than the bypass lifetime (e.g. the
            // address has since been reassigned) grants nothing.
            FailedAttemptTracker.MarkAuthenticated(endpoint, now);
            long stale = now
                + FailedAttemptTracker.AuthenticatedBypassLifetimeMilliseconds
                + 1000;
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold; i++)
            {
                FailedAttemptTracker.Record(endpoint, stale);
            }

            Assert.IsTrue(
                FailedAttemptTracker.IsRateLimited(endpoint, stale));
            Assert.IsFalse(
                FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                    endpoint, stale));

            // Re-authenticating clears the failures and the spent quota.
            FailedAttemptTracker.MarkAuthenticated(endpoint, stale);
            Assert.IsFalse(
                FailedAttemptTracker.IsRateLimited(endpoint, stale));
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold; i++)
            {
                FailedAttemptTracker.Record(endpoint, stale);
            }

            for (int i = 0;
                i < FailedAttemptTracker.AuthenticatedBypassMaxAdmissions;
                i++)
            {
                Assert.IsTrue(
                    FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                        endpoint, stale));
            }
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    // ---- G1. Heartbeat probe decoupled from the UI thread ----

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.IsTrue(condition());
    }

    [TestMethod]
    public async Task HeartbeatRpcRunsOnlyAfterUiAnswers()
    {
        var gate = new IpcHelper.HeartbeatPingGate();
        Action? uiCallback = null;
        int sent = 0;

        Task<IpcHelper.HeartbeatProbeOutcome> probe =
            IpcHelper.ProbeHeartbeatAsync(
                gate,
                postToUi: callback =>
                {
                    uiCallback = callback;
                    return true;
                },
                sendHeartbeat: () => Interlocked.Increment(ref sent),
                isCurrent: () => true,
                uiTimeoutMilliseconds: 5000,
                rpcTimeoutMilliseconds: 5000);

        // Posted to the UI, but the RPC has not run on (or from) the UI
        // callback: it waits for the liveness signal, then runs in the
        // background.
        Assert.IsNotNull(uiCallback);
        Assert.AreEqual(0, Volatile.Read(ref sent));
        Assert.IsTrue(gate.IsClaimed);

        uiCallback!();
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.Sent, await probe);
        Assert.AreEqual(1, Volatile.Read(ref sent));
        Assert.IsFalse(gate.IsClaimed);
    }

    [TestMethod]
    public async Task HungUiQueuesAtMostOneHeartbeatProbe()
    {
        var gate = new IpcHelper.HeartbeatPingGate();
        Action? uiCallback = null;
        int posts = 0;
        int sent = 0;

        Func<Action, bool> postToUi = callback =>
        {
            Interlocked.Increment(ref posts);
            uiCallback = callback;
            return true;
        };

        // The UI never pumps: the probe times out, but the gate stays
        // claimed by the queued callback.
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.UiTimeout,
            await IpcHelper.ProbeHeartbeatAsync(
                gate, postToUi,
                () => Interlocked.Increment(ref sent),
                () => true,
                uiTimeoutMilliseconds: 100,
                rpcTimeoutMilliseconds: 1000));
        Assert.IsTrue(gate.IsClaimed);
        Assert.AreEqual(1, Volatile.Read(ref posts));

        // Further probes are skipped without posting: no BeginInvoke
        // pile-up behind the hung UI.
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.Skipped,
            await IpcHelper.ProbeHeartbeatAsync(
                gate, postToUi,
                () => Interlocked.Increment(ref sent),
                () => true,
                uiTimeoutMilliseconds: 100,
                rpcTimeoutMilliseconds: 1000));
        Assert.AreEqual(1, Volatile.Read(ref posts));
        Assert.AreEqual(0, Volatile.Read(ref sent));

        // When the UI finally pumps, the stale callback only frees the
        // gate -- it does not send a late RPC -- and probing resumes.
        uiCallback!();
        await WaitUntilAsync(() => !gate.IsClaimed);
        Assert.AreEqual(0, Volatile.Read(ref sent));

        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.Sent,
            await IpcHelper.ProbeHeartbeatAsync(
                gate,
                callback =>
                {
                    callback();
                    return true;
                },
                () => Interlocked.Increment(ref sent),
                () => true,
                uiTimeoutMilliseconds: 1000,
                rpcTimeoutMilliseconds: 1000));
        Assert.AreEqual(1, Volatile.Read(ref sent));
    }

    [TestMethod]
    public async Task HeartbeatRpcTimeoutKeepsGateUntilRpcReturns()
    {
        var gate = new IpcHelper.HeartbeatPingGate();
        using var rpcEntered = new ManualResetEventSlim();
        using var rpcRelease = new ManualResetEventSlim();
        int sent = 0;

        void BlockingSend()
        {
            Interlocked.Increment(ref sent);
            rpcEntered.Set();
            rpcRelease.Wait(TimeSpan.FromSeconds(10));
        }

        // Wedged pipe: the RPC outlives its timeout and the probe
        // reports RpcTimeout (not ChannelDead -- one stall must not
        // stop the loop permanently), but the gate stays claimed while
        // the RPC thread is still inside the call.
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.RpcTimeout,
            await IpcHelper.ProbeHeartbeatAsync(
                gate,
                callback =>
                {
                    callback();
                    return true;
                },
                BlockingSend,
                () => true,
                uiTimeoutMilliseconds: 1000,
                rpcTimeoutMilliseconds: 100));
        Assert.IsTrue(rpcEntered.IsSet);
        Assert.IsTrue(gate.IsClaimed);

        // No second Heartbeat call can overlap the abandoned one.
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.Skipped,
            await IpcHelper.ProbeHeartbeatAsync(
                gate,
                callback =>
                {
                    callback();
                    return true;
                },
                BlockingSend,
                () => true,
                uiTimeoutMilliseconds: 1000,
                rpcTimeoutMilliseconds: 1000));
        Assert.AreEqual(1, Volatile.Read(ref sent));

        rpcRelease.Set();
        await WaitUntilAsync(() => !gate.IsClaimed);
    }

    [TestMethod]
    public async Task HeartbeatProbeOutcomesReleaseGate()
    {
        var gate = new IpcHelper.HeartbeatPingGate();
        int sent = 0;
        Func<Action, bool> immediateUi = callback =>
        {
            callback();
            return true;
        };

        // RPC failure: channel dead, gate freed for a future loop.
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.ChannelDead,
            await IpcHelper.ProbeHeartbeatAsync(
                gate, immediateUi,
                () => throw new IOException("pipe gone"),
                () => true, 1000, 1000));
        Assert.IsFalse(gate.IsClaimed);

        // Superseded before sending: no RPC, gate freed.
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.Superseded,
            await IpcHelper.ProbeHeartbeatAsync(
                gate, immediateUi,
                () => Interlocked.Increment(ref sent),
                () => false, 1000, 1000));
        Assert.AreEqual(0, Volatile.Read(ref sent));
        Assert.IsFalse(gate.IsClaimed);

        // UI gone: posting throws or refuses, gate freed.
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.UiUnavailable,
            await IpcHelper.ProbeHeartbeatAsync(
                gate,
                _ => throw new InvalidOperationException("disposed"),
                () => Interlocked.Increment(ref sent),
                () => true, 1000, 1000));
        Assert.IsFalse(gate.IsClaimed);

        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.UiUnavailable,
            await IpcHelper.ProbeHeartbeatAsync(
                gate, _ => false,
                () => Interlocked.Increment(ref sent),
                () => true, 1000, 1000));
        Assert.IsFalse(gate.IsClaimed);
        Assert.AreEqual(0, Volatile.Read(ref sent));
    }

    // ---- B2 review fixes: bypass bucketing / no quota refund ----

    [TestMethod]
    public void BypassQuotaIsBucketedAndClipboardAuthDoesNotArmIt()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 10_000_000;
            string endpoint = "192.0.2.65:51000";

            // Clipboard authentication alone never arms the bypass, for
            // either bucket.
            FailedAttemptTracker.MarkAuthenticated(
                endpoint, FailedAttemptBucket.Clipboard, now);
            Assert.IsFalse(FailedAttemptTracker.HasAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Message, now));
            Assert.IsFalse(FailedAttemptTracker.HasAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Clipboard, now));

            // It clears at most the clipboard failure bucket: message
            // failures (and their rate limit) stand.
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold; i++)
            {
                FailedAttemptTracker.Record(
                    endpoint, FailedAttemptBucket.Message, now);
                FailedAttemptTracker.Record(
                    endpoint, FailedAttemptBucket.Clipboard, now);
            }

            FailedAttemptTracker.MarkAuthenticated(
                endpoint, FailedAttemptBucket.Clipboard, now);
            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(
                endpoint, FailedAttemptBucket.Message, now));
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited(
                endpoint, FailedAttemptBucket.Clipboard, now));
            Assert.IsFalse(FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Clipboard, now));

            // Only the main (message) socket arms the bypass, and the
            // quota is per bucket: spending the message quota leaves
            // the clipboard quota intact and vice versa.
            FailedAttemptTracker.MarkAuthenticated(
                endpoint, FailedAttemptBucket.Message, now);
            for (int i = 0;
                i < FailedAttemptTracker.AuthenticatedBypassMaxAdmissions;
                i++)
            {
                Assert.IsTrue(
                    FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                        endpoint, FailedAttemptBucket.Message, now),
                    $"message bypass {i}");
            }

            Assert.IsFalse(FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Message, now));
            Assert.IsTrue(FailedAttemptTracker.HasAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Clipboard, now));
            for (int i = 0;
                i < FailedAttemptTracker.AuthenticatedBypassMaxAdmissions;
                i++)
            {
                Assert.IsTrue(
                    FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                        endpoint, FailedAttemptBucket.Clipboard, now),
                    $"clipboard bypass {i}");
            }

            Assert.IsFalse(FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Clipboard, now));

            // Re-authenticating inside the quota window -- on either
            // socket -- does not refund consumed admissions; reconnect
            // churn must not mint a fresh quota.
            FailedAttemptTracker.MarkAuthenticated(
                endpoint, FailedAttemptBucket.Message, now + 1000);
            FailedAttemptTracker.MarkAuthenticated(
                endpoint, FailedAttemptBucket.Clipboard, now + 1000);
            Assert.IsFalse(FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Message, now + 1000));
            Assert.IsFalse(FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Clipboard, now + 1000));

            // The quota refills only when the window passes.
            long later = now
                + FailedAttemptTracker.AuthenticatedBypassWindowMilliseconds;
            Assert.IsTrue(FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Message, later));
            Assert.IsTrue(FailedAttemptTracker.TryConsumeAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Clipboard, later));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void ClipboardAuthDoesNotRefreshBypassLifetime()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 10_000_000;
            string endpoint = "192.0.2.66:51000";

            FailedAttemptTracker.MarkAuthenticated(
                endpoint, FailedAttemptBucket.Message, now);

            // Frequent clipboard authentications near the end of the
            // lifetime must not extend it: the bypass still expires
            // from the last main-socket authentication.
            long nearExpiry = now
                + FailedAttemptTracker.AuthenticatedBypassLifetimeMilliseconds
                - 1000;
            FailedAttemptTracker.MarkAuthenticated(
                endpoint, FailedAttemptBucket.Clipboard, nearExpiry);
            long stale = now
                + FailedAttemptTracker.AuthenticatedBypassLifetimeMilliseconds
                + 1000;
            Assert.IsFalse(FailedAttemptTracker.HasAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Message, stale));
            Assert.IsFalse(FailedAttemptTracker.HasAuthenticatedBypass(
                endpoint, FailedAttemptBucket.Clipboard, stale));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    // ---- B2 review fixes: invalid-key compare-and-clear ----

    [TestMethod]
    public void TryClearInvalidKeyFoundRequiresUnchangedGeneration()
    {
        SocketStuff.InvalidKeyFound = false;
        try
        {
            long now = 10_000_000;
            long sampled = SocketStuff.InvalidKeyGeneration;

            // A fresh episode lands after the sample: the stale clear
            // must fail and leave latch, client flag and block intact.
            SocketStuff.NoteInvalidKey(isClient: true, "PEER", now);
            Assert.IsTrue(SocketStuff.InvalidKeyGeneration > sampled);
            Assert.AreEqual(now, SocketStuff.LastInvalidKeyTick);
            Assert.IsFalse(SocketStuff.TryClearInvalidKeyFound(sampled));
            Assert.IsTrue(SocketStuff.InvalidKeyFound);
            Assert.IsTrue(SocketStuff.InvalidKeyFoundOnClientSocket);
            Assert.IsTrue(
                SocketStuff.IsOutboundBlockedByInvalidKey("PEER", now));

            // Sampling the current generation clears everything, like
            // InvalidKeyFound = false.
            long current = SocketStuff.InvalidKeyGeneration;
            Assert.IsTrue(SocketStuff.TryClearInvalidKeyFound(current));
            Assert.IsFalse(SocketStuff.InvalidKeyFound);
            Assert.IsFalse(SocketStuff.InvalidKeyFoundOnClientSocket);
            Assert.IsFalse(
                SocketStuff.IsOutboundBlockedByInvalidKey("PEER", now));

            // Already clear: nothing to clear, even with the same
            // generation.
            Assert.IsFalse(SocketStuff.TryClearInvalidKeyFound(current));

            // Every note is a new generation, even while already raised.
            SocketStuff.NoteInvalidKey(isClient: false, "PEER", now + 1);
            long episode = SocketStuff.InvalidKeyGeneration;
            SocketStuff.NoteInvalidKey(isClient: false, "PEER", now + 2);
            Assert.AreEqual(now + 2, SocketStuff.LastInvalidKeyTick);
            Assert.IsFalse(SocketStuff.TryClearInvalidKeyFound(episode));
            Assert.IsTrue(SocketStuff.InvalidKeyFound);
            Assert.IsTrue(SocketStuff.TryClearInvalidKeyFound(
                SocketStuff.InvalidKeyGeneration));
        }
        finally
        {
            SocketStuff.InvalidKeyFound = false;
        }
    }

    // ---- B2 review fixes: outbound handshake serialization ----

    [TestMethod]
    public void OutboundHandshakeGateSerializesPerMachineWithLease()
    {
        SocketStuff.OutboundHandshakeGate.ResetForTests();
        try
        {
            long now = 10_000_000;

            Assert.IsTrue(SocketStuff.OutboundHandshakeGate.TryClaim(
                "PEER", now, out long first));
            // Same machine (any case) cannot handshake concurrently;
            // other machines are unaffected.
            Assert.IsFalse(SocketStuff.OutboundHandshakeGate.TryClaim(
                "peer", now, out _));
            Assert.IsTrue(SocketStuff.OutboundHandshakeGate.TryClaim(
                "OTHER", now, out long other));
            SocketStuff.OutboundHandshakeGate.Release("OTHER", other);

            // A wrong/stale claim id cannot release the holder.
            SocketStuff.OutboundHandshakeGate.Release("PEER", first + 999);
            Assert.IsFalse(SocketStuff.OutboundHandshakeGate.TryClaim(
                "PEER", now, out _));

            // After the lease, a wedged holder can be taken over, and
            // its late release does not free the successor.
            long afterLease = now
                + SocketStuff.OutboundHandshakeGate.LeaseMilliseconds;
            Assert.IsTrue(SocketStuff.OutboundHandshakeGate.TryClaim(
                "PEER", afterLease, out long successor));
            SocketStuff.OutboundHandshakeGate.Release("PEER", first);
            Assert.IsFalse(SocketStuff.OutboundHandshakeGate.TryClaim(
                "PEER", afterLease, out _));
            SocketStuff.OutboundHandshakeGate.Release("PEER", successor);
            Assert.IsTrue(SocketStuff.OutboundHandshakeGate.TryClaim(
                "PEER", afterLease, out long third));
            SocketStuff.OutboundHandshakeGate.Release("PEER", third);
        }
        finally
        {
            SocketStuff.OutboundHandshakeGate.ResetForTests();
        }
    }

    // ---- B2 review fixes: heartbeat timeout / gate lease / post ----

    [TestMethod]
    public void HeartbeatLoopStopsOnlyAfterConsecutiveRpcTimeouts()
    {
        int consecutive = 0;

        // One or two timeouts keep the loop alive; Skipped (same
        // wedged RPC holding the gate) neither counts nor resets.
        Assert.IsFalse(IpcHelper.ShouldStopHeartbeatLoop(
            IpcHelper.HeartbeatProbeOutcome.RpcTimeout, ref consecutive));
        Assert.IsFalse(IpcHelper.ShouldStopHeartbeatLoop(
            IpcHelper.HeartbeatProbeOutcome.Skipped, ref consecutive));
        Assert.IsFalse(IpcHelper.ShouldStopHeartbeatLoop(
            IpcHelper.HeartbeatProbeOutcome.RpcTimeout, ref consecutive));
        Assert.AreEqual(2, consecutive);

        // A successful heartbeat resets the streak.
        Assert.IsFalse(IpcHelper.ShouldStopHeartbeatLoop(
            IpcHelper.HeartbeatProbeOutcome.Sent, ref consecutive));
        Assert.AreEqual(0, consecutive);

        // UI-side failures never stop the loop or count as timeouts.
        Assert.IsFalse(IpcHelper.ShouldStopHeartbeatLoop(
            IpcHelper.HeartbeatProbeOutcome.UiPostFailed, ref consecutive));
        Assert.IsFalse(IpcHelper.ShouldStopHeartbeatLoop(
            IpcHelper.HeartbeatProbeOutcome.UiTimeout, ref consecutive));
        Assert.AreEqual(0, consecutive);

        for (int i = 1;
            i < IpcHelper.MaxConsecutiveHeartbeatRpcTimeouts;
            i++)
        {
            Assert.IsFalse(IpcHelper.ShouldStopHeartbeatLoop(
                IpcHelper.HeartbeatProbeOutcome.RpcTimeout, ref consecutive));
        }

        Assert.IsTrue(IpcHelper.ShouldStopHeartbeatLoop(
            IpcHelper.HeartbeatProbeOutcome.RpcTimeout, ref consecutive));

        // An RPC that throws is still immediately fatal to the loop.
        consecutive = 0;
        Assert.IsTrue(IpcHelper.ShouldStopHeartbeatLoop(
            IpcHelper.HeartbeatProbeOutcome.ChannelDead, ref consecutive));
    }

    [TestMethod]
    public async Task HeartbeatPostUnexpectedExceptionIsNotChannelDead()
    {
        var gate = new IpcHelper.HeartbeatPingGate();
        int sent = 0;

        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.UiPostFailed,
            await IpcHelper.ProbeHeartbeatAsync(
                gate,
                _ => throw new ArgumentException("unexpected post failure"),
                () => Interlocked.Increment(ref sent),
                () => true, 1000, 1000));
        Assert.IsFalse(gate.IsClaimed);
        Assert.AreEqual(0, Volatile.Read(ref sent));
    }

    [TestMethod]
    public async Task HeartbeatGateLeaseAllowsRepostAfterDroppedUiCallback()
    {
        var gate = new IpcHelper.HeartbeatPingGate();
        long tick = 10_000;
        int posts = 0;
        int sent = 0;
        Action? droppedCallback = null;
        Action? successorCallback = null;

        // The post is accepted but the callback is dropped (handle
        // recreated before pumping): it never runs.
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.UiTimeout,
            await IpcHelper.ProbeHeartbeatAsync(
                gate,
                callback =>
                {
                    Interlocked.Increment(ref posts);
                    droppedCallback = callback;
                    return true;
                },
                () => Interlocked.Increment(ref sent),
                () => true,
                uiTimeoutMilliseconds: 50,
                rpcTimeoutMilliseconds: 1000,
                gateLeaseMilliseconds: 1000,
                nowTick: () => tick));
        Assert.IsTrue(gate.IsClaimed);

        // Inside the lease, probes are still skipped without posting.
        tick += 500;
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.Skipped,
            await IpcHelper.ProbeHeartbeatAsync(
                gate,
                callback =>
                {
                    Interlocked.Increment(ref posts);
                    return true;
                },
                () => Interlocked.Increment(ref sent),
                () => true, 50, 1000,
                gateLeaseMilliseconds: 1000,
                nowTick: () => tick));
        Assert.AreEqual(1, Volatile.Read(ref posts));

        // After the lease expires the gate is taken over and a fresh
        // post goes out instead of heartbeats being dead forever.
        tick += 500;
        Task<IpcHelper.HeartbeatProbeOutcome> successor =
            IpcHelper.ProbeHeartbeatAsync(
                gate,
                callback =>
                {
                    Interlocked.Increment(ref posts);
                    successorCallback = callback;
                    return true;
                },
                () => Interlocked.Increment(ref sent),
                () => true, 5000, 1000,
                gateLeaseMilliseconds: 1000,
                nowTick: () => tick);
        Assert.AreEqual(2, Volatile.Read(ref posts));
        Assert.IsNotNull(successorCallback);

        // The dropped callback finally running must not release the
        // successor's claim.
        droppedCallback!();
        await Task.Delay(100);
        Assert.IsTrue(gate.IsClaimed);
        Assert.AreEqual(0, Volatile.Read(ref sent));

        successorCallback!();
        Assert.AreEqual(
            IpcHelper.HeartbeatProbeOutcome.Sent, await successor);
        Assert.AreEqual(1, Volatile.Read(ref sent));
        Assert.IsFalse(gate.IsClaimed);
    }
}
