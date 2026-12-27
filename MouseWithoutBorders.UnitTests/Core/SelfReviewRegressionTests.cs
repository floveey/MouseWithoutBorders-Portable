// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

// Regression tests for the self-review findings: upgrade coexistence of
// the single-instance guard, failed-attempt false positives, pairing
// first display, heartbeat latch/generation, DACL session-user fallback
// and Apply ordering.
[TestClass]
[DoNotParallelize]
public sealed class SelfReviewRegressionTests
{
    // ---- High 1: mutex rename / upgrade coexistence ----

    [TestMethod]
    public void OneInstanceEventNameHasNoVersionAndIsDesktopSessionScoped()
    {
        string name = MachineStuff.OneInstanceEventName("winlogon", 1);
        StringAssert.Contains(name, "winlogon");
        StringAssert.EndsWith(name, "-1");
        Assert.AreNotEqual(name, MachineStuff.OneInstanceEventName("Default", 1));
        Assert.AreNotEqual(name, MachineStuff.OneInstanceEventName("winlogon", 2));
        StringAssert.Contains(MachineStuff.OneInstanceEventName("", 1), "default");
        // No assembly version segment: old and new copies must create /
        // find the same event name on the same desktop/session.
        Assert.IsFalse(name.Contains(FrmAbout.AssemblyVersion));
    }

    [TestMethod]
    public void PeerWaitOnlyContinuesWhilePeerPresentWithinHandoverWindow()
    {
        // No peer: never wait (the common fresh start).
        Assert.IsFalse(MachineStuff.ShouldKeepWaitingForPeerToDisappear(
            peerRunning: false, elapsedMilliseconds: 0));
        // Peer present inside the window: a restart predecessor may
        // still be exiting, so keep re-checking for its disappearance.
        Assert.IsTrue(MachineStuff.ShouldKeepWaitingForPeerToDisappear(
            peerRunning: true, elapsedMilliseconds: 0));
        Assert.IsTrue(MachineStuff.ShouldKeepWaitingForPeerToDisappear(
            peerRunning: true,
            elapsedMilliseconds: MachineStuff.OneInstancePeerWaitMilliseconds - 1));
        // Peer still present after the window: an established older
        // copy; this copy is the second instance.
        Assert.IsFalse(MachineStuff.ShouldKeepWaitingForPeerToDisappear(
            peerRunning: true,
            elapsedMilliseconds: MachineStuff.OneInstancePeerWaitMilliseconds));
        // The handover window is longer than the mutex wait it replaces
        // for the old-version peer case.
        Assert.IsTrue(
            MachineStuff.OneInstancePeerWaitMilliseconds
            > MachineStuff.OneInstanceWaitMilliseconds);
    }

    // ---- High 2: failed-attempt false positives ----

    [TestMethod]
    public void OutboundFailuresNeverCountTowardRateLimit()
    {
        foreach (UnauthenticatedFailureKind kind in
            Enum.GetValues<UnauthenticatedFailureKind>())
        {
            Assert.IsFalse(
                UnauthenticatedFailurePolicy.ShouldRecord(
                    kind, authenticated: false, isClient: true,
                    receivedAnyBytes: true),
                kind.ToString());
        }

        // Recording an outbound failure neither creates an entry nor
        // refreshes an existing cooldown.
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 20_000_000;
            Assert.AreEqual(0, SocketStuff.RecordUnauthenticatedFailure(
                "192.0.2.50:51000", UnauthenticatedFailureKind.InvalidKey,
                isClient: true, nowTick: now));
            Assert.AreEqual(0, FailedAttemptTracker.TrackedCount);

            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold; i++)
            {
                SocketStuff.RecordUnauthenticatedFailure(
                    "192.0.2.50:51000", UnauthenticatedFailureKind.InvalidKey,
                    nowTick: now);
            }

            Assert.IsTrue(FailedAttemptTracker.IsRateLimited("192.0.2.50:51000", now));
            // Our reconnect loop failing outbound during the cooldown
            // must not extend it.
            long later = now + FailedAttemptTracker.RateLimitCooldownMilliseconds - 1000;
            Assert.AreEqual(0, SocketStuff.RecordUnauthenticatedFailure(
                "192.0.2.50:51000", UnauthenticatedFailureKind.InvalidKey,
                isClient: true, nowTick: later));
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited(
                "192.0.2.50:51000",
                now + FailedAttemptTracker.RateLimitCooldownMilliseconds + 1));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void ClipboardWithoutTrustedMainConnectionDoesNotCount()
    {
        Assert.IsFalse(UnauthenticatedFailurePolicy.ShouldRecord(
            UnauthenticatedFailureKind.ClipboardNoTrustedMainConnection,
            authenticated: false, isClient: false, receivedAnyBytes: true));
        // A genuine clipboard handshake failure still counts.
        Assert.IsTrue(UnauthenticatedFailurePolicy.ShouldRecord(
            UnauthenticatedFailureKind.ClipboardHandshake,
            authenticated: false, isClient: false, receivedAnyBytes: true));

        FailedAttemptTracker.ResetForTests();
        try
        {
            Assert.AreEqual(0, SocketStuff.RecordUnauthenticatedFailure(
                "192.0.2.51:51000",
                UnauthenticatedFailureKind.ClipboardNoTrustedMainConnection,
                nowTick: 20_000_000));
            Assert.AreEqual(0, FailedAttemptTracker.TrackedCount);
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void NormalizeIpCanonicalisesV4MappedAndIpv6Spellings()
    {
        Assert.AreEqual("192.0.2.1",
            FailedAttemptTracker.NormalizeIp("192.0.2.1:51234"));
        Assert.AreEqual("192.0.2.1",
            FailedAttemptTracker.NormalizeIp("[::ffff:192.0.2.1]:51234"));
        Assert.AreEqual("192.0.2.1",
            FailedAttemptTracker.NormalizeIp("::ffff:192.0.2.1"));
        Assert.AreEqual("192.0.2.1",
            FailedAttemptTracker.NormalizeIp("[0:0:0:0:0:ffff:c000:0201]:51234"));
        Assert.AreEqual("2001:db8::1",
            FailedAttemptTracker.NormalizeIp("[2001:0DB8:0000:0000:0000:0000:0000:0001]:51234"));
        Assert.AreEqual("fe80::1",
            FailedAttemptTracker.NormalizeIp("[fe80::1%12]:51234"));

        // Mapped and plain spellings aggregate into one entry, and a
        // success on either spelling clears both.
        FailedAttemptTracker.ResetForTests();
        try
        {
            long now = 20_000_000;
            Assert.AreEqual(1, FailedAttemptTracker.Record("[::ffff:192.0.2.9]:1000", now));
            Assert.AreEqual(2, FailedAttemptTracker.Record("192.0.2.9:1001", now));
            FailedAttemptTracker.Clear("::ffff:192.0.2.9");
            Assert.AreEqual(1, FailedAttemptTracker.Record("192.0.2.9:1002", now));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    // ---- Medium 4: pairing first display ----

    [TestMethod]
    public void PairingStepsDecisionUsesExistenceAndFirstRunNotVisibility()
    {
        // First run, steps created but form not yet shown (every child
        // reports Visible == false then): steps must still be placed.
        Assert.IsTrue(FrmMatrix.ShouldShowPairingSteps(
            stepsExist: true, firstRun: true));
        // Later runs / after Apply cleared FirstRun: the guide shows.
        Assert.IsFalse(FrmMatrix.ShouldShowPairingSteps(
            stepsExist: true, firstRun: false));
        Assert.IsFalse(FrmMatrix.ShouldShowPairingSteps(
            stepsExist: false, firstRun: true));
        Assert.IsFalse(FrmMatrix.ShouldShowPairingSteps(
            stepsExist: false, firstRun: false));
    }

    // ---- Medium 6: heartbeat latch + health generation ----

    [TestMethod]
    public void HeartbeatLatchIsPerProxyAndReleasesAfterFailure()
    {
        var first = new object();
        var second = new object();
        try
        {
            Assert.IsTrue(IpcHelper.TryClaimHeartbeat(first));
            // Same proxy: a loop is already running for it.
            Assert.IsFalse(IpcHelper.TryClaimHeartbeat(first));
            Assert.IsTrue(IpcHelper.IsCurrentHeartbeat(first));

            // A fresh proxy after reconnect supersedes the old loop
            // instead of being left unpinged by a one-shot latch.
            Assert.IsTrue(IpcHelper.TryClaimHeartbeat(second));
            Assert.IsFalse(IpcHelper.IsCurrentHeartbeat(first));
            Assert.IsTrue(IpcHelper.IsCurrentHeartbeat(second));

            // The superseded loop releasing must not clear the new claim.
            IpcHelper.ReleaseHeartbeat(first);
            Assert.IsTrue(IpcHelper.IsCurrentHeartbeat(second));
            Assert.IsFalse(IpcHelper.TryClaimHeartbeat(second));

            // After a failure the latch releases, so the same proxy can
            // claim a fresh loop.
            IpcHelper.ReleaseHeartbeat(second);
            Assert.IsTrue(IpcHelper.TryClaimHeartbeat(second));
        }
        finally
        {
            IpcHelper.ReleaseHeartbeat(first);
            IpcHelper.ReleaseHeartbeat(second);
        }
    }

    [TestMethod]
    public void PipeHealthStampsIgnoreStaleGenerations()
    {
        try
        {
            int firstGeneration = IpcHelper.OnPipeConnected();
            Assert.IsTrue(IpcHelper.PipeConnected);
            long connectedTick = IpcHelper.PipeConnectedTick;
            Assert.IsTrue(connectedTick > 0);

            // New child: reset advances the generation; the previous
            // child's late heartbeat/disconnect must not be attributed
            // to it.
            IpcHelper.ResetPipeHealthForNewChild();
            IpcHelper.NotePipeHeartbeat(firstGeneration);
            Assert.AreEqual(0, IpcHelper.PipeHeartbeatTick);
            IpcHelper.OnPipeDisconnected(firstGeneration);
            Assert.AreEqual(0, IpcHelper.PipeDisconnectedTick);

            int secondGeneration = IpcHelper.OnPipeConnected();
            Assert.AreNotEqual(firstGeneration, secondGeneration);
            Assert.IsTrue(IpcHelper.PipeConnected);

            // Late disconnect from the first connection does not mark
            // the current child disconnected.
            IpcHelper.OnPipeDisconnected(firstGeneration);
            Assert.IsTrue(IpcHelper.PipeConnected);
            Assert.AreEqual(0, IpcHelper.PipeDisconnectedTick);

            // Current generation heartbeat/disconnect apply.
            IpcHelper.NotePipeHeartbeat(secondGeneration);
            Assert.IsTrue(IpcHelper.PipeHeartbeatTick > 0);
            IpcHelper.OnPipeDisconnected(secondGeneration);
            Assert.IsFalse(IpcHelper.PipeConnected);
            Assert.IsTrue(IpcHelper.PipeDisconnectedTick > 0);
            Assert.AreEqual(0, IpcHelper.PipeHeartbeatTick);

            // A heartbeat after disconnect (same, now stale, generation)
            // does not resurrect the stamp.
            IpcHelper.NotePipeHeartbeat(secondGeneration);
            Assert.AreEqual(0, IpcHelper.PipeHeartbeatTick);
        }
        finally
        {
            IpcHelper.ResetPipeHealthForNewChild();
        }
    }

    // ---- Medium 7: DACL session-user fallback ----

    private const string Installer = "S-1-5-21-1000-2000-3000-1001";
    private const string OtherUser = "S-1-5-21-1000-2000-3000-1002";
    private const string ThirdUser = "S-1-5-21-1000-2000-3000-1003";

    [TestMethod]
    public void DaclFallbackNeverGrantsThirdPerson()
    {
        string exact = ServiceMode.BuildSecurityDescriptor(Installer);
        string noUserEntry = ServiceMode.BuildSecurityDescriptor(null);
        string ambiguous = "D:(A;;RPWPDTLO;;;" + Installer
            + ")(A;;RPWPDTLO;;;" + OtherUser + ")";
        string modifiedForInstaller = "D:(A;;CCLCSWRPWPDTLOCRRC;;;" + Installer + ")";
        string modifiedForOther = "D:(A;;CCLCSWRPWPDTLOCRRC;;;" + OtherUser + ")";
        string denyForOther = "D:(D;;RPWPDTLO;;;" + OtherUser + ")";

        // Supplied installer (settings window's own user) always wins.
        Assert.AreEqual(ThirdUser, ServiceMode.ResolveEffectiveUserSid(
            ThirdUser, ambiguous, Installer));
        // Exact entry preserved over the session user.
        Assert.AreEqual(Installer, ServiceMode.ResolveEffectiveUserSid(
            null, exact, ThirdUser));
        // No per-user entry (fresh install): session fallback allowed.
        Assert.AreEqual(ThirdUser, ServiceMode.ResolveEffectiveUserSid(
            null, noUserEntry, ThirdUser));
        Assert.AreEqual(ThirdUser, ServiceMode.ResolveEffectiveUserSid(
            null, null, ThirdUser));

        // Ambiguous exact entries: a third person signed in now gets
        // nothing; one of the exact-entry users is evidence enough.
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, ambiguous, ThirdUser));
        Assert.AreEqual(Installer, ServiceMode.ResolveEffectiveUserSid(
            null, ambiguous, Installer));
        Assert.AreEqual(OtherUser, ServiceMode.ResolveEffectiveUserSid(
            null, ambiguous, OtherUser));

        // Modified DACL: session user with an allow ACE is the original
        // installer; a third person is not granted, and a deny entry
        // for somebody else is still a modified DACL.
        Assert.AreEqual(Installer, ServiceMode.ResolveEffectiveUserSid(
            null, modifiedForInstaller, Installer));
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, modifiedForOther, ThirdUser));
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, denyForOther, ThirdUser));
        // A deny ACE for the session user is not installer evidence.
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, "D:(D;;RPWPDTLO;;;" + ThirdUser + ")", ThirdUser));

        // Unreadable existing DACL: "no entries" cannot be proven.
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, null, ThirdUser, existingDaclKnown: false));
        // Malformed descriptor (no DACL section): no fallback.
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, "O:SYG:BA", ThirdUser));
        // No usable session user: nothing.
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, noUserEntry, "S-1-5-18"));
    }

    [TestMethod]
    public void SystemSettingsWindowNeverSuppliesSessionUser()
    {
        // The elevated side cannot distinguish a supplied session user
        // from a supplied installer, so the SYSTEM window supplies
        // nobody and the DACL evidence rule decides instead.
        Assert.AreEqual(string.Empty,
            ServiceMode.ChooseMaintenanceUserSid("S-1-5-18", Installer));
        Assert.AreEqual(string.Empty,
            ServiceMode.ChooseMaintenanceUserSid(null, Installer));
        Assert.AreEqual(Installer,
            ServiceMode.ChooseMaintenanceUserSid(Installer, ThirdUser));
    }

    // ---- Medium 5: ButtonOK ordering ----

    [TestMethod]
    public void ApplyValidatesKeyBeforePersistingIpMappings()
    {
        var calls = new List<string>();
        bool Track(string name, bool result)
        {
            calls.Add(name);
            return result;
        }

        // Invalid key: IP mappings are never saved, key never updated.
        Assert.IsFalse(FrmMatrix.TryApplyInOrder(
            () => Track("names", true),
            () => Track("key", false),
            () => Track("ip", true),
            () => Track("update", true)));
        CollectionAssert.AreEqual(new[] { "names", "key" }, calls);

        // Invalid machine names: nothing else runs either.
        calls.Clear();
        Assert.IsFalse(FrmMatrix.TryApplyInOrder(
            () => Track("names", false),
            () => Track("key", true),
            () => Track("ip", true),
            () => Track("update", true)));
        CollectionAssert.AreEqual(new[] { "names" }, calls);

        // All valid: strict validation-then-persist order.
        calls.Clear();
        Assert.IsTrue(FrmMatrix.TryApplyInOrder(
            () => Track("names", true),
            () => Track("key", true),
            () => Track("ip", true),
            () => Track("update", true)));
        CollectionAssert.AreEqual(
            new[] { "names", "key", "ip", "update" }, calls);
    }
}
