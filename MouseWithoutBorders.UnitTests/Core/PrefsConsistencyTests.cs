using System.Text.Json;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

/// <summary>
/// Prefs consistency across instances sharing one file: merged saves,
/// corrupt-file self-healing, deferred watcher reloads, the cross-process
/// lock, and the shared UseService interpretation.
/// </summary>
[TestClass]
public sealed class PrefsConsistencyTests
{
    private string directory = null!;
    private string path = null!;

    [TestInitialize]
    public void Setup()
    {
        directory = Path.Combine(Path.GetTempPath(), "MWB-PrefsConsistency", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "preferences.json");
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(directory, recursive: true);

    private static string Document(Action<MouseWithoutBordersSettings>? configure = null)
    {
        var settings = new MouseWithoutBordersSettings();
        settings.Properties.SecurityKey.Value = "base-key";
        configure?.Invoke(settings);
        return JsonSerializer.Serialize(settings, SettingsUtils.SerializerOptions);
    }

    [TestMethod]
    public void MergeOldSnapshotDoesNotOverwriteUseServiceOrLanguage()
    {
        string baseDocument = Document(s =>
        {
            s.Properties.UseService = false;
            s.Properties.Language = "zh-CN";
        });
        // This process only toggled an unrelated field; its snapshot still
        // carries the stale UseService/Language values.
        string ours = Document(s =>
        {
            s.Properties.UseService = false;
            s.Properties.Language = "zh-CN";
            s.Properties.DrawMouseCursor = false;
        });
        // Another instance turned service mode on and switched language.
        string disk = Document(s =>
        {
            s.Properties.UseService = true;
            s.Properties.Language = "en-US";
        });

        var merged = PortableSettingsStore.Parse(
            PortableSettingsStore.MergeDocuments(baseDocument, ours, disk, Array.Empty<string>()));

        Assert.IsTrue(merged.Properties.UseService);
        Assert.AreEqual("en-US", merged.Properties.Language);
        Assert.IsFalse(merged.Properties.DrawMouseCursor);
    }

    [TestMethod]
    public void MergeCombinesIndependentFieldChangesFromBothSides()
    {
        string baseDocument = Document();
        string ours = Document(s => s.Properties.ShareClipboard = false);
        string disk = Document(s => s.Properties.WrapMouse = true);

        var merged = PortableSettingsStore.Parse(
            PortableSettingsStore.MergeDocuments(baseDocument, ours, disk, Array.Empty<string>()));

        Assert.IsFalse(merged.Properties.ShareClipboard);
        Assert.IsTrue(merged.Properties.WrapMouse);
    }

    [TestMethod]
    public void MergeConflictOnProtectedFieldFollowsDiskUnlessExplicit()
    {
        string baseDocument = Document();
        string ours = Document(s => s.Properties.SecurityKey.Value = "our-key");
        string disk = Document(s => s.Properties.SecurityKey.Value = "disk-key");

        var unmarked = PortableSettingsStore.Parse(
            PortableSettingsStore.MergeDocuments(baseDocument, ours, disk, Array.Empty<string>()));
        Assert.AreEqual("disk-key", unmarked.Properties.SecurityKey.Value);

        var explicitMerge = PortableSettingsStore.Parse(
            PortableSettingsStore.MergeDocuments(baseDocument, ours, disk, new[] { "SecurityKey" }));
        Assert.AreEqual("our-key", explicitMerge.Properties.SecurityKey.Value);
    }

    [TestMethod]
    public void MergeWithoutBaseStillProtectsUseService()
    {
        string ours = Document(s => s.Properties.UseService = false);
        string disk = Document(s => s.Properties.UseService = true);

        var unmarked = PortableSettingsStore.Parse(
            PortableSettingsStore.MergeDocuments(null!, ours, disk, Array.Empty<string>()));
        Assert.IsTrue(unmarked.Properties.UseService);

        var explicitMerge = PortableSettingsStore.Parse(
            PortableSettingsStore.MergeDocuments(null!, ours, disk, new[] { "UseService" }));
        Assert.IsFalse(explicitMerge.Properties.UseService);
    }

    [TestMethod]
    public void SettingsSaveMergesExternalChangesAndAdoptsThem()
    {
        PortableSettingsStore.Write(path, Document(s => s.Properties.UseService = false));
        var settings = new MouseWithoutBorders.Class.Settings(new SettingsUtils(path), watchChanges: false);

        // Another instance enables service mode and switches language.
        PortableSettingsStore.Write(path, Document(s =>
        {
            s.Properties.UseService = true;
            s.Properties.Language = "en-US";
        }));

        settings.DrawMouse = false;
        settings.SaveSettingsSynchronously();

        var onDisk = PortableSettingsStore.Read(path);
        Assert.IsTrue(onDisk.Properties.UseService);
        Assert.AreEqual("en-US", onDisk.Properties.Language);
        Assert.IsFalse(onDisk.Properties.DrawMouseCursor);
        // The merged result is adopted in memory, not just on disk.
        Assert.IsTrue(settings.UseService);
        Assert.AreEqual("en-US", settings.Language);
    }

    [TestMethod]
    public void ExplicitUseServiceToggleWinsOverExternalChange()
    {
        PortableSettingsStore.Write(path, Document(s => s.Properties.UseService = false));
        var settings = new MouseWithoutBorders.Class.Settings(new SettingsUtils(path), watchChanges: false);

        PortableSettingsStore.Write(path, Document(s => s.Properties.UseService = true));

        // The user explicitly turns service mode off in this process.
        settings.UseService = false;

        Assert.IsFalse(PortableSettingsStore.Read(path).Properties.UseService);
        Assert.IsFalse(settings.UseService);
    }

    [TestMethod]
    public void CorruptPreferencesHealOnSaveAndServiceModeCanTurnOff()
    {
        PortableSettingsStore.Write(path, Document(s => s.Properties.UseService = true));
        var settings = new MouseWithoutBorders.Class.Settings(new SettingsUtils(path), watchChanges: false);

        File.WriteAllText(path, "broken { not json");
        // Stale corrupt backups are extra copies of the security key.
        File.WriteAllText(path + ".corrupt-old1", Document(s => s.Properties.SecurityKey.Value = "old-key-1"));
        File.WriteAllText(path + ".corrupt-old2", Document(s => s.Properties.SecurityKey.Value = "old-key-2"));

        // Saving (here: turning service mode off) must not be blocked forever
        // by the unparseable file.
        settings.UseService = false;

        var healed = PortableSettingsStore.Read(path);
        Assert.IsFalse(healed.Properties.UseService);
        Assert.AreEqual("base-key", healed.Properties.SecurityKey.Value);

        string[] corruptBackups = Directory.GetFiles(directory, "*.corrupt-*");
        Assert.AreEqual(1, corruptBackups.Length);
        Assert.AreEqual("broken { not json", File.ReadAllText(corruptBackups[0]));
    }

    [TestMethod]
    public void DeferredReloadIsRetriedAfterPauseEnds()
    {
        PortableSettingsStore.Write(path, Document());
        var settings = new MouseWithoutBorders.Class.Settings(new SettingsUtils(path), watchChanges: false);

        settings.PauseInstantSaving = true;
        PortableSettingsStore.Write(path, Document(s =>
        {
            s.Properties.SecurityKey.Value = "external-key";
            s.Properties.UseService = true;
        }));

        // Watcher fires while paused: consumed for now, but not lost.
        settings.UpdateSettingsFromJson();
        Assert.AreEqual("base-key", settings.MyKey);

        settings.PauseInstantSaving = false;
        for (int i = 0; i < 100 && settings.MyKey != "external-key"; i++)
        {
            System.Threading.Thread.Sleep(20);
        }

        Assert.AreEqual("external-key", settings.MyKey);
        Assert.IsTrue(settings.UseService);
    }

    [TestMethod]
    public async Task WriteWaitsForCrossProcessLock()
    {
        PortableSettingsStore.Write(path, Document());

        // Simulate another process holding the prefs lock.
        using var held = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var write = Task.Run(() => PortableSettingsStore.Write(
            path, Document(s => s.Properties.SecurityKey.Value = "locked-key")));

        await Task.Delay(300);
        Assert.IsFalse(write.IsCompleted);

        held.Dispose();
        await write.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("locked-key", PortableSettingsStore.Read(path).Properties.SecurityKey.Value);
    }

    [TestMethod]
    public void TryParseUseServiceSharesMonitorSemantics()
    {
        // Missing field/object: unavailable (null), never an explicit off --
        // the one shared semantics with the service monitor, so a partial
        // or older preferences file cannot stop the service.
        Assert.IsNull(PortableSettingsStore.TryParseUseService("{}"));
        Assert.IsNull(PortableSettingsStore.TryParseUseService("{\"properties\":{}}"));
        Assert.IsNull(PortableSettingsStore.TryParseUseService(
            "{\"properties\":null}"));

        // properties/UseService names are case-insensitive, plain or
        // wrapped boolean; the wrapper key is exact lowercase "value",
        // exactly as the main deserializer's converter reads it.
        Assert.AreEqual(true, PortableSettingsStore.TryParseUseService(
            "{\"PROPERTIES\":{\"useservice\":true}}"));
        Assert.IsNull(PortableSettingsStore.TryParseUseService(
            "{\"properties\":{\"UseService\":{\"VALUE\":true}}}"));
        Assert.AreEqual(false, PortableSettingsStore.TryParseUseService(
            "{\"properties\":{\"UseService\":{\"value\":false}}}"));

        // Duplicate keys: last wins, matching the deserializer, but an
        // invalid earlier occurrence still makes the document unavailable
        // because the deserializer throws on it.
        Assert.AreEqual(false, PortableSettingsStore.TryParseUseService(
            "{\"properties\":{\"UseService\":true,\"useservice\":false}}"));
        Assert.IsNull(PortableSettingsStore.TryParseUseService(
            "{\"properties\":{\"UseService\":\"true\",\"UseService\":false}}"));

        // Stringified booleans (plain, wrapped or nested) are rejected by
        // the main deserializer, so they are unavailable here too, never
        // an invented on/off the main program would refuse to load.
        Assert.IsNull(PortableSettingsStore.TryParseUseService(
            "{\"properties\":{\"UseService\":\"true\"}}"));
        Assert.IsNull(PortableSettingsStore.TryParseUseService(
            "{\"properties\":{\"UseService\":{\"value\":\"False\"}}}"));
        Assert.IsNull(PortableSettingsStore.TryParseUseService(
            "{\"properties\":{\"UseService\":{\"value\":{\"value\":true}}}}"));

        // Uninterpretable documents are unavailable, never an explicit off.
        Assert.IsNull(PortableSettingsStore.TryParseUseService("broken {"));
        Assert.IsNull(PortableSettingsStore.TryParseUseService(
            "{\"properties\":{\"UseService\":\"yes\"}}"));
        Assert.IsNull(PortableSettingsStore.TryParseUseService("[]"));
        Assert.IsNull(PortableSettingsStore.TryReadUseService(Path.Combine(directory, "missing.json")));
    }
}
