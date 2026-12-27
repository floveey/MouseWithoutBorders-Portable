// Licensed under the MIT license.
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.VisualStudio.TestTools.UnitTesting;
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

        Assert.AreEqual("\"" + Exe + "\" winlogon --prefs \"" + Prefs + "\"", commandLine);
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
}
