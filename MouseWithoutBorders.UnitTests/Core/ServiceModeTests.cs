// Licensed under the MIT license.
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
            File.WriteAllText(path, "{\"properties\":{\"UseService\":{\"Value\":false}}}");
            Assert.AreEqual(UseServiceState.Disabled, ServiceHost.ReadUseServiceState(path));
            File.WriteAllText(path, "{\"properties\":{\"UseService\":\"true\"}}");
            Assert.AreEqual(UseServiceState.Enabled, ServiceHost.ReadUseServiceState(path));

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

}
