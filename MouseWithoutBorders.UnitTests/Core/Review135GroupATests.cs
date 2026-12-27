// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

// Regression tests for the v1.3.5 review, group A (service/security):
// single-instance mutex owner squatting, fast-exit child identity,
// DACL installer-evidence strictness, and install capture/rollback.
[TestClass]
public sealed class Review135GroupATests
{
    private const string Installer = "S-1-5-21-1000-2000-3000-1001";
    private const string OtherUser = "S-1-5-21-1000-2000-3000-1002";
    private const string SessionUser = "S-1-5-21-1000-2000-3000-1003";

    // ---- Item 2: mutex owner is the creator, not the holder ----

    [TestMethod]
    public void HeldMutexOwnerTrustIsNotSecondInstanceEvidence()
    {
        // A squatter that acquired the hold after a legitimate
        // SYSTEM/user copy created the name: owner still reads trusted,
        // but with no peer process this copy (e.g. the SYSTEM winlogon
        // instance) must continue, not exit and leave the lock screen
        // uncovered.
        Assert.IsFalse(MachineStuff.IsSecondInstanceWhenMutexHeld(
            peerRunning: false, ownerTrusted: true));
        Assert.IsFalse(MachineStuff.IsSecondInstanceWhenMutexHeld(
            peerRunning: false, ownerTrusted: false));

        // A verified peer on the desktop is a genuine second instance,
        // whoever created the named object.
        Assert.IsTrue(MachineStuff.IsSecondInstanceWhenMutexHeld(
            peerRunning: true, ownerTrusted: true));
        Assert.IsTrue(MachineStuff.IsSecondInstanceWhenMutexHeld(
            peerRunning: true, ownerTrusted: false));
    }

    // ---- Item 5: fast-exit ghost record / recycled PID ----

    [TestMethod]
    public void KillByPidRefusesUnknownOrMismatchedStartTicks()
    {
        // Unknown identity (the fast-exit ghost record): never kill by
        // PID, whatever process now owns it.
        Assert.IsFalse(ServiceHost.MayKillChildByPid(0, 638_000_000_000_000_000));
        Assert.IsFalse(ServiceHost.MayKillChildByPid(0, 0));

        // Recycled PID: start ticks differ from the recorded child.
        Assert.IsFalse(ServiceHost.MayKillChildByPid(
            638_000_000_000_000_000, 638_000_000_100_000_000));
        Assert.IsFalse(ServiceHost.MayKillChildByPid(
            638_000_000_000_000_000, 0));

        // Same process: exact tick match may be terminated.
        Assert.IsTrue(ServiceHost.MayKillChildByPid(
            638_000_000_000_000_000, 638_000_000_000_000_000));
    }

    // ---- Item 6: DACL evidence ACE must be installer-shaped ----

    [TestMethod]
    public void DaclEvidenceRequiresInstallingUserShapedAce()
    {
        // Another user's broadened entry makes extraction fail and
        // blocks the fresh-install fallback, so only genuine installer
        // evidence for the session user may grant them access.
        string otherModified = "(A;;CCLCSWRPWPDTLOCRRC;;;" + OtherUser + ")";

        string Resolve(string sessionAce) => ServiceMode.ResolveEffectiveUserSid(
            null, "D:" + sessionAce + otherModified, SessionUser);

        // Query-only / partial rights someone else may have added for
        // the session user are not installer evidence.
        Assert.IsNull(Resolve("(A;;LO;;;" + SessionUser + ")"));
        Assert.IsNull(Resolve("(A;;RPWP;;;" + SessionUser + ")"));
        Assert.IsNull(Resolve("(A;;RPWPDT;;;" + SessionUser + ")"));
        // Boundary coincidence: codes are CR/PW/DT/LO, not RP+WP.
        Assert.IsNull(Resolve("(A;;CRPWDTLO;;;" + SessionUser + ")"));
        // Duplicated or malformed rights codes.
        Assert.IsNull(Resolve("(A;;RPRPWPDTLO;;;" + SessionUser + ")"));
        Assert.IsNull(Resolve("(A;;RPWPDTLOX;;;" + SessionUser + ")"));

        // Object/conditional/inherited/GUID shapes are not the plain
        // allow ACE the installer writes, even with the full rights.
        Assert.IsNull(Resolve("(OA;;RPWPDTLO;;;" + SessionUser + ")"));
        Assert.IsNull(Resolve(
            "(XA;;RPWPDTLO;;;" + SessionUser + ";(WIN://SYSAPPID))"));
        Assert.IsNull(Resolve("(A;ID;RPWPDTLO;;;" + SessionUser + ")"));
        Assert.IsNull(Resolve(
            "(A;;RPWPDTLO;{12345678-1234-1234-1234-123456789012};;"
            + SessionUser + ")"));
        Assert.IsNull(Resolve(
            "(A;;RPWPDTLO;;{12345678-1234-1234-1234-123456789012};"
            + SessionUser + ")"));
        // A deny ACE is never evidence.
        Assert.IsNull(Resolve("(D;;RPWPDTLO;;;" + SessionUser + ")"));

        // A broadened installer entry (superset of RP+WP+DT+LO, plain
        // allow shape) still identifies the session user as installer.
        Assert.AreEqual(SessionUser, Resolve(
            "(A;;CCLCSWRPWPDTLOCRRC;;;" + SessionUser + ")"));
        // Rights order may be canonicalised by Windows.
        Assert.AreEqual(SessionUser, Resolve(
            "(A;;LODTWPRPCC;;;" + SessionUser + ")"));

        // One of several exact entries: extraction is ambiguous, the
        // exact session entry is evidence.
        Assert.AreEqual(SessionUser, ServiceMode.ResolveEffectiveUserSid(
            null,
            "D:(A;;RPWPDTLO;;;" + Installer + ")(A;;RPWPDTLO;;;"
                + SessionUser + ")",
            SessionUser));
        // ...but a third person with no entry gets nothing.
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null,
            "D:(A;;RPWPDTLO;;;" + Installer + ")(A;;RPWPDTLO;;;"
                + OtherUser + ")",
            SessionUser));
    }

    // ---- Item 7: incomplete prior capture aborts before changes ----

    [TestMethod]
    public void RepairRequiresCompletePriorCapture()
    {
        const string binaryPath =
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --service --prefs "
            + "\"C:\\MWB\\MouseWithoutBorders.prefs.json\"";
        const string dacl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)";

        // Repair/reinstall: both captures are required.
        Assert.IsTrue(ServiceHost.HasCompletePriorInstallCapture(
            created: false, binaryPath, dacl));
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            created: false, null, dacl));
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            created: false, binaryPath, null));
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            created: false, string.Empty, string.Empty));
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            created: false, "  ", dacl));
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            created: false, binaryPath, "  "));

        // Fresh install: no prior state exists to capture.
        Assert.IsTrue(ServiceHost.HasCompletePriorInstallCapture(
            created: true, null, null));
    }

    // 1.3.6 P2: transient SCM query failure (retry may help) is
    // distinguished from a malformed prior registration/DACL (only
    // uninstall + install helps), so repair guidance is not a loop.
    [TestMethod]
    public void PriorCaptureClassificationDistinguishesUnreadableFromMalformed()
    {
        const string binaryPath =
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --service --prefs "
            + "\"C:\\MWB\\MouseWithoutBorders.prefs.json\"";
        const string dacl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)";

        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.Complete,
            ServiceHost.ClassifyPriorInstallCapture(true, null, null));
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.Complete,
            ServiceHost.ClassifyPriorInstallCapture(false, binaryPath, dacl));
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.RegistrationUnreadable,
            ServiceHost.ClassifyPriorInstallCapture(false, null, dacl));
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.RegistrationUnreadable,
            ServiceHost.ClassifyPriorInstallCapture(false, "  ", dacl));
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.RegistrationMalformed,
            ServiceHost.ClassifyPriorInstallCapture(false, "garbage", dacl));
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.SecurityDescriptorUnreadable,
            ServiceHost.ClassifyPriorInstallCapture(false, binaryPath, null));
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.SecurityDescriptorUnreadable,
            ServiceHost.ClassifyPriorInstallCapture(false, binaryPath, "  "));
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.SecurityDescriptorMalformed,
            ServiceHost.ClassifyPriorInstallCapture(
                false, binaryPath, "not an sddl"));
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.SecurityDescriptorMalformed,
            ServiceHost.ClassifyPriorInstallCapture(false, binaryPath, "O:SYG:BA"));

        // Registration is judged before the descriptor, so a doubly
        // broken capture reports the registration first.
        Assert.AreEqual(
            ServiceHost.PriorInstallCaptureStatus.RegistrationMalformed,
            ServiceHost.ClassifyPriorInstallCapture(false, "garbage", null));
    }

    // ---- G3: rollback flag with unknown prior value ----

    [TestMethod]
    public void RollbackFlagKeepsTrueWhenRestartingPriorService()
    {
        // Known prior values are restored exactly, whatever the rest.
        Assert.AreEqual(true, ServiceHost.RollbackUseServiceValue(
            priorUseService: true, wasRunning: false, prefsPathChanged: true));
        Assert.AreEqual(false, ServiceHost.RollbackUseServiceValue(
            priorUseService: false, wasRunning: true, prefsPathChanged: false));

        // Unknown prior, prior service running on the same preferences:
        // leave the true this install wrote, matching the rollback
        // restart (writing false would make the restarted monitor stop
        // itself and uncover the lock screen).
        Assert.IsNull(ServiceHost.RollbackUseServiceValue(
            priorUseService: null, wasRunning: true, prefsPathChanged: false));

        // Unknown prior otherwise: undo to false so a failed install
        // does not leave service mode enabled.
        Assert.AreEqual(false, ServiceHost.RollbackUseServiceValue(
            priorUseService: null, wasRunning: true, prefsPathChanged: true));
        Assert.AreEqual(false, ServiceHost.RollbackUseServiceValue(
            priorUseService: null, wasRunning: false, prefsPathChanged: false));
        Assert.AreEqual(false, ServiceHost.RollbackUseServiceValue(
            priorUseService: null, wasRunning: false, prefsPathChanged: true));

        // The G3 scenario end to end: the rollback plan restarts the
        // prior service, and the flag decision keeps it enabled.
        var steps = ServiceHost.PlanInstallRollback(
            created: false, configChanged: true, registryWritten: true,
            flagWritten: true, prefsGranted: true, prefsPathChanged: false,
            wasRunning: true, hasPriorBinaryPath: true, hasPriorDacl: true);
        Assert.IsTrue(steps.HasFlag(InstallRollbackSteps.RestartService));
        Assert.IsTrue(steps.HasFlag(InstallRollbackSteps.RestoreUseServiceFlag));
        Assert.IsNull(ServiceHost.RollbackUseServiceValue(
            priorUseService: null, wasRunning: true, prefsPathChanged: false));
    }

    // ---- High 1: peer argv alone must not suppress winlogon ----

    [TestMethod]
    public void PeerVerificationRequiresTokenAndPrefs()
    {
        const string exe = @"C:\MWB\MouseWithoutBorders.exe";
        const string prefs = @"C:\MWB\MouseWithoutBorders.prefs.json";
        const string otherPrefs = @"D:\Other\MouseWithoutBorders.prefs.json";
        const string system = "S-1-5-18";

        bool Peer(string[] args, string desktop, string token,
            string ownPrefs = prefs) =>
            MachineStuff.IsVerifiedPeerInstance(
                args, desktop, exe, ownPrefs, prefs, token, Installer);

        // Forged winlogon/Screen-saver argv with a user (or unreadable)
        // token is not a peer; only LocalSystem serves those desktops.
        Assert.IsFalse(Peer(
            new[] { exe, "winlogon", "--prefs", prefs }, "winlogon", Installer));
        Assert.IsFalse(Peer(
            new[] { exe, "winlogon", "--prefs", prefs }, "winlogon", OtherUser));
        Assert.IsFalse(Peer(
            new[] { exe, "winlogon", "--prefs", prefs }, "winlogon", null!));
        Assert.IsTrue(Peer(
            new[] { exe, "winlogon", "--prefs", prefs }, "winlogon", system));
        Assert.IsFalse(Peer(
            new[] { exe, "Screen-saver", "--prefs", prefs },
            "Screen-saver", Installer));
        Assert.IsTrue(Peer(
            new[] { exe, "Screen-saver", "--prefs", prefs },
            "Screen-saver", system));

        // Default desktop: SYSTEM or this user's own copy, never
        // another user's copy or an unreadable token.
        Assert.IsTrue(Peer(new[] { exe, "default", "--prefs", prefs },
            "default", system));
        Assert.IsTrue(Peer(new[] { exe, "default", "--prefs", prefs },
            "default", Installer));
        Assert.IsTrue(Peer(new[] { exe }, "default", Installer));
        Assert.IsFalse(Peer(new[] { exe, "default", "--prefs", prefs },
            "default", OtherUser));
        Assert.IsFalse(Peer(new[] { exe }, "default", null!));

        // Preferences must match this instance; no --prefs normalises
        // to the default prefs file beside the executable.
        Assert.IsFalse(Peer(
            new[] { exe, "winlogon", "--prefs", otherPrefs },
            "winlogon", system));
        Assert.IsTrue(Peer(
            new[] { exe, "winlogon", "--prefs=" + prefs }, "winlogon", system));
        Assert.IsFalse(Peer(
            new[] { exe, "winlogon" }, "winlogon", system, ownPrefs: otherPrefs));
        Assert.IsTrue(Peer(
            new[] { exe, "winlogon", "--prefs", otherPrefs },
            "winlogon", system, ownPrefs: otherPrefs));
        // First --prefs wins, as the entry point reads it.
        Assert.IsFalse(Peer(
            new[] { exe, "winlogon", "--prefs", otherPrefs, "--prefs", prefs },
            "winlogon", system));

        // Auxiliary invocations, another executable and another
        // desktop are never peers, whatever the token.
        Assert.IsFalse(Peer(
            new[] { exe, "--service", "--prefs", prefs }, "default", system));
        Assert.IsFalse(Peer(
            new[] { exe, "--mwb-launch-installed", "123", "456" },
            "default", Installer));
        Assert.IsFalse(Peer(
            new[] { @"C:\Else\MouseWithoutBorders.exe", "winlogon",
                "--prefs", prefs },
            "winlogon", system));
        Assert.IsFalse(Peer(
            new[] { exe, "default", "--prefs", prefs }, "winlogon", system));
    }

    // ---- Medium 2: hung recovery identity with unknown ticks ----

    [TestMethod]
    public void HungChildIdentityFailsClosedWithoutTicksOrHandle()
    {
        Assert.AreEqual(HungChildIdentity.VerifiedByStartTicks,
            ServiceHost.ClassifyHungChildIdentity(123, false, false));
        Assert.AreEqual(HungChildIdentity.VerifiedByRetainedHandle,
            ServiceHost.ClassifyHungChildIdentity(0, true, false));
        Assert.AreEqual(HungChildIdentity.VerifiedByRetainedHandle,
            ServiceHost.ClassifyHungChildIdentity(0, false, true));
        // Neither ticks nor a retained handle: the PID may be
        // recycled, so hung recovery must skip it (fail closed).
        Assert.AreEqual(HungChildIdentity.Unverifiable,
            ServiceHost.ClassifyHungChildIdentity(0, false, false));

        // Only a confirmed exit removes the record.
        Assert.IsTrue(ServiceHost.ShouldRetainChildAfterKillAttempt(false));
        Assert.IsFalse(ServiceHost.ShouldRetainChildAfterKillAttempt(true));
    }

    // ---- Medium 3: deny ACEs and empty DACL ----

    [TestMethod]
    public void DaclDenyBlocksExtractionAndEvidenceFallback()
    {
        string exact = "(A;;RPWPDTLO;;;" + Installer + ")";
        string broadened = "(A;;CCLCSWRPWPDTLOCRRC;;;" + Installer + ")";

        // Allow+deny for the candidate (plain, object and conditional
        // deny): extraction and the evidence fallback both refuse.
        foreach (string deny in new[]
        {
            "(D;;RPWPDTLO;;;" + Installer + ")",
            "(OD;;RPWPDTLO;;;" + Installer + ")",
            "(XD;;RPWPDTLO;;;" + Installer + ";(WIN://SYSAPPID))",
            "(D;;;;;;" + Installer + ")",
        })
        {
            Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
                "D:" + exact + deny), deny);
            Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
                null, "D:" + exact + deny, Installer), deny);
            Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
                null, "D:" + broadened + deny, Installer), deny);
        }

        // A deny for somebody else does not block the candidate.
        Assert.AreEqual(Installer,
            ServiceMode.ExtractUserSidFromSecurityDescriptor(
                "D:" + exact + "(D;;RPWPDTLO;;;" + OtherUser + ")"));

        // Ambiguous exact entries with a deny for one of them: the
        // denied user gets nothing, the other is still evidence.
        string ambiguousDenied = "D:" + exact
            + "(A;;RPWPDTLO;;;" + OtherUser + ")"
            + "(D;;RPWPDTLO;;;" + Installer + ")";
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, ambiguousDenied, Installer));
        Assert.AreEqual(OtherUser, ServiceMode.ResolveEffectiveUserSid(
            null, ambiguousDenied, OtherUser));

        // An unparseable/truncated deny tail could hide a deny for
        // the candidate: fail closed on both routes.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:" + exact + "(D;;RP)"));
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, "D:" + exact + "(D;;RP)", Installer));
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:" + exact + "(D;;RPWPDTLO;;;"));
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, "D:" + exact + "(D;;RPWPDTLO;;;", Installer));
    }

    [TestMethod]
    public void EmptyExistingDaclDoesNotTakeFreshInstallFallback()
    {
        // Fresh install (no existing service): null descriptor.
        Assert.AreEqual(SessionUser, ServiceMode.ResolveEffectiveUserSid(
            null, null, SessionUser));

        // Existing service with an emptied DACL: no no-entry fallback.
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, "D:", SessionUser));
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, "D:P", SessionUser));
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, string.Empty, SessionUser));
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, "  ", SessionUser));
        Assert.IsNull(ServiceMode.ResolveEffectiveUserSid(
            null, "O:SYG:BAD:", SessionUser));

        // Existing DACL with its ordinary entries but no per-user
        // entry keeps the established fallback.
        Assert.AreEqual(SessionUser, ServiceMode.ResolveEffectiveUserSid(
            null, "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)", SessionUser));
    }

    // ---- Medium 4: prefs change three-state + parseable capture ----

    [TestMethod]
    public void PrefsPathChangeIsThreeStateAndUnknownActsAsSame()
    {
        const string prefs = @"C:\MWB\MouseWithoutBorders.prefs.json";
        string Binary(string prefsPath) =>
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --service --prefs \""
            + prefsPath + "\"";

        Assert.AreEqual(PrefsPathChange.Same,
            ServiceHost.ClassifyPrefsPathChange(Binary(prefs), prefs));
        Assert.AreEqual(PrefsPathChange.Changed,
            ServiceHost.ClassifyPrefsPathChange(
                Binary(@"D:\Other\MouseWithoutBorders.prefs.json"), prefs));

        // Unparseable prior registrations are Unknown, never Changed.
        foreach (string? prior in new[]
        {
            null,
            string.Empty,
            "garbage",
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --service",
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --service --prefs \""
                + prefs + "\" --prefs \"" + prefs + "\"",
            "C:\\Program Files\\MWB\\MouseWithoutBorders.exe --service "
                + "--prefs \"" + prefs + "\"",
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --service --prefs "
                + "relative\\MouseWithoutBorders.prefs.json",
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --service --prefs \""
                + prefs + "\" extra",
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --prefs \"" + prefs + "\"",
        })
        {
            Assert.AreEqual(PrefsPathChange.Unknown,
                ServiceHost.ClassifyPrefsPathChange(prior, prefs),
                prior ?? "(null)");
        }

        // Unknown rollback behaviour matches Same: no grant revoke,
        // and the flag is kept for a restarted prior service.
        var unknownSteps = ServiceHost.PlanInstallRollback(
            created: false, configChanged: true, registryWritten: true,
            flagWritten: true, prefsGranted: true,
            prefsPathChange: PrefsPathChange.Unknown, wasRunning: true,
            hasPriorBinaryPath: true, hasPriorDacl: true);
        Assert.IsFalse(unknownSteps.HasFlag(
            InstallRollbackSteps.RevokePrefsGrant));
        Assert.IsTrue(ServiceHost.PlanInstallRollback(
                false, true, false, false, true, PrefsPathChange.Changed,
                false, true, true)
            .HasFlag(InstallRollbackSteps.RevokePrefsGrant));
        Assert.IsNull(ServiceHost.RollbackUseServiceValue(
            null, wasRunning: true, PrefsPathChange.Unknown));
        Assert.AreEqual(false, ServiceHost.RollbackUseServiceValue(
            null, wasRunning: true, PrefsPathChange.Changed));
    }

    [TestMethod]
    public void PriorCaptureMustParseAndConvert()
    {
        const string binaryPath =
            "\"C:\\MWB\\MouseWithoutBorders.exe\" --service --prefs "
            + "\"C:\\MWB\\MouseWithoutBorders.prefs.json\"";
        const string dacl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)";

        Assert.IsTrue(ServiceHost.HasCompletePriorInstallCapture(
            created: false, binaryPath, dacl));
        // Binary without --prefs / with a relative prefs / garbage.
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            false, "\"C:\\MWB\\MouseWithoutBorders.exe\" --service", dacl));
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            false, "garbage", dacl));
        // DACL that does not convert or has no DACL section.
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            false, binaryPath, "not an sddl"));
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            false, binaryPath, "O:SYG:BA"));
        Assert.IsFalse(ServiceHost.HasCompletePriorInstallCapture(
            false, binaryPath, "D:(A;;;"));
        Assert.IsFalse(ServiceMode.HasDaclSection("O:SYG:BA"));
        Assert.IsTrue(ServiceMode.HasDaclSection("O:SYG:BAD:P"));
    }

    // ---- Stability 4/5: stop path and kill confirmation ----

    [TestMethod]
    public void StopPathFallsBackAndAdvancesCheckpoint()
    {
        // Exclusion collection throwing must not abort the kill path.
        string? logged = null;
        var excluded = ServiceHost.ResolveMaintenanceExclusions(
            () => throw new InvalidOperationException("scan failed"),
            message => logged = message);
        Assert.AreEqual(0, excluded.Count);
        Assert.IsNotNull(logged);
        Assert.AreEqual(2, ServiceHost.ResolveMaintenanceExclusions(
            () => new HashSet<int> { 1, 2 }, null).Count);
        Assert.AreEqual(0, ServiceHost.ResolveMaintenanceExclusions(
            null, null).Count);

        // One entry deadline shared by collection, kills and waits.
        Assert.AreEqual(6000L,
            ServiceHost.RemainingStopWaitMilliseconds(10_000, 4_000));
        Assert.AreEqual(0L,
            ServiceHost.RemainingStopWaitMilliseconds(10_000, 12_000));

        // Checkpoint cadence on the long stop path.
        Assert.IsTrue(ServiceHost.ShouldAdvanceStopCheckpoint(0, 1_000));
        Assert.IsFalse(ServiceHost.ShouldAdvanceStopCheckpoint(1_000, 2_999));
        Assert.IsTrue(ServiceHost.ShouldAdvanceStopCheckpoint(1_000, 3_000));
    }

    [TestMethod]
    public void KillFallbackAndRetainedRelaunchBlock()
    {
        // Native kill failure falls back to Process handle, then PID;
        // with neither, nothing unverifiable is terminated.
        Assert.AreEqual(KillFallback.None,
            ServiceHost.NextKillFallback(false, true, true));
        Assert.AreEqual(KillFallback.ProcessHandle,
            ServiceHost.NextKillFallback(true, true, true));
        Assert.AreEqual(KillFallback.ProcessHandle,
            ServiceHost.NextKillFallback(true, true, false));
        Assert.AreEqual(KillFallback.ProcessId,
            ServiceHost.NextKillFallback(true, false, true));
        Assert.AreEqual(KillFallback.None,
            ServiceHost.NextKillFallback(true, false, false));

        // A retained live child blocks relaunch on its desktop only.
        var retained = new List<(string Desktop, bool IsAlive)>
        {
            ("winlogon", true),
            ("default", false),
        };
        Assert.IsTrue(ServiceHost.ShouldBlockRelaunchForRetainedChild(
            retained, "winlogon"));
        Assert.IsFalse(ServiceHost.ShouldBlockRelaunchForRetainedChild(
            retained, "default"));
        Assert.IsFalse(ServiceHost.ShouldBlockRelaunchForRetainedChild(
            retained, "Screen-saver"));
        Assert.IsFalse(ServiceHost.ShouldBlockRelaunchForRetainedChild(
            null, "winlogon"));
    }
}
