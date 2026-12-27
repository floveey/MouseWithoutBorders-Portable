// Licensed under the MIT license.
using System.Text.Json;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

[TestClass]
public sealed class ServiceModeTests
{
    private const string Exe = @"C:\Program Files\Mouse Without Borders\MouseWithoutBorders.exe";
    private const string Prefs = @"C:\Users\测试 User\MouseWithoutBorders.prefs.json";

    [TestMethod]
    public void ServiceBinaryPathQuotesPathsAndRoundTrips()
    {
        string commandLine = ServiceMode.BuildServiceBinaryPath(Exe, Prefs);

        Assert.AreEqual(
            "\"" + Exe + "\" --service --prefs \"" + Prefs + "\"",
            commandLine);
        Assert.AreEqual(Exe, ServiceMode.GetExecutableFromCommandLine(commandLine));
        Assert.AreEqual(Prefs, ServiceMode.GetPrefsFromCommandLine(commandLine));
        Assert.IsTrue(ServiceMode.IsThisInstallation(commandLine, Exe));
        Assert.IsFalse(ServiceMode.IsThisInstallation(commandLine, @"C:\Other\MouseWithoutBorders.exe"));
    }

    [TestMethod]
    public void ChildCommandLineKeepsDesktopFirstAndPrefsOverride()
    {
        string commandLine = ServiceMode.BuildChildCommandLine(Exe, "winlogon", Prefs);

        Assert.AreEqual("\"" + Exe + "\" \"winlogon\" --prefs \"" + Prefs + "\"", commandLine);
        Assert.AreEqual(Prefs, ServiceMode.GetPrefsFromCommandLine(commandLine));
    }

    [TestMethod]
    public void ArgumentParsingHandlesEqualsAndMissingValues()
    {
        Assert.IsTrue(ServiceMode.TryGetArgumentValue(
            new[] { "MouseWithoutBorders.exe", "--prefs", Prefs }, "--prefs", out string spaced));
        Assert.AreEqual(Prefs, spaced);
        Assert.IsTrue(ServiceMode.TryGetArgumentValue(
            new[] { "MouseWithoutBorders.exe", "--prefs=" + Prefs }, "--prefs", out string equals));
        Assert.AreEqual(Prefs, equals);
        Assert.IsFalse(ServiceMode.TryGetArgumentValue(
            new[] { "MouseWithoutBorders.exe", "--prefs" }, "--prefs", out _));
        Assert.IsTrue(ServiceMode.IsServiceInvocation(
            new[] { "MouseWithoutBorders.exe", "--service", "--prefs", Prefs }));
        Assert.IsTrue(ServiceMode.IsMaintenanceInvocation(
            new[] { "MouseWithoutBorders.exe", "--service-status" }));
    }

    [TestMethod]
    public void PathsEqualIsCaseInsensitiveAndRejectsEmpty()
    {
        Assert.IsTrue(ServiceMode.PathsEqual(Prefs, Prefs.ToUpperInvariant()));
        Assert.IsFalse(ServiceMode.PathsEqual(Prefs, null));
        Assert.IsFalse(ServiceMode.PathsEqual(null, Prefs));
        Assert.IsFalse(ServiceMode.PathsEqual(Prefs, @"C:\Users\Other\MouseWithoutBorders.prefs.json"));
    }

    [TestMethod]
    public void SecurityDescriptorGrantsInstallingUserStartAndStop()
    {
        const string sid = "S-1-5-21-1000-2000-3000-1001";
        string descriptor = ServiceMode.BuildSecurityDescriptor(sid);

        StringAssert.Contains(descriptor, "(A;;RPWPDTLO;;;" + sid + ")");
        StringAssert.Contains(descriptor, ";;;SY)");
        StringAssert.Contains(descriptor, ";;;BA)");
        Assert.IsFalse(ServiceMode.BuildSecurityDescriptor(null).Contains(sid, StringComparison.Ordinal));
    }

    [TestMethod]
    public void ServiceModeDefaultsOff()
    {
        var properties = new MouseWithoutBordersProperties();
        Assert.IsFalse(properties.UseService);
        Assert.AreNotEqual("PowerToys.MWB.Service", ServiceMode.ServiceName);
    }

    [TestMethod]
    public void ReadUseServiceAcceptsBoolAndWrappedBool()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mwb-service-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "MouseWithoutBorders.prefs.json");
            File.WriteAllText(path, """{"properties":{"UseService":true}}""");
            Assert.IsTrue(ServiceHost.ReadUseService(path));

            File.WriteAllText(path, """{"properties":{"UseService":{"value":true}}}""");
            Assert.IsTrue(ServiceHost.ReadUseService(path));

            File.WriteAllText(path, """{"properties":{"UseService":false}}""");
            Assert.IsFalse(ServiceHost.ReadUseService(path));

            File.WriteAllText(path, """{"properties":{}}""");
            Assert.IsFalse(ServiceHost.ReadUseService(path));

            File.WriteAllText(path, "not json");
            Assert.IsFalse(ServiceHost.ReadUseService(path));
            Assert.IsFalse(ServiceHost.ReadUseService(Path.Combine(directory, "missing.json")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void ServiceRestartNeverTerminatesServiceWinlogonOrUnknownProcesses()
    {
        const int me = 100;
        string quotedExe = "\"" + Exe + "\"";

        // Protected: the service host, maintenance commands, the clipboard helper
        // and the winlogon instance are the same executable by name.
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, me, quotedExe + " --service --prefs \"" + Prefs + "\""));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, me, quotedExe + " \"winlogon\" --prefs \"" + Prefs + "\""));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, me, quotedExe + " winlogon --prefs \"" + Prefs + "\""));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, me, quotedExe + " --uninstall-service --prefs \"" + Prefs + "\""));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, me, quotedExe + " --mwb-clipboard-helper"));

        // Fail-closed: self, unknown and unparseable command lines.
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(me, me, quotedExe + " default"));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(101, me, null));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(101, me, string.Empty));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(101, me, quotedExe + " \"default"));

        // Stale desktop/interactive instances may be terminated and relaunched.
        Assert.IsTrue(ServiceMode.ShouldTerminateOnServiceRestart(
            101, me, quotedExe + " \"default\" --prefs \"" + Prefs + "\""));
        Assert.IsTrue(ServiceMode.ShouldTerminateOnServiceRestart(101, me, quotedExe));
        Assert.IsTrue(ServiceMode.ShouldTerminateOnServiceRestart(
            101, me, quotedExe + " --prefs \"" + Prefs + "\""));
        // A preferences value that happens to read "winlogon" is not a desktop.
        Assert.IsTrue(ServiceMode.ShouldTerminateOnServiceRestart(
            101, me, quotedExe + " --prefs winlogon"));
    }

    [TestMethod]
    public void DesktopNameWhitelistRejectsCommandLineInjection()
    {
        Assert.IsTrue(ServiceMode.TryNormalizeDesktopName("winlogon", out string winlogon));
        Assert.AreEqual("winlogon", winlogon);
        Assert.IsTrue(ServiceMode.TryNormalizeDesktopName("Screen-saver", out _));
        Assert.IsTrue(ServiceMode.TryNormalizeDesktopName("Desktop 2", out string custom));
        Assert.AreEqual("Desktop 2", custom);

        Assert.IsFalse(ServiceMode.TryNormalizeDesktopName(null, out _));
        Assert.IsFalse(ServiceMode.TryNormalizeDesktopName("  ", out _));
        Assert.IsFalse(ServiceMode.TryNormalizeDesktopName("--uninstall-service", out _));
        Assert.IsFalse(ServiceMode.TryNormalizeDesktopName(
            "winlogon --prefs C:\\evil\\MouseWithoutBorders.prefs.json", out _));
        Assert.IsFalse(ServiceMode.TryNormalizeDesktopName("default\" --service", out _));
        Assert.IsFalse(ServiceMode.TryNormalizeDesktopName("winsta0\\winlogon", out _));
        Assert.IsFalse(ServiceMode.TryNormalizeDesktopName(new string('a', 65), out _));

        // A desktop name with a space stays exactly one quoted argument.
        string commandLine = ServiceMode.BuildChildCommandLine(Exe, "Desktop 2", Prefs);
        Assert.IsTrue(ServiceMode.TryParseCommandLineArguments(commandLine, out var arguments));
        Assert.AreEqual(4, arguments.Count);
        Assert.AreEqual("Desktop 2", arguments[1]);
        Assert.AreEqual(Prefs, arguments[3]);
    }

    [TestMethod]
    public void QuoteArgumentRoundTripsQuotesAndTrailingBackslashes()
    {
        string commandLine = ServiceMode.QuoteArgument(Exe) + " "
            + ServiceMode.QuoteArgument("C:\\folder with space\\") + " "
            + ServiceMode.QuoteArgument("a\"b");
        Assert.IsTrue(ServiceMode.TryParseCommandLineArguments(commandLine, out var arguments));
        Assert.AreEqual(Exe, arguments[0]);
        Assert.AreEqual("C:\\folder with space\\", arguments[1]);
        Assert.AreEqual("a\"b", arguments[2]);
    }

    [TestMethod]
    public void UserSidValidationRejectsPrivilegedAndInjectedSids()
    {
        Assert.IsTrue(ServiceMode.IsValidUserSid("S-1-5-21-1000-2000-3000-1001"));
        Assert.IsTrue(ServiceMode.IsValidUserSid("S-1-12-1-1000-2000-3000-4000"));

        Assert.IsFalse(ServiceMode.IsValidUserSid(null));
        Assert.IsFalse(ServiceMode.IsValidUserSid(string.Empty));
        Assert.IsFalse(ServiceMode.IsValidUserSid("S-1-5-18")); // SYSTEM
        Assert.IsFalse(ServiceMode.IsValidUserSid("S-1-5-32-544")); // Administrators
        Assert.IsFalse(ServiceMode.IsValidUserSid("S-1-1-0")); // Everyone
        Assert.IsFalse(ServiceMode.IsValidUserSid("S-1-5-21-1000-2000-3000-0"));
        Assert.IsFalse(ServiceMode.IsValidUserSid("S-1-5-21-1000-2000-3000-1001)(A;;GA;;;WD"));
        Assert.IsFalse(ServiceMode.IsValidUserSid(" S-1-5-21-1000-2000-3000-1001"));

        string injected = ServiceMode.BuildSecurityDescriptor(
            "S-1-5-21-1000-2000-3000-1001)(A;;GA;;;WD");
        Assert.IsFalse(injected.Contains("GA", StringComparison.Ordinal));
        Assert.IsFalse(injected.Contains("1001", StringComparison.Ordinal));
    }

    [TestMethod]
    public void PrefsPathValidationRejectsUnsafeElevatedTargets()
    {
        const string windows = @"C:\Windows";
        Assert.IsTrue(ServiceMode.TryValidatePrefsPath(Prefs, windows, out string normalized));
        Assert.AreEqual(Prefs, normalized);
        Assert.IsTrue(ServiceMode.TryValidatePrefsPath(
            @"D:\Portable Apps\MouseWithoutBorders.prefs.json", windows, out _));

        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(null, windows, out _));
        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(
            "MouseWithoutBorders.prefs.json", windows, out _));
        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(
            @"\\server\share\MouseWithoutBorders.prefs.json", windows, out _));
        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(
            @"C:\MouseWithoutBorders.prefs.json", windows, out _));
        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(
            @"C:\Windows\System32\MouseWithoutBorders.prefs.json", windows, out _));
        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(
            @"C:\Users\x\..\..\Windows\MouseWithoutBorders.prefs.json", windows, out _));
        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(
            @"C:\Users\x\settings.json", windows, out _));
        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(
            "C:\\Users\\x\\MouseWithoutBorders.prefs.json\" --user-sid S-1-1-0", windows, out _));
        Assert.IsFalse(ServiceMode.TryValidatePrefsPath(
            @"C:\Users\x\MouseWithoutBorders.prefs.json:evil", windows, out _));
    }

    [TestMethod]
    public void ServiceChildCommandLineMatchesOnlyLaunchedInstances()
    {
        string child = ServiceMode.BuildChildCommandLine(Exe, "winlogon", Prefs);
        Assert.IsTrue(ServiceMode.IsServiceChildCommandLine(child, Exe, Prefs));
        Assert.IsTrue(ServiceMode.IsServiceChildCommandLine(child, Exe, null));
        Assert.IsTrue(ServiceMode.IsServiceChildCommandLine(
            ServiceMode.BuildChildCommandLine(Exe, "default", Prefs), Exe, Prefs));

        // The interactive copy has no desktop argument and is never a child.
        Assert.IsFalse(ServiceMode.IsServiceChildCommandLine(
            "\"" + Exe + "\" --prefs \"" + Prefs + "\"", Exe, Prefs));
        Assert.IsFalse(ServiceMode.IsServiceChildCommandLine(
            child, @"C:\Other\MouseWithoutBorders.exe", Prefs));
        Assert.IsFalse(ServiceMode.IsServiceChildCommandLine(
            child, Exe, @"C:\Users\Other\MouseWithoutBorders.prefs.json"));
        Assert.IsFalse(ServiceMode.IsServiceChildCommandLine(null, Exe, Prefs));
        // Exactly the launched shape: the --prefs= form is a child, extra
        // arguments or a second --prefs are not.
        Assert.IsTrue(ServiceMode.IsServiceChildCommandLine(
            "\"" + Exe + "\" winlogon --prefs=\"" + Prefs + "\"", Exe, Prefs));
        Assert.IsFalse(ServiceMode.IsServiceChildCommandLine(
            child + " --install-service", Exe, Prefs));
        Assert.IsFalse(ServiceMode.IsServiceChildCommandLine(
            child + " --prefs \"" + Prefs + "\"", Exe, Prefs));
    }

    [TestMethod]
    public void VerifiedServiceChildRequiresSystemTokenAndMatchingPrefs()
    {
        string winlogon = ServiceMode.BuildChildCommandLine(Exe, "winlogon", Prefs);
        const string user = "S-1-5-21-1000-2000-3000-1001";

        // The real service child: exact command line + SYSTEM token.
        Assert.IsTrue(ServiceMode.IsVerifiedServiceChild(
            winlogon, Exe, Prefs, "winlogon", ServiceMode.SystemSid));
        Assert.IsTrue(ServiceMode.IsVerifiedServiceChild(
            winlogon, Exe, Prefs, ServiceMode.SystemSid));

        // A forged command line from an interactive user must not suppress
        // the winlogon instance, be adopted, or be swept as a service child.
        Assert.IsFalse(ServiceMode.IsVerifiedServiceChild(
            winlogon, Exe, Prefs, "winlogon", user));
        // An unreadable token proves nothing (coverage fails open and
        // launches; adoption/sweep fail closed and leave it alone).
        Assert.IsFalse(ServiceMode.IsVerifiedServiceChild(
            winlogon, Exe, Prefs, "winlogon", null));
        Assert.IsFalse(ServiceMode.IsVerifiedServiceChild(
            winlogon, Exe, Prefs, "winlogon", string.Empty));
        // SYSTEM token but another copy's preferences / another desktop.
        Assert.IsFalse(ServiceMode.IsVerifiedServiceChild(
            winlogon, Exe, @"C:\Users\Other\MouseWithoutBorders.prefs.json",
            "winlogon", ServiceMode.SystemSid));
        Assert.IsFalse(ServiceMode.IsVerifiedServiceChild(
            winlogon, Exe, Prefs, "default", ServiceMode.SystemSid));
        Assert.IsFalse(ServiceMode.IsVerifiedServiceChild(
            winlogon, @"C:\Other\MouseWithoutBorders.exe", Prefs,
            "winlogon", ServiceMode.SystemSid));

        // Established interactive copy: readable non-SYSTEM token only.
        string interactive = "\"" + Exe + "\" --prefs \"" + Prefs + "\"";
        Assert.IsTrue(ServiceMode.IsVerifiedInteractiveCopy(
            interactive, Exe, Prefs, user));
        Assert.IsFalse(ServiceMode.IsVerifiedInteractiveCopy(
            interactive, Exe, Prefs, ServiceMode.SystemSid));
        Assert.IsFalse(ServiceMode.IsVerifiedInteractiveCopy(
            interactive, Exe, Prefs, null));
    }

    [TestMethod]
    public void ReadUseServiceStateDistinguishesOffFromUnavailable()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mwb-service-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "MouseWithoutBorders.prefs.json");

            File.WriteAllText(path, "{\"properties\":{\"UseService\":true}}");
            Assert.AreEqual(UseServiceState.Enabled, ServiceHost.ReadUseServiceState(path));
            Assert.AreEqual(
                MonitorDecision.LaunchInstances,
                ServiceHost.DecideMonitorAction(UseServiceState.Enabled));

            File.WriteAllText(path, "{\"properties\":{\"UseService\":false}}");
            Assert.AreEqual(UseServiceState.Disabled, ServiceHost.ReadUseServiceState(path));
            Assert.AreEqual(
                MonitorDecision.StopService,
                ServiceHost.DecideMonitorAction(UseServiceState.Disabled));

            // Transient failures are not "off": the monitor waits and retries.
            File.WriteAllText(path, "not json");
            Assert.AreEqual(UseServiceState.Unavailable, ServiceHost.ReadUseServiceState(path));
            Assert.AreEqual(
                UseServiceState.Unavailable,
                ServiceHost.ReadUseServiceState(Path.Combine(directory, "missing.json")));
            Assert.AreEqual(
                MonitorDecision.WaitAndRetry,
                ServiceHost.DecideMonitorAction(UseServiceState.Unavailable));

            // A writer holding the file open does not block the read.
            File.WriteAllText(path, "{\"properties\":{\"UseService\":true}}");
            using (var writer = new FileStream(
                path, FileMode.Open, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete))
            {
                Assert.AreEqual(UseServiceState.Enabled, ServiceHost.ReadUseServiceState(path));
            }

            // An exclusively locked file is unavailable, not disabled.
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.AreEqual(UseServiceState.Unavailable, ServiceHost.ReadUseServiceState(path));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
    [TestMethod]
    public void SweepExclusionProtectsCallerAndAncestors()
    {
        // The settings window asking for install/uninstall may itself be the
        // SYSTEM default-desktop instance; it and both ancestor chains are
        // never swept, unrelated orphans still are.
        var excluded = ServiceMode.BuildSweepExclusionSet(
            selfProcessId: 500, callerProcessId: 400,
            ancestorProcessIds: new[] { 300, 200, 100, 0, -1 });

        Assert.IsTrue(ServiceMode.IsExcludedFromSweep(500, excluded));
        Assert.IsTrue(ServiceMode.IsExcludedFromSweep(400, excluded));
        Assert.IsTrue(ServiceMode.IsExcludedFromSweep(300, excluded));
        Assert.IsTrue(ServiceMode.IsExcludedFromSweep(100, excluded));
        Assert.IsFalse(ServiceMode.IsExcludedFromSweep(401, excluded));
        Assert.IsTrue(ServiceMode.IsExcludedFromSweep(0, excluded));
        Assert.IsFalse(ServiceMode.IsExcludedFromSweep(401, null));

        var noCaller = ServiceMode.BuildSweepExclusionSet(500, 0, null);
        Assert.IsTrue(ServiceMode.IsExcludedFromSweep(500, noCaller));
        Assert.IsFalse(ServiceMode.IsExcludedFromSweep(400, noCaller));
    }

    [TestMethod]
    public void DesiredDesktopsUnionsCustomWithStandardCoverage()
    {
        CollectionAssert.AreEqual(
            new[] { "winlogon" },
            ServiceMode.DesiredDesktops(null, userSignedIn: false));
        CollectionAssert.AreEqual(
            new[] { "winlogon", "default" },
            ServiceMode.DesiredDesktops(null, userSignedIn: true));
        // A custom (screen-saver) desktop is added, never substituted.
        CollectionAssert.AreEqual(
            new[] { "winlogon", "default", "Screen-saver" },
            ServiceMode.DesiredDesktops("Screen-saver", userSignedIn: true));
        CollectionAssert.AreEqual(
            new[] { "winlogon", "Screen-saver" },
            ServiceMode.DesiredDesktops("Screen-saver", userSignedIn: false));
        // Naming a standard desktop does not duplicate or drop the other.
        CollectionAssert.AreEqual(
            new[] { "winlogon", "default" },
            ServiceMode.DesiredDesktops("default", userSignedIn: true));
        CollectionAssert.AreEqual(
            new[] { "winlogon", "default" },
            ServiceMode.DesiredDesktops("WINLOGON", userSignedIn: true));
        // Invalid names are ignored, standard coverage remains.
        CollectionAssert.AreEqual(
            new[] { "winlogon", "default" },
            ServiceMode.DesiredDesktops("--uninstall-service", userSignedIn: true));
    }

    [TestMethod]
    public void FailedAttemptsAggregateByIpAndAreCapped()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            var now = new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual("192.0.2.1", FailedAttemptTracker.NormalizeIp("192.0.2.1:51234"));
            Assert.AreEqual("2001:db8::1", FailedAttemptTracker.NormalizeIp("[2001:db8::1]:51234"));
            Assert.AreEqual("2001:db8::1", FailedAttemptTracker.NormalizeIp("2001:db8::1"));

            // Rotating source ports does not reset the per-IP count.
            Assert.AreEqual(1, FailedAttemptTracker.Record("192.0.2.1:1000", now));
            Assert.AreEqual(2, FailedAttemptTracker.Record("192.0.2.1:1001", now));
            Assert.AreEqual(3, FailedAttemptTracker.Record("192.0.2.1:1002", now));
            Assert.AreEqual(1, FailedAttemptTracker.Record("192.0.2.2:1000", now));

            // The table is capped however many addresses flood in.
            for (int i = 0; i < FailedAttemptTracker.MaxEntries * 3; i++)
            {
                FailedAttemptTracker.Record($"198.51.{i / 256}.{i % 256}:1000", now);
            }

            Assert.IsTrue(FailedAttemptTracker.TrackedCount <= FailedAttemptTracker.MaxEntries);

            // Entries expire instead of counting forever.
            FailedAttemptTracker.ResetForTests();
            Assert.AreEqual(1, FailedAttemptTracker.Record("192.0.2.9:1000", now));
            Assert.AreEqual(
                1,
                FailedAttemptTracker.Record("192.0.2.9:1000", now.AddMinutes(11)));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void ReadUseServiceStateMatchesMainProgramParsing()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mwb-service-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "MouseWithoutBorders.prefs.json");

            // Case-insensitive property names, as the main deserializer.
            File.WriteAllText(path, "{\"Properties\":{\"useservice\":true}}");
            Assert.AreEqual(UseServiceState.Enabled, ServiceHost.ReadUseServiceState(path));
            File.WriteAllText(path, "{\"properties\":{\"UseService\":{\"value\":false}}}");
            Assert.AreEqual(UseServiceState.Disabled, ServiceHost.ReadUseServiceState(path));
            // The main converter reads only exact lowercase "value" and
            // rejects stringified booleans, so the monitor must treat both
            // as unavailable rather than inventing a meaning the main
            // program would reject the whole document for.
            File.WriteAllText(path, "{\"properties\":{\"UseService\":{\"Value\":false}}}");
            Assert.AreEqual(UseServiceState.Unavailable, ServiceHost.ReadUseServiceState(path));
            File.WriteAllText(path, "{\"properties\":{\"UseService\":\"true\"}}");
            Assert.AreEqual(UseServiceState.Unavailable, ServiceHost.ReadUseServiceState(path));

            // A missing field is not an explicit off.
            File.WriteAllText(path, "{\"properties\":{}}");
            Assert.AreEqual(UseServiceState.Unavailable, ServiceHost.ReadUseServiceState(path));
            File.WriteAllText(path, "{}");
            Assert.AreEqual(UseServiceState.Unavailable, ServiceHost.ReadUseServiceState(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void WriteUseServiceFlagPreservesOtherPreferences()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mwb-service-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "MouseWithoutBorders.prefs.json");
            File.WriteAllText(
                path,
                "{\"properties\":{\"UseService\":false,\"MyKey\":\"secret-key\"},\"name\":\"x\"}");

            Assert.IsTrue(ServiceHost.WriteUseServiceFlag(path, enabled: true));
            Assert.AreEqual(UseServiceState.Enabled, ServiceHost.ReadUseServiceState(path));
            StringAssert.Contains(File.ReadAllText(path), "secret-key");

            Assert.IsTrue(ServiceHost.WriteUseServiceFlag(path, enabled: false));
            Assert.AreEqual(UseServiceState.Disabled, ServiceHost.ReadUseServiceState(path));
            StringAssert.Contains(File.ReadAllText(path), "secret-key");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void FilteredServiceRestartTerminationChecksSessionPathAndPrefs()
    {
        string child = ServiceMode.BuildChildCommandLine(Exe, "default", Prefs);

        Assert.IsTrue(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, processSessionId: 1, currentSessionId: 1, Exe, Prefs));
        // Another session (fast user switching/RDP) is not ours to kill.
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, processSessionId: 2, currentSessionId: 1, Exe, Prefs));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, processSessionId: -1, currentSessionId: 1, Exe, Prefs));
        // Another portable copy / another preferences file.
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, 1, 1, @"C:\Other\MouseWithoutBorders.exe", Prefs));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, 1, 1, Exe, @"C:\Users\Other\MouseWithoutBorders.prefs.json"));
        // Winlogon stays protected under the filtered overload too.
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, ServiceMode.BuildChildCommandLine(Exe, "winlogon", Prefs),
            1, 1, Exe, Prefs));
        // A screen-saver child is a service child for sweep/adoption.
        Assert.IsTrue(ServiceMode.IsServiceChildCommandLine(
            ServiceMode.BuildChildCommandLine(Exe, "Screen-saver", Prefs), Exe, Prefs));

        // Token-verified variant: SYSTEM child or interactive user only;
        // an unreadable or service-account token is never terminated.
        const string user = "S-1-5-21-1000-2000-3000-1001";
        Assert.IsTrue(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, 1, 1, Exe, Prefs, ServiceMode.SystemSid));
        Assert.IsTrue(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, 1, 1, Exe, Prefs, user));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, 1, 1, Exe, Prefs, null));
        Assert.IsFalse(ServiceMode.ShouldTerminateOnServiceRestart(
            101, 100, child, 1, 1, Exe, Prefs, "S-1-5-19"));
    }

    [TestMethod]
    public void DesktopRequestRoundTripsAndRejectsInjection()
    {
        Assert.IsTrue(ServiceMode.TryParseDesktopRequest(
            ServiceMode.BuildDesktopRequest("Screen-saver"), out string desktop));
        Assert.AreEqual("Screen-saver", desktop);

        Assert.IsFalse(ServiceMode.TryParseDesktopRequest(null, out _));
        Assert.IsFalse(ServiceMode.TryParseDesktopRequest("not json", out _));
        Assert.IsFalse(ServiceMode.TryParseDesktopRequest("{}", out _));
        Assert.IsFalse(ServiceMode.TryParseDesktopRequest(
            "{\"desktop\":\"--uninstall-service\"}", out _));
        Assert.IsFalse(ServiceMode.TryParseDesktopRequest(
            "{\"desktop\":\"winsta0\\\\winlogon\"}", out _));
    }

    [TestMethod]
    public void MaintenanceUserSidNeverSubstitutesSessionUserForSystemWindow()
    {
        const string user = "S-1-5-21-1000-2000-3000-1001";
        const string other = "S-1-5-21-1000-2000-3000-1002";

        // Normal interactive settings window: its own SID.
        Assert.AreEqual(user, ServiceMode.ChooseMaintenanceUserSid(user, other));
        // SYSTEM settings window (service-launched instance): supplies
        // nobody. Substituting the session user here let the elevated
        // side grant a third person whenever the existing DACL's exact
        // entry was ambiguous or modified; instead the elevated side
        // preserves the DACL entry or applies its evidence rule
        // (ResolveEffectiveUserSid, covered in SelfReviewRegressionTests).
        Assert.AreEqual(string.Empty, ServiceMode.ChooseMaintenanceUserSid("S-1-5-18", user));
        Assert.AreEqual(string.Empty, ServiceMode.ChooseMaintenanceUserSid(null, user));
        Assert.AreEqual(string.Empty, ServiceMode.ChooseMaintenanceUserSid("S-1-5-18", null));
        Assert.AreEqual(string.Empty, ServiceMode.ChooseMaintenanceUserSid("S-1-1-0", "S-1-5-32-544"));
    }

    [TestMethod]
    public void ExistingDaclUserEntryIsPreservedForRepair()
    {
        const string user = "S-1-5-21-1000-2000-3000-1001";
        string descriptor = ServiceMode.BuildSecurityDescriptor(user);

        Assert.AreEqual(user, ServiceMode.ExtractUserSidFromSecurityDescriptor(descriptor));
        // No per-user entry: nothing to preserve.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            ServiceMode.BuildSecurityDescriptor(null)));
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(null));
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(string.Empty));
        // A valid user SID without the exact installing-user rights is
        // never a fallback; only the exact RPWPDTLO allow entry counts.
        const string other = "S-1-5-21-1000-2000-3000-1002";
        string mixed = "D:(A;;CCLCSWLOCRRC;;;" + other + ")(A;;RPWPDTLO;;;" + user + ")";
        Assert.AreEqual(user, ServiceMode.ExtractUserSidFromSecurityDescriptor(mixed));
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;CCLCSWLOCRRC;;;" + other + ")"));
        // Rights order may be canonicalised by Windows; the set must match.
        Assert.AreEqual(user, ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;DTLORPWP;;;" + user + ")"));
        // Owner/group prefix and a protected-DACL flag still parse.
        Assert.AreEqual(user, ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "O:SYG:BAD:P(A;;RPWPDTLO;;;" + user + ")"));
    }

    [TestMethod]
    public void DaclPreservationNeverGrantsTheWrongSubject()
    {
        const string user = "S-1-5-21-1000-2000-3000-1001";
        const string other = "S-1-5-21-1000-2000-3000-1002";

        // A deny ACE for a user is not their installing-user entry.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(D;;RPWPDTLO;;;" + user + ")"));
        // An audit (SACL) ACE is not a grant.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)S:(AU;FA;RPWPDTLO;;;" + user + ")"));
        // Extra rights (here query + start/stop) are not the exact entry:
        // an entry someone else added must not be promoted.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;CCLCSWRPWPDTLOCRRC;;;" + user + ")"));
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;RPWPDTLOGA;;;" + user + ")"));
        // Missing rights, duplicated rights and substring coincidences
        // across two-letter code boundaries do not match.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;RPWP;;;" + user + ")"));
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;RPRPDTLO;;;" + user + ")"));
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;CRPWDTLO;;;" + user + ")"));
        // Inherited/conditional ACE shapes are not what we write.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;ID;RPWPDTLO;;;" + user + ")"));
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(XA;;RPWPDTLO;;;" + user + ";(WIN://SYSAPPID))"));
        // Two different users with the exact entry are ambiguous: neither
        // is preserved rather than granting the wrong person.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;RPWPDTLO;;;" + user + ")(A;;RPWPDTLO;;;" + other + ")"));
        // The same user repeated is unambiguous.
        Assert.AreEqual(user, ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "D:(A;;RPWPDTLO;;;" + user + ")(A;;RPWPDTLO;;;" + user + ")"));
        // No DACL section at all.
        Assert.IsNull(ServiceMode.ExtractUserSidFromSecurityDescriptor(
            "(A;;RPWPDTLO;;;" + user + ")"));
    }

    [TestMethod]
    public void MaintenanceCallerIsParsedForMonitorStopExclusion()
    {
        string quotedExe = "\"" + Exe + "\"";
        string repair = quotedExe + " --install-service --prefs \"" + Prefs
            + "\" --user-sid S-1-5-18 --caller-pid 4242 --caller-start-ticks 123456789";
        Assert.IsTrue(ServiceMode.TryParseMaintenanceCaller(
            repair, Exe, out int callerPid, out long callerTicks));
        Assert.AreEqual(4242, callerPid);
        Assert.AreEqual(123456789L, callerTicks);

        string uninstall = quotedExe + " --uninstall-service --caller-pid=777";
        Assert.IsTrue(ServiceMode.TryParseMaintenanceCaller(
            uninstall, Exe, out callerPid, out callerTicks));
        Assert.AreEqual(777, callerPid);
        Assert.AreEqual(0L, callerTicks);

        // Not a maintenance invocation / not this executable: no exclusion.
        Assert.IsFalse(ServiceMode.TryParseMaintenanceCaller(
            quotedExe + " default --prefs \"" + Prefs + "\" --caller-pid 4242",
            Exe, out callerPid, out _));
        Assert.AreEqual(0, callerPid);
        Assert.IsFalse(ServiceMode.TryParseMaintenanceCaller(
            repair, @"C:\Other\MouseWithoutBorders.exe", out _, out _));
        Assert.IsFalse(ServiceMode.TryParseMaintenanceCaller(null, Exe, out _, out _));
    }

    [TestMethod]
    public void InteractiveCopyCommandLineIsNotAServiceChild()
    {
        string quotedExe = "\"" + Exe + "\"";
        Assert.IsTrue(ServiceMode.IsInteractiveCopyCommandLine(quotedExe, Exe, Prefs));
        Assert.IsTrue(ServiceMode.IsInteractiveCopyCommandLine(
            quotedExe + " --prefs \"" + Prefs + "\"", Exe, Prefs));
        Assert.IsTrue(ServiceMode.IsInteractiveCopyCommandLine(
            quotedExe + " --prefs=\"" + Prefs + "\"", Exe, Prefs));

        // Service-launched, service host, maintenance and helper copies are
        // not the interactive copy covering the default desktop.
        Assert.IsFalse(ServiceMode.IsInteractiveCopyCommandLine(
            ServiceMode.BuildChildCommandLine(Exe, "default", Prefs), Exe, Prefs));
        Assert.IsFalse(ServiceMode.IsInteractiveCopyCommandLine(
            quotedExe + " --service --prefs \"" + Prefs + "\"", Exe, Prefs));
        Assert.IsFalse(ServiceMode.IsInteractiveCopyCommandLine(
            quotedExe + " --install-service --prefs \"" + Prefs + "\"", Exe, Prefs));
        // Another portable copy / another preferences file.
        Assert.IsFalse(ServiceMode.IsInteractiveCopyCommandLine(
            quotedExe, @"C:\Other\MouseWithoutBorders.exe", Prefs));
        Assert.IsFalse(ServiceMode.IsInteractiveCopyCommandLine(
            quotedExe + " --prefs \"C:\\Users\\Other\\MouseWithoutBorders.prefs.json\"",
            Exe, Prefs));
        Assert.IsFalse(ServiceMode.IsInteractiveCopyCommandLine(null, Exe, Prefs));
    }

    [TestMethod]
    public void LaunchQuotaIgnoresCoexistenceAndNeverStrandsWinlogon()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

        // No counted launches (coexistence/transient failures never count):
        // allowed, subject only to attempt spacing.
        Assert.IsTrue(ServiceHost.ShouldAllowLaunch(
            Array.Empty<DateTime>(), default, now, "default"));
        Assert.IsFalse(ServiceHost.ShouldAllowLaunch(
            Array.Empty<DateTime>(), now.AddSeconds(-5), now, "default"));

        // Quota exhausted on default: refused.
        var five = new[]
        {
            now.AddMinutes(-4), now.AddMinutes(-3), now.AddMinutes(-2),
            now.AddSeconds(-90), now.AddSeconds(-30),
        };
        Assert.IsFalse(ServiceHost.ShouldAllowLaunch(five, now.AddSeconds(-30), now, "default"));

        // Winlogon is never stranded for the whole quota window: one launch
        // per minute is still allowed, but not sooner.
        Assert.IsFalse(ServiceHost.ShouldAllowLaunch(five, now.AddSeconds(-30), now, "winlogon"));
        var fiveOlder = new[]
        {
            now.AddMinutes(-4), now.AddMinutes(-3), now.AddMinutes(-2),
            now.AddSeconds(-120), now.AddSeconds(-61),
        };
        Assert.IsTrue(ServiceHost.ShouldAllowLaunch(fiveOlder, now.AddSeconds(-61), now, "winlogon"));

        // Old launches fall out of the window.
        Assert.IsTrue(ServiceHost.ShouldAllowLaunch(
            new[] { now.AddMinutes(-6), now.AddMinutes(-6), now.AddMinutes(-6),
                    now.AddMinutes(-6), now.AddMinutes(-6) },
            default, now, "default"));

        // Refund rule: healthy lifetime or coexistence is not a crash loop.
        Assert.IsTrue(ServiceHost.ShouldRefundLaunch(now.AddMinutes(-2), now, false));
        Assert.IsFalse(ServiceHost.ShouldRefundLaunch(now.AddSeconds(-10), now, false));
        Assert.IsTrue(ServiceHost.ShouldRefundLaunch(now.AddSeconds(-10), now, true));
    }

    [TestMethod]
    public void HungChildNeedsSustainedUnresponsivenessAfterStartupGrace()
    {
        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        DateTime launched = now.AddMinutes(-10);

        Assert.IsFalse(ServiceHost.ShouldTerminateHungChild(launched, default, 0, now));
        // One observation, however old its timestamp (sleep/resume), is not enough.
        Assert.IsFalse(ServiceHost.ShouldTerminateHungChild(
            launched, now.AddMinutes(-5), 1, now));
        Assert.IsFalse(ServiceHost.ShouldTerminateHungChild(
            launched, now.AddSeconds(-70), 2, now));
        // Sustained across polls for over a minute: hung.
        Assert.IsTrue(ServiceHost.ShouldTerminateHungChild(
            launched, now.AddSeconds(-70), 3, now));
        Assert.IsFalse(ServiceHost.ShouldTerminateHungChild(
            launched, now.AddSeconds(-30), 5, now));
        // Startup grace: a just-launched child is never judged hung.
        Assert.IsFalse(ServiceHost.ShouldTerminateHungChild(
            now.AddSeconds(-30), now.AddSeconds(-70), 5, now));
    }

    [TestMethod]
    public void PrefsAccessFilesIncludeLockFile()
    {
        string[] files = ServiceHost.PrefsAccessFiles(Prefs);
        CollectionAssert.AreEqual(
            new[] { Prefs, Prefs + ".bak", Prefs + ".lock" }, files);
        Assert.AreEqual(
            Prefs + ".lock", PortableSettingsStore.GetLockPath(Prefs));
    }

    [TestMethod]
    public void UseServiceParsingIsOneSharedImplementation()
    {
        // Every document shape must mean the same to the settings side
        // (PortableSettingsStore) and the monitor (ServiceHost): missing
        // field is unavailable/keep-running, stringified booleans accepted.
        (string Json, bool? Expected)[] cases =
        {
            ("{\"properties\":{\"UseService\":true}}", true),
            ("{\"properties\":{\"UseService\":false}}", false),
            // Rejected by the main converter, so unavailable here too.
            ("{\"properties\":{\"UseService\":\"true\"}}", null),
            ("{\"properties\":{\"UseService\":{\"value\":\"false\"}}} ", null),
            ("{\"PROPERTIES\":{\"useservice\":{\"VALUE\":true}}}", null),
            ("{\"PROPERTIES\":{\"useservice\":{\"value\":true}}}", true),
            ("{\"properties\":{}}", null),
            ("{}", null),
            ("{\"properties\":{\"UseService\":\"yes\"}}", null),
            ("{\"properties\":{\"UseService\":1}}", null),
            ("not json", null),
        };

        string directory = Path.Combine(Path.GetTempPath(), "mwb-service-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "MouseWithoutBorders.prefs.json");
            foreach (var (json, expected) in cases)
            {
                Assert.AreEqual(expected, PortableSettingsStore.TryParseUseService(json), json);
                File.WriteAllText(path, json);
                UseServiceState state = ServiceHost.ReadUseServiceState(path);
                Assert.AreEqual(
                    expected == true ? UseServiceState.Enabled
                        : expected == false ? UseServiceState.Disabled
                        : UseServiceState.Unavailable,
                    state, json);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void UseServiceParsingMatchesMainDeserializer()
    {
        // Contrast test against the real main deserializer: whenever it
        // accepts a document with a UseService field, TryParseUseService
        // must return the same value; whenever it throws, TryParse must
        // be unavailable (null). The single deliberate divergence is a
        // missing field/object, where the deserializer defaults to false
        // but the monitor must keep running (null), asserted explicitly.
        (string Json, bool? Expected)[] cases =
        {
            ("{\"properties\":{\"UseService\":true}}", true),
            ("{\"properties\":{\"UseService\":false}}", false),
            ("{\"properties\":{\"UseService\":{\"value\":true}}}", true),
            ("{\"properties\":{\"UseService\":{\"value\":false,\"extra\":1}}}", false),
            ("{\"PROPERTIES\":{\"useservice\":true}}", true),
            ("{\"properties\":{\"UseService\":\"true\"}}", null),
            ("{\"properties\":{\"UseService\":{\"VALUE\":true}}}", null),
            ("{\"properties\":{\"UseService\":{\"Value\":true}}}", null),
            ("{\"properties\":{\"UseService\":{\"value\":\"true\"}}}", null),
            ("{\"properties\":{\"UseService\":{\"value\":{\"value\":true}}}}", null),
            ("{\"properties\":{\"UseService\":1}}", null),
            ("{\"properties\":{\"UseService\":null}}", null),
            ("{\"properties\":{\"UseService\":{}}}", null),
            ("{\"properties\":\"x\"}", null),
            ("[]", null),
            ("not json", null),
            // Duplicates: last wins, but an invalid earlier occurrence
            // still throws in the deserializer and is unavailable here.
            ("{\"properties\":{\"UseService\":true,\"useservice\":false}}", false),
            ("{\"properties\":{\"UseService\":false,\"UseService\":true}}", true),
            ("{\"properties\":{\"UseService\":\"true\",\"UseService\":false}}", null),
            ("{\"properties\":{\"UseService\":true},\"PROPERTIES\":{\"UseService\":false}}", false),
            ("{\"properties\":{\"UseService\":\"true\"},\"properties\":{\"UseService\":false}}", null),
            ("{\"properties\":{\"UseService\":{\"value\":true,\"value\":false}}}", false),
            ("{\"properties\":{\"UseService\":{\"value\":\"x\",\"value\":true}}}", true),
            ("{\"properties\":{\"UseService\":{\"value\":true,\"Value\":false}}}", true),
        };

        foreach (var (json, expected) in cases)
        {
            Assert.AreEqual(expected, PortableSettingsStore.TryParseUseService(json), json);

            bool? main = null;
            try
            {
                var settings = JsonSerializer.Deserialize<MouseWithoutBordersSettings>(
                    json, SettingsUtils.SerializerOptions);
                main = settings?.Properties?.UseService;
            }
            catch (JsonException)
            {
                main = null;
            }

            // main == null covers both "deserializer threw" and a null
            // Properties object, which Parse rejects: both are
            // unavailable, never an explicit off.
            Assert.AreEqual(expected, main, "main deserializer: " + json);
        }

        // Deliberate divergence: missing field/object defaults to false
        // in the deserializer but is unavailable for the monitor.
        foreach (string json in new[]
        {
            "{}", "{\"properties\":{}}", "{\"properties\":null}",
            "{\"properties\":{\"UseService\":true},\"properties\":{}}",
        })
        {
            Assert.IsNull(PortableSettingsStore.TryParseUseService(json), json);
        }
    }

    [TestMethod]
    public void WriteUseServiceFlagCanonicalisesWrapperKey()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mwb-service-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "MouseWithoutBorders.prefs.json");
            // Hand-edited shapes the main deserializer rejects: writing the
            // flag must leave a document both sides can read, not report
            // success while preserving the unreadable wrapper key.
            File.WriteAllText(path, "{\"properties\":{\"UseService\":{\"VALUE\":\"false\"},\"MyKey\":\"k\"}}");
            Assert.IsNull(PortableSettingsStore.TryParseUseService(File.ReadAllText(path)));
            Assert.IsTrue(ServiceHost.WriteUseServiceFlag(path, enabled: true));
            Assert.AreEqual(UseServiceState.Enabled, ServiceHost.ReadUseServiceState(path));
            Assert.IsFalse(File.ReadAllText(path).Contains("VALUE", StringComparison.Ordinal));

            File.WriteAllText(path, "{\"properties\":{\"UseService\":\"false\"}}");
            Assert.IsTrue(ServiceHost.WriteUseServiceFlag(path, enabled: true));
            Assert.AreEqual(UseServiceState.Enabled, ServiceHost.ReadUseServiceState(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void QuotaRefundUsesRealExitTimeNotDetectionTime()
    {
        var launched = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

        // Crashed after 10 s, noticed 10 minutes later (sleep/resume):
        // not a healthy lifetime, no refund, feeds the backoff.
        Assert.AreEqual(
            ServiceHost.ChildExitKind.ShortLived,
            ServiceHost.ClassifyChildExit(
                launched, launched.AddSeconds(10), false, launched.AddMinutes(10)));
        Assert.IsFalse(ServiceHost.ShouldRefundLaunch(
            launched, launched.AddSeconds(10), false, launched.AddMinutes(10)));

        // Lived healthily, noticed late: still refunded.
        Assert.AreEqual(
            ServiceHost.ChildExitKind.Healthy,
            ServiceHost.ClassifyChildExit(
                launched, launched.AddMinutes(5), false, launched.AddMinutes(10)));

        // Coexistence refund only when noticed promptly; an interactive
        // copy that appeared long after the crash explains nothing.
        Assert.AreEqual(
            ServiceHost.ChildExitKind.Coexistence,
            ServiceHost.ClassifyChildExit(
                launched, launched.AddSeconds(10), true, launched.AddSeconds(15)));
        Assert.AreEqual(
            ServiceHost.ChildExitKind.ShortLived,
            ServiceHost.ClassifyChildExit(
                launched, launched.AddSeconds(10), true, launched.AddMinutes(10)));

        // Unknown real exit time is never refunded on lifetime.
        Assert.AreEqual(
            ServiceHost.ChildExitKind.UnknownExitTime,
            ServiceHost.ClassifyChildExit(launched, default, true, launched.AddMinutes(10)));
        Assert.IsFalse(ServiceHost.ShouldRefundLaunch(
            launched, default, true, launched.AddMinutes(10)));
    }

    [TestMethod]
    public void WinlogonRelaunchBackoffGrowsAndCapsAtOneMinute()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(10), ServiceHost.RelaunchBackoff(0));
        Assert.AreEqual(TimeSpan.FromSeconds(10), ServiceHost.RelaunchBackoff(1));
        Assert.AreEqual(TimeSpan.FromSeconds(20), ServiceHost.RelaunchBackoff(2));
        Assert.AreEqual(TimeSpan.FromSeconds(40), ServiceHost.RelaunchBackoff(3));
        Assert.AreEqual(TimeSpan.FromSeconds(60), ServiceHost.RelaunchBackoff(4));
        Assert.AreEqual(TimeSpan.FromSeconds(60), ServiceHost.RelaunchBackoff(100));

        var now = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        // With a failure streak, the flat 10 s spacing no longer suffices.
        Assert.IsFalse(ServiceHost.ShouldAllowLaunch(
            Array.Empty<DateTime>(), now.AddSeconds(-15), now, "winlogon",
            consecutiveFailures: 2));
        Assert.IsTrue(ServiceHost.ShouldAllowLaunch(
            Array.Empty<DateTime>(), now.AddSeconds(-21), now, "winlogon",
            consecutiveFailures: 2));
        // However long the streak, winlogon is retried at least once a
        // minute: the sign-in screen is never stranded indefinitely.
        Assert.IsTrue(ServiceHost.ShouldAllowLaunch(
            Array.Empty<DateTime>(), now.AddSeconds(-61), now, "winlogon",
            consecutiveFailures: 100));
    }

    [TestMethod]
    public void MonitorWatchdogExitsNonzeroOnlyOnStaleHeartbeat()
    {
        long timeout = ServiceHost.MonitorHeartbeatTimeoutMilliseconds;
        Assert.IsFalse(ServiceHost.ShouldWatchdogExit(1_000, 1_000 + timeout, false));
        Assert.IsTrue(ServiceHost.ShouldWatchdogExit(1_000, 1_001 + timeout, false));
        // An intentional stop that is merely slow must not become a restart.
        Assert.IsFalse(ServiceHost.ShouldWatchdogExit(1_000, 1_001 + timeout, true));
        // No heartbeat yet / tick anomaly never fires.
        Assert.IsFalse(ServiceHost.ShouldWatchdogExit(0, long.MaxValue / 2, false));
        Assert.IsFalse(ServiceHost.ShouldWatchdogExit(10_000, 1_000, false));

        Assert.IsFalse(ServiceHost.ShouldExitMonitorAfterFailures(1));
        Assert.IsFalse(ServiceHost.ShouldExitMonitorAfterFailures(
            ServiceHost.MaxConsecutiveMonitorFailures - 1));
        Assert.IsTrue(ServiceHost.ShouldExitMonitorAfterFailures(
            ServiceHost.MaxConsecutiveMonitorFailures));
    }

    [TestMethod]
    public void InstallRollbackPlanUndoesPartialInstall()
    {
        // Fresh install failing after everything was written: removed
        // whole, flag/registry/grant undone, nothing restarted.
        Assert.AreEqual(
            InstallRollbackSteps.StopService | InstallRollbackSteps.DeleteService
                | InstallRollbackSteps.RestoreRegistryMirror
                | InstallRollbackSteps.RestoreUseServiceFlag
                | InstallRollbackSteps.RevokePrefsGrant,
            ServiceHost.PlanInstallRollback(
                created: true, configChanged: true, registryWritten: true,
                flagWritten: true, prefsGranted: true, prefsPathChanged: true,
                wasRunning: false, hasPriorBinaryPath: false, hasPriorDacl: false));

        // Fresh install failing at configuration: just stop + delete.
        Assert.AreEqual(
            InstallRollbackSteps.StopService | InstallRollbackSteps.DeleteService,
            ServiceHost.PlanInstallRollback(
                true, true, false, false, false, true, false, false, false));

        // Repair of a running service failing after reconfiguration:
        // prior registration/DACL/registry/flag restored and restarted;
        // the prefs grant is kept because the restored service needs it.
        Assert.AreEqual(
            InstallRollbackSteps.StopService
                | InstallRollbackSteps.RestoreRegistration
                | InstallRollbackSteps.RestoreDacl
                | InstallRollbackSteps.RestoreRegistryMirror
                | InstallRollbackSteps.RestoreUseServiceFlag
                | InstallRollbackSteps.RestartService,
            ServiceHost.PlanInstallRollback(
                created: false, configChanged: true, registryWritten: true,
                flagWritten: true, prefsGranted: true, prefsPathChanged: false,
                wasRunning: true, hasPriorBinaryPath: true, hasPriorDacl: true));

        // Repair that moved the preferences path revokes the new grant.
        Assert.IsTrue(ServiceHost.PlanInstallRollback(
                false, true, false, false, true, true, false, true, true)
            .HasFlag(InstallRollbackSteps.RevokePrefsGrant));

        // Registration update itself failed: nothing to restore, but the
        // service that was stopped for the attempt is restarted.
        Assert.AreEqual(
            InstallRollbackSteps.RestartService,
            ServiceHost.PlanInstallRollback(
                false, false, false, false, false, false, true, true, true));

        // Prior registration unknown: never restart an unrestored config.
        Assert.IsFalse(ServiceHost.PlanInstallRollback(
                false, true, false, false, false, false, true, false, false)
            .HasFlag(InstallRollbackSteps.RestartService));
    }

    [TestMethod]
    public void ServiceSecuritySidIsResolvedOnceWithoutFallback()
    {
        const string user = "S-1-5-21-1000-2000-3000-1001";
        Assert.AreEqual(user, ServiceHost.ResolveServiceSecuritySid(user));
        Assert.AreEqual(user, ServiceHost.ResolveServiceSecuritySid(" " + user + " "));
        // No implicit substitution of SYSTEM / the elevated account /
        // anyone else when the resolved SID is absent or invalid: the
        // DACL simply has no per-user entry.
        Assert.IsNull(ServiceHost.ResolveServiceSecuritySid(null));
        Assert.IsNull(ServiceHost.ResolveServiceSecuritySid(string.Empty));
        Assert.IsNull(ServiceHost.ResolveServiceSecuritySid("S-1-5-18"));
        Assert.IsNull(ServiceHost.ResolveServiceSecuritySid("S-1-5-32-544"));
        Assert.IsFalse(
            ServiceMode.BuildSecurityDescriptor(ServiceHost.ResolveServiceSecuritySid(null))
                .Contains("RPWPDTLO;;;S-", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task WriteUseServiceFlagWaitsForCrossProcessLock()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mwb-service-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "MouseWithoutBorders.prefs.json");
            File.WriteAllText(path, "{\"properties\":{\"UseService\":false}}");

            // Another preferences writer holds the .lock: the elevated flag
            // write must wait for the same lock, not write unlocked.
            using var held = new FileStream(
                path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var write = Task.Run(() => ServiceHost.WriteUseServiceFlag(path, enabled: true));
            await Task.Delay(300);
            Assert.IsFalse(write.IsCompleted);

            held.Dispose();
            Assert.IsTrue(await write.WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.AreEqual(UseServiceState.Enabled, ServiceHost.ReadUseServiceState(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void FailedAttemptsRateLimitAndClearOnSuccess()
    {
        FailedAttemptTracker.ResetForTests();
        try
        {
            var now = new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < FailedAttemptTracker.RateLimitThreshold - 1; i++)
            {
                FailedAttemptTracker.Record("192.0.2.7:1000", now);
            }

            Assert.IsFalse(FailedAttemptTracker.IsRateLimited("192.0.2.7:2000", now));

            FailedAttemptTracker.Record("192.0.2.7:1000", now);
            // At the threshold the address is refused, whatever source port.
            Assert.IsTrue(FailedAttemptTracker.IsRateLimited("192.0.2.7:2000", now));
            Assert.IsTrue(FailedAttemptTracker.IsRateLimited(
                "192.0.2.7:2000", now + FailedAttemptTracker.RateLimitCooldown - TimeSpan.FromSeconds(1)));
            // Cooldown expires (refused connections record nothing).
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited(
                "192.0.2.7:2000", now + FailedAttemptTracker.RateLimitCooldown + TimeSpan.FromSeconds(1)));
            // Other addresses are unaffected.
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited("192.0.2.8:2000", now));

            // Successful authentication clears the failures.
            FailedAttemptTracker.Clear("192.0.2.7:3000");
            Assert.IsFalse(FailedAttemptTracker.IsRateLimited("192.0.2.7:2000", now));
            Assert.AreEqual(1, FailedAttemptTracker.Record("192.0.2.7:1000", now));
        }
        finally
        {
            FailedAttemptTracker.ResetForTests();
        }
    }

    [TestMethod]
    public void UnauthenticatedGateCapsGlobalAndPerIpConcurrency()
    {
        UnauthenticatedConnectionGate.ResetForTests();
        var leases = new List<IDisposable>();
        try
        {
            // Per-IP cap.
            for (int i = 0; i < UnauthenticatedConnectionGate.MaxPerIp; i++)
            {
                Assert.IsTrue(UnauthenticatedConnectionGate.TryAcquire(
                    "192.0.2.1:" + (1000 + i), out IDisposable lease));
                leases.Add(lease);
            }

            Assert.IsFalse(UnauthenticatedConnectionGate.TryAcquire(
                "192.0.2.1:9999", out IDisposable refused));
            Assert.IsNull(refused);

            // Releasing one (authentication) frees exactly one slot;
            // double disposal does not free another.
            leases[0].Dispose();
            leases[0].Dispose();
            Assert.AreEqual(
                UnauthenticatedConnectionGate.MaxPerIp - 1,
                UnauthenticatedConnectionGate.GlobalCount);
            Assert.IsTrue(UnauthenticatedConnectionGate.TryAcquire(
                "192.0.2.1:9999", out IDisposable reacquired));
            leases.Add(reacquired);

            // Global cap across addresses.
            int ip = 2;
            while (UnauthenticatedConnectionGate.GlobalCount
                < UnauthenticatedConnectionGate.MaxGlobal)
            {
                Assert.IsTrue(UnauthenticatedConnectionGate.TryAcquire(
                    "192.0.2." + ip++ + ":1000", out IDisposable lease));
                leases.Add(lease);
            }

            Assert.IsFalse(UnauthenticatedConnectionGate.TryAcquire(
                "198.51.100.1:1000", out _));
        }
        finally
        {
            foreach (IDisposable lease in leases)
            {
                lease.Dispose();
            }

            UnauthenticatedConnectionGate.ResetForTests();
        }

        Assert.AreEqual(0, UnauthenticatedConnectionGate.GlobalCount);
    }

}
