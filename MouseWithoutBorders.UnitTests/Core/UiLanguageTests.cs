// Licensed under the MIT license.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

[TestClass]
public sealed class UiLanguageTests
{
    [TestCleanup]
    public void RestoreEnglish() => UiLanguage.SetLanguage(UiLanguage.English);

    [TestMethod]
    public void NormalizeDefaultsToChinese()
    {
        Assert.AreEqual(UiLanguage.Chinese, UiLanguage.Normalize(null));
        Assert.AreEqual(UiLanguage.Chinese, UiLanguage.Normalize(""));
        Assert.AreEqual(UiLanguage.Chinese, UiLanguage.Normalize("fr-FR"));
        Assert.AreEqual(UiLanguage.Chinese, UiLanguage.Normalize("zh-CN"));
        Assert.AreEqual(UiLanguage.English, UiLanguage.Normalize("en-US"));
        Assert.AreEqual(UiLanguage.English, UiLanguage.Normalize("EN-us"));
    }

    [TestMethod]
    public void NewPreferencesDefaultToChineseAndServiceOff()
    {
        var properties = new MouseWithoutBordersProperties();
        Assert.AreEqual(UiLanguage.Chinese, properties.Language);
        Assert.IsFalse(properties.UseService);
    }

    [TestMethod]
    public void TextTranslatesAndFallsBackToEnglish()
    {
        UiLanguage.SetLanguage(UiLanguage.Chinese);
        Assert.AreEqual("文件传输", UiLanguage.Text("File Transfers"));
        Assert.AreEqual("安装", UiLanguage.Text("Installation"));
        Assert.AreEqual("Some untranslated string", UiLanguage.Text("Some untranslated string"));
        Assert.AreEqual("已连接到 PC1", UiLanguage.Format("Connected to {0}", "PC1"));

        UiLanguage.SetLanguage(UiLanguage.English);
        Assert.AreEqual("File Transfers", UiLanguage.Text("File Transfers"));
    }

    [TestMethod]
    public void ManagedSuffixAndDefaultTooltipCompose()
    {
        UiLanguage.SetLanguage(UiLanguage.Chinese);
        StringAssert.EndsWith(
            UiLanguage.Text("Check computer names against DNS [Managed]"), "[由策略管理]");
        string tip = UiLanguage.Text("Share copied text and images between PCs.\n\nDefault: On.");
        StringAssert.Contains(tip, "默认值：开。");
    }

    [TestMethod]
    public void SetLanguageChangesUiCultureOnly()
    {
        var before = CultureInfo.CurrentCulture;
        UiLanguage.SetLanguage(UiLanguage.Chinese);
        Assert.AreEqual("zh-CN", CultureInfo.CurrentUICulture.Name);
        Assert.AreEqual(before.Name, CultureInfo.CurrentCulture.Name);
    }

    [TestMethod]
    public void ApplyRoundTripsAndSkipsUserData()
    {
        using var form = new System.Windows.Forms.Form { Text = "File Transfers" };
        var label = new System.Windows.Forms.Label { Text = "Installation" };
        var path = new System.Windows.Forms.Label
        {
            Text = "Installation",
            Tag = "UserData",
        };
        var editor = new System.Windows.Forms.TextBox { Text = "Installation" };
        form.Controls.AddRange(new System.Windows.Forms.Control[] { label, path, editor });

        UiLanguage.SetLanguage(UiLanguage.Chinese);
        UiLanguage.Apply(form);
        Assert.AreEqual("文件传输", form.Text);
        Assert.AreEqual("安装", label.Text);
        Assert.AreEqual("Installation", path.Text);
        Assert.AreEqual("Installation", editor.Text);

        UiLanguage.SetLanguage(UiLanguage.English);
        UiLanguage.Apply(form);
        Assert.AreEqual("File Transfers", form.Text);
        Assert.AreEqual("Installation", label.Text);
    }

    [TestMethod]
    public void TrayMenuApplySkipsMachineNames()
    {
        using var menu = new System.Windows.Forms.ContextMenuStrip();
        var settings = new System.Windows.Forms.ToolStripMenuItem("&Settings");
        var machine = new System.Windows.Forms.ToolStripMenuItem("File Transfers")
        {
            Tag = "MACHINE: File Transfers",
        };
        menu.Items.AddRange(new System.Windows.Forms.ToolStripItem[] { settings, machine });

        UiLanguage.SetLanguage(UiLanguage.Chinese);
        UiLanguage.Apply(menu.Items);
        Assert.AreEqual("设置(&S)", settings.Text);
        Assert.AreEqual("File Transfers", machine.Text);

        UiLanguage.SetLanguage(UiLanguage.English);
        UiLanguage.Apply(menu.Items);
        Assert.AreEqual("&Settings", settings.Text);
    }

    [TestMethod]
    public void TranslationTableIsCompleteAndConsistent()
    {
        var table = UiLanguage.TranslationTable;
        Assert.IsTrue(table.Count > 400, "Expected the merged translation table to be embedded.");
        foreach (var (english, chinese) in table)
        {
            Assert.IsFalse(string.IsNullOrWhiteSpace(english));
            Assert.IsFalse(string.IsNullOrWhiteSpace(chinese), english);
            var expected = Placeholders(english);
            var actual = Placeholders(chinese);
            CollectionAssert.AreEquivalent(expected, actual, english);
        }

        foreach (string key in new[]
        {
            "Machine Setup", "Other Options", "IP Mappings", "Network", "Installation", "About",
            "File Transfers", "System service mode (optional)", "Install and enable service…",
            "Uninstall service…", "Cancel all", "Pause all", "Clear finished",
            "Service mode is off. No service is installed.",
        })
        {
            Assert.IsTrue(table.ContainsKey(key), key);
        }
    }

    [TestMethod]
    public void OldPreferencesWithoutLanguageParseAsChinese()
    {
        var settings = new MouseWithoutBordersSettings();
        string json = JsonSerializer.Serialize(settings, SettingsUtils.SerializerOptions);
        using var document = JsonDocument.Parse(json);
        var root = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        var properties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            root["properties"].GetRawText())!;
        properties.Remove("Language");
        root["properties"] = JsonSerializer.SerializeToElement(properties);
        string oldJson = JsonSerializer.Serialize(root);

        var parsed = PortableSettingsStore.Parse(oldJson);
        Assert.AreEqual(UiLanguage.Chinese, parsed.Properties.Language);
    }

    [TestMethod]
    public void InvalidLanguageInPreferencesNormalizesInsteadOfRejecting()
    {
        var settings = new MouseWithoutBordersSettings();
        settings.Properties.Language = "not-a-language";
        string json = JsonSerializer.Serialize(settings, SettingsUtils.SerializerOptions);
        var parsed = PortableSettingsStore.Parse(json);
        Assert.AreEqual(UiLanguage.Chinese, parsed.Properties.Language);

        settings.Properties.Language = UiLanguage.English;
        json = JsonSerializer.Serialize(settings, SettingsUtils.SerializerOptions);
        parsed = PortableSettingsStore.Parse(json);
        Assert.AreEqual(UiLanguage.English, parsed.Properties.Language);
    }

    [TestMethod]
    public void EasyMouseActivationIsIdentifiedByIndexNotCaption()
    {
        // The combo captions are translated, so selection must round-trip
        // through the index in both languages. Matching the English caption
        // against Chinese items used to clear the selection every second.
        foreach (string language in new[] { UiLanguage.Chinese, UiLanguage.English })
        {
            UiLanguage.SetLanguage(language);
            using var combo = new System.Windows.Forms.ComboBox
            {
                DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList,
            };
            combo.Items.AddRange(new object[]
            {
                UiLanguage.Text("Always"), UiLanguage.Text("Hold Ctrl"), UiLanguage.Text("Hold Shift"),
            });
            foreach (var option in new[] { EasyMouseOption.Enable, EasyMouseOption.Ctrl, EasyMouseOption.Shift })
            {
                combo.SelectedIndex = FrmMatrix.PortableEasyMouseActivationIndex(option);
                Assert.AreEqual(option, FrmMatrix.PortableEasyMouseOptionAt(combo.SelectedIndex), language);
            }
        }

        Assert.AreEqual(0, FrmMatrix.PortableEasyMouseActivationIndex(EasyMouseOption.Disable));
        Assert.AreEqual(EasyMouseOption.Enable, FrmMatrix.PortableEasyMouseOptionAt(-1));
        Assert.AreEqual(EasyMouseOption.Enable, FrmMatrix.PortableEasyMouseOptionAt(99));
    }

    [TestMethod]
    public void DynamicTransferAndStatusCaptionsTranslate()
    {
        UiLanguage.SetLanguage(UiLanguage.Chinese);
        Assert.AreEqual("等待连接…", UiLanguage.Text("Waiting…"));
        Assert.AreEqual("● 连接错误", UiLanguage.Text("● Connection error"));
        Assert.AreEqual("3 个文件", UiLanguage.Format("{0} files", 3));
        Assert.AreEqual("2 个文件夹", UiLanguage.Format("{0} folders", 2));
        Assert.AreEqual("✓  已发送 3 个文件", UiLanguage.Format("✓  {0} files sent", 3));
        Assert.AreEqual("✓  已接收 1 个文件", UiLanguage.Format("✓  {0} file received", 1));
        Assert.AreEqual("✓  已完成", UiLanguage.Text("✓  Completed"));
        Assert.AreEqual("4 个项目", UiLanguage.Format("{0} items", 4));
        Assert.AreEqual("文件", UiLanguage.Text("files"));

        UiLanguage.SetLanguage(UiLanguage.English);
        Assert.AreEqual("Waiting…", UiLanguage.Text("Waiting…"));
        Assert.AreEqual("3 files", UiLanguage.Format("{0} files", 3));
    }

    private static string[] Placeholders(string text) =>
        Regex.Matches(text, @"\{\d+\}").Select(match => match.Value).Distinct().ToArray();
}
