// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Forms;

namespace MouseWithoutBorders.Class
{
    /// <summary>
    /// Simplified Chinese / English UI switching.
    /// </summary>
    /// <remarks>
    /// English captions stay in the Designer and code as the source text and double as
    /// dictionary keys into the embedded <c>*Translations.json</c> resources. A missing
    /// entry falls back to the English source, so an untranslated string can never break
    /// the UI. <see cref="Apply(Control, ToolTip[])"/> remembers each control's original
    /// English caption the first time it sees it, which makes switching back and forth
    /// lossless without rebuilding windows. Adapted from the lyqcvb standalone build.
    /// </remarks>
    internal static class UiLanguage
    {
        internal const string Chinese = "zh-CN";
        internal const string English = "en-US";

        private static readonly Dictionary<string, string> Translations = LoadTranslations();
        private static readonly ConditionalWeakTable<object, Dictionary<string, string>> OriginalText = new();

        internal static string Language { get; private set; } = Chinese;

        /// <summary>Raised after <see cref="SetLanguage"/> actually changes the language.</summary>
        internal static event EventHandler Changed;

        internal static string Normalize(string language) =>
            string.Equals(language, English, StringComparison.OrdinalIgnoreCase) ? English : Chinese;

        internal static void SetLanguage(string language)
        {
            string normalized = Normalize(language);
            bool changed = !string.Equals(Language, normalized, StringComparison.Ordinal);
            Language = normalized;
            // UI resources follow the selected language; number, network and date formats do not change.
            var culture = CultureInfo.GetCultureInfo(Language);
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentUICulture = culture;
            if (changed)
            {
                Changed?.Invoke(null, EventArgs.Empty);
            }
        }

        internal static string Text(string english)
        {
            if (Language == English || string.IsNullOrEmpty(english))
            {
                return english;
            }

            if (Translations.TryGetValue(english, out string translated)
                || Translations.TryGetValue(english.Trim(), out translated))
            {
                return translated;
            }

            foreach (string suffix in new[] { " [Managed]", " [Unsupported!]" })
            {
                if (english.EndsWith(suffix, StringComparison.Ordinal))
                {
                    return Text(english[..^suffix.Length]) + Text(suffix);
                }
            }

            // Option tooltips are composed as "<explanation>\n\nDefault: <value>."
            // before the first Apply, so translate the two parts separately.
            const string defaultMarker = "\n\nDefault: ";
            int marker = english.IndexOf(defaultMarker, StringComparison.Ordinal);
            if (marker >= 0 && english.EndsWith(".", StringComparison.Ordinal))
            {
                string value = english[(marker + defaultMarker.Length)..^1];
                return Text(english[..marker]) + "\n\n默认值：" + Text(value) + "。";
            }

            if (english.StartsWith("Default: ", StringComparison.Ordinal)
                && english.EndsWith(".", StringComparison.Ordinal))
            {
                return "默认值：" + Text(english["Default: ".Length..^1]) + "。";
            }

            return english;
        }

        /// <summary>Translates a format template, then formats it with the current culture.</summary>
        internal static string Format(string englishTemplate, params object[] args) =>
            string.Format(CultureInfo.CurrentCulture, Text(englishTemplate), args);

        /// <summary>The loaded translation table, exposed for integrity tests.</summary>
        internal static IReadOnlyDictionary<string, string> TranslationTable => Translations;

        private static string Original(object owner, string property, string value)
        {
            var values = OriginalText.GetOrCreateValue(owner);
            if (!values.TryGetValue(property, out string original))
            {
                original = value;
                values.Add(property, original);
            }

            return original;
        }

        /// <summary>
        /// Forgets the remembered original caption of a control whose English text is
        /// legitimately rewritten at runtime (for example a status label), so the next
        /// <see cref="Apply(Control, ToolTip[])"/> re-reads it.
        /// </summary>
        internal static void ForgetOriginal(object owner)
        {
            if (owner != null)
            {
                OriginalText.Remove(owner);
            }
        }

        internal static void Apply(Control root, params ToolTip[] toolTips)
        {
            if (root == null)
            {
                return;
            }

            // Editable values are user data, even when they happen to match an English caption.
            if (!Equals(root.Tag, "UserData") && (root is Label or ButtonBase or GroupBox or TabPage
                || root is TextBox { ReadOnly: true, Name: "textBoxDNS" }))
            {
                root.Text = Text(Original(root, "Text", root.Text));
            }

            if (root is System.Windows.Forms.Form form && !Equals(form.Tag, "UserData"))
            {
                form.Text = Text(Original(form, "Text", form.Text));
            }

            if (root is ListView listView)
            {
                foreach (ColumnHeader column in listView.Columns)
                {
                    column.Text = Text(Original(column, "Text", column.Text));
                }
            }

            if (root is ImageButton)
            {
                root.Invalidate();
            }

            foreach (ToolTip toolTip in toolTips)
            {
                if (toolTip == null)
                {
                    continue;
                }

                string tip = toolTip.GetToolTip(root);
                if (!string.IsNullOrEmpty(tip) || OriginalText.TryGetValue(root, out var known)
                    && known.ContainsKey("Tip:" + toolTip.GetHashCode()))
                {
                    toolTip.SetToolTip(root, Text(Original(root, "Tip:" + toolTip.GetHashCode(), tip)));
                }
            }

            foreach (Control child in root.Controls)
            {
                if (child is Machine machine)
                {
                    machine.RefreshLanguage();
                }
                else
                {
                    Apply(child, toolTips);
                }
            }
        }

        internal static void Apply(ToolStripItemCollection items)
        {
            foreach (ToolStripItem item in items)
            {
                // Runtime computer entries carry user-defined machine names.
                if (item.Tag is string tag && tag.StartsWith("MACHINE: ", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(item.Text))
                {
                    item.Text = Text(Original(item, "Text", item.Text));
                }

                if (!string.IsNullOrEmpty(item.ToolTipText))
                {
                    item.ToolTipText = Text(Original(item, "Tip", item.ToolTipText));
                }

                if (item is ToolStripMenuItem menu)
                {
                    Apply(menu.DropDownItems);
                }
            }
        }

        private static Dictionary<string, string> LoadTranslations()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var assembly = typeof(UiLanguage).Assembly;
            foreach (string name in assembly.GetManifestResourceNames().Where(name => name.EndsWith("Translations.json", StringComparison.Ordinal)))
            {
                using var stream = assembly.GetManifestResourceStream(name);
                if (stream == null)
                {
                    continue;
                }

                foreach (var pair in JsonSerializer.Deserialize<Dictionary<string, string>>(stream))
                {
                    result[pair.Key] = pair.Value;
                }
            }

            return result;
        }
    }
}
