// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

using global::PowerToys.GPOWrapper;
using Microsoft.PowerToys.Settings.UI.Library;
using Microsoft.PowerToys.Settings.UI.Library.Utilities;

// <summary>
//     Application settings.
// </summary>
// <history>
//     2008 created by Truong Do (ductdo).
//     2009-... modified by Truong Do (TruongDo).
//     2023- Included in PowerToys.
// </history>
using Microsoft.Win32;
using MouseWithoutBorders.Core;
using Settings.UI.Library.Attributes;

using Lock = System.Threading.Lock;
using SettingsHelper = Microsoft.PowerToys.Settings.UI.Library.Utilities.Helper;

[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.Properties.Setting.Values.#LoadIntSetting(System.String,System.Int32)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.Properties.Setting.Values.#SaveSetting(System.String,System.Object)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.Properties.Setting.Values.#LoadStringSetting(System.String,System.String)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.Properties.Setting.Values.#SaveSettingQWord(System.String,System.Int64)", Justification = "Dotnet port with style preservation")]

namespace MouseWithoutBorders.Class
{
        internal class Settings
    {
        internal bool Changed;

        private readonly SettingsUtils _settingsUtils;
        private readonly Lock _loadingSettingsLock = new Lock();
        private readonly IFileSystemWatcher _watcher;

        private MouseWithoutBordersProperties _properties;
        private MouseWithoutBordersSettings _settings;

        // Last document known to be on disk; the merge base for the next save.
        private string _lastDocument;
        private volatile string _pendingDocument;
        private string _pendingBaseDocument;
        private HashSet<string> _pendingExplicitFields;
        private long _pendingSequence;
        private long _saveSequence;
        private long _latestCompletedSaveSequence;
        private readonly Lock _writeLock = new();

        // Fields this process deliberately set since _lastDocument. On a
        // both-sides-changed conflict these win over the disk value; every
        // other disk-wins field (UseService, Language, ...) follows the
        // newer on-disk value instead of this process's stale snapshot.
        // Guarded by _loadingSettingsLock.
        private readonly HashSet<string> _explicitFields = new(StringComparer.OrdinalIgnoreCase);

        // An external edit arrived while a save was pending, saving was
        // paused, or a reload failed transiently. The watcher event must not
        // be consumed and lost: this flag makes the writer / unpause / next
        // save retry the reload. Guarded by _loadingSettingsLock.
        private bool _reloadPending;
        private int _reloadScheduled;

        // Hook and motion threads must never wait for preferences on a slow
        // removable drive. Replace the entire read-only view after an edit.
        private sealed record InputFlags(bool MatrixOneRow, bool WrapMouse, int EasyMouse,
            bool BlockMouseAtScreenCorners, bool MoveMouseRelatively, bool KeyboardShortcutsEnabled,
            bool DrawMouseCursor, bool DrawMouseEx, bool EmergencyReturnEnabled, bool LiteUdp, bool ShowBackgroundNotifications);
        private volatile InputFlags _input;
        private void PublishInputFlags() => _input = new(_properties.MatrixOneRow, _properties.WrapMouse,
            _properties.EasyMouse.Value, _properties.BlockMouseAtScreenCorners, _properties.MoveMouseRelatively,
            _properties.KeyboardShortcutsEnabled, _properties.DrawMouseCursor, _properties.DrawMouseEx,
            _properties.EmergencyReturnEnabled, _properties.LiteUdp, _properties.ShowBackgroundNotifications);

        private bool _writerRunning;
        internal volatile bool SaveFailed;
        private bool _pauseInstantSaving;

        // Compound imported UI operations pause saves until their final commit.
        public bool PauseInstantSaving
        {
            get { lock (_loadingSettingsLock) { return _pauseInstantSaving; } }
            set
            {
                bool scheduleReload;
                lock (_loadingSettingsLock)
                {
                    _pauseInstantSaving = value;
                    scheduleReload = !value && _reloadPending;
                }

                if (scheduleReload)
                {
                    ScheduleReload();
                }
            }
        }

        // Caller must hold _loadingSettingsLock. Returns the side effects to
        // run after releasing it.
        private (bool SendMatrix, bool HideCursor, bool Reopen) AdoptSettingsLocked(
            MouseWithoutBordersSettings settings, string lastDocument, bool clearExplicitFields)
        {
            var previous = _properties;
            _settings = settings;
            _properties = settings.Properties;
            PublishInputFlags();
            _lastDocument = lastDocument;
            if (previous == null)
            {
                return default;
            }

            if (clearExplicitFields)
            {
                // The reload replaced our values; marks for the overwritten
                // edits must not let a later save win a conflict with them.
                _explicitFields.Clear();
            }

            if (!string.Equals(UiLanguage.Normalize(previous.Language),
                UiLanguage.Normalize(_properties.Language), StringComparison.Ordinal))
            {
                // External edit of the prefs file: follow it in the UI.
                string language = _properties.Language;
                Common.DoSomethingInUIThread(() => UiLanguage.SetLanguage(language));
            }

            return (
                previous.WrapMouse != _properties.WrapMouse
                    || !Enumerable.SequenceEqual(previous.MachineMatrixString, _properties.MachineMatrixString),
                previous.DrawMouseCursor && !_properties.DrawMouseCursor,
                previous.SecurityKey.Value != _properties.SecurityKey.Value);
        }

        // Network/UI callbacks must run outside the settings lock to avoid lock inversion.
        private void RunAdoptCallbacks((bool SendMatrix, bool HideCursor, bool Reopen) effects)
        {
            if (effects.HideCursor) CustomCursor.ShowFakeMouseCursor(int.MinValue, int.MinValue);
            if (effects.Reopen)
            {
                Encryption.MyKey = MyKey;
                SocketStuff.InvalidKeyFound = false;
                InitAndCleanup.ReopenSocketDueToReadError = true;
                Common.ReopenSockets(true);
            }
            if (effects.SendMatrix)
            {
                MachineStuff.MachineMatrix = null;
                MachineStuff.SendMachineMatrix();
            }
        }

        internal void UpdateSettingsFromJson()
        {
            (bool SendMatrix, bool HideCursor, bool Reopen) effects = default;
            lock (_loadingSettingsLock)
            {
                // A watcher notification for our own write must never roll back a
                // later in-memory edit or overwrite a pending save. But the
                // notification may also carry a real external edit, so remember
                // it and retry once the pending save / pause ends instead of
                // consuming and losing it.
                if (_properties != null && (_pendingDocument != null || _pauseInstantSaving))
                {
                    _reloadPending = true;
                    return;
                }

                _reloadPending = false;
                try
                {
                    if (_properties == null && !_settingsUtils.SettingsExists("MouseWithoutBorders"))
                        new MouseWithoutBordersSettings().Save(_settingsUtils);
                    var settings = _settingsUtils.GetSettingsOrDefault<MouseWithoutBordersSettings>("MouseWithoutBorders");
                    string document = JsonSerializer.Serialize(settings, SettingsUtils.SerializerOptions);
                    if (_properties != null && document == _lastDocument) return;

                    effects = AdoptSettingsLocked(settings, document, clearExplicitFields: true);
                }
                catch
                {
                    // Keep the reload owed: the next save completion, unpause
                    // or watcher event retries instead of dropping the edit.
                    _reloadPending = true;
                    throw;
                }
            }

            RunAdoptCallbacks(effects);
        }

        // Watcher entry point: an editor may still be mid-write, or the file
        // may be momentarily locked by a replace, so retry transient failures
        // with backoff before giving up (the reload stays pending even then).
        private void ReloadWithRetry()
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    UpdateSettingsFromJson();
                    return;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    if (attempt >= 3)
                    {
                        Logger.Log("Preferences reload rejected; keeping current settings: " + ex.Message);
                        return;
                    }

                    System.Threading.Thread.Sleep(200 << attempt);
                }
            }
        }

        private void ScheduleReload()
        {
            if (Interlocked.Exchange(ref _reloadScheduled, 1) == 1)
            {
                return;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    ReloadWithRetry();
                }
                finally
                {
                    Interlocked.Exchange(ref _reloadScheduled, 0);
                }
            });
        }

        // Caller must hold _loadingSettingsLock. Returns true when the mark
        // is new, so a failed save can undo exactly its own mark.
        private bool MarkExplicitField(string field) => _explicitFields.Add(field);

        private void UnmarkExplicitField(string field, bool wasAdded)
        {
            if (wasAdded)
            {
                _explicitFields.Remove(field);
            }
        }

        internal void SaveKeySynchronously(string key)
        {
            lock (_loadingSettingsLock)
            {
                string previous = _properties.SecurityKey.Value;
                bool marked = MarkExplicitField("SecurityKey");
                _properties.SecurityKey.Value = key;
                try { SaveSettingsSynchronously(); }
                catch
                {
                    _properties.SecurityKey.Value = previous;
                    UnmarkExplicitField("SecurityKey", marked);
                    throw;
                }
            }
        }

        internal void UpdateAppMode(string appMode)
        {
            lock (_loadingSettingsLock)
            {
                string previousAppMode = _settings.AppMode;
                bool previousLiteInstall = _settings.LiteInstall;
                bool markedAppMode = MarkExplicitField("appMode");
                bool markedLiteInstall = MarkExplicitField("liteInstall");
                _settings.AppMode = appMode;
                _settings.LiteInstall = false;
                try { SaveSettingsSynchronously(); }
                catch
                {
                    _settings.AppMode = previousAppMode;
                    _settings.LiteInstall = previousLiteInstall;
                    UnmarkExplicitField("appMode", markedAppMode);
                    UnmarkExplicitField("liteInstall", markedLiteInstall);
                    throw;
                }
            }
        }

        private string SnapshotDocument()
        {
            return JsonSerializer.Serialize(new MouseWithoutBordersSettings
            {
                Name = _settings.Name,
                Version = _settings.Version,
                AppMode = _settings.AppMode,
                LiteInstall = _settings.LiteInstall,
                Properties = _properties,
            }, SettingsUtils.SerializerOptions);
        }

        public void SaveSettings()
        {
            if (Common.RunOnLogonDesktop) return;
            lock (_loadingSettingsLock)
            {
                // Serialize while holding the owner lock: no mutable object crosses
                // to the worker, and one worker coalesces pending writes in order.
                // Capture the merge base and explicit-field marks with the
                // snapshot, so the worker merges against the state this
                // snapshot was taken from even if a synchronous save lands first.
                _pendingDocument = SnapshotDocument();
                _pendingBaseDocument = _lastDocument;
                _pendingExplicitFields = new HashSet<string>(_explicitFields, StringComparer.OrdinalIgnoreCase);
                _pendingSequence = ++_saveSequence;
                if (_writerRunning) return;
                _writerRunning = true;
                _ = Task.Run(WritePendingSettings);
            }
        }

        internal void SaveSettingsSynchronously()
        {
            if (Common.RunOnLogonDesktop) return;
            (bool SendMatrix, bool HideCursor, bool Reopen) effects = default;
            bool scheduleReload;
            lock (_loadingSettingsLock)
            {
                string document = SnapshotDocument();
                var explicitFields = new HashSet<string>(_explicitFields, StringComparer.OrdinalIgnoreCase);
                long sequence = ++_saveSequence;
                string finalDocument;
                lock (_writeLock)
                {
                    // Re-reads and field-merges the disk document under the
                    // cross-process lock: another instance's newer UseService /
                    // Language / key is not rolled back by this snapshot, and a
                    // corrupt disk file heals instead of blocking the save.
                    finalDocument = _settingsUtils.SaveSettingsMerged(
                        document, _lastDocument, explicitFields, "MouseWithoutBorders");
                }

                _latestCompletedSaveSequence = sequence;
                _explicitFields.ExceptWith(explicitFields);
                SaveFailed = false;
                _pendingDocument = null;
                _pendingBaseDocument = null;
                _pendingExplicitFields = null;
                if (finalDocument != document)
                {
                    // The merge adopted newer on-disk fields; follow them in memory.
                    effects = AdoptSettingsLocked(
                        PortableSettingsStore.Parse(finalDocument), finalDocument, clearExplicitFields: false);
                }
                else
                {
                    _lastDocument = finalDocument;
                }

                scheduleReload = _reloadPending;
            }

            // The caller may still hold the settings lock (compound setters),
            // so side effects run asynchronously rather than under it.
            if (effects != default)
            {
                _ = Task.Run(() => RunAdoptCallbacks(effects));
            }

            if (scheduleReload)
            {
                ScheduleReload();
            }
        }

        private void WritePendingSettings()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    while (true)
                    {
                        string document;
                        string baseDocument;
                        HashSet<string> explicitFields;
                        long sequence;
                        lock (_loadingSettingsLock)
                        {
                            document = _pendingDocument;
                            baseDocument = _pendingBaseDocument;
                            explicitFields = _pendingExplicitFields;
                            sequence = _pendingSequence;
                            if (document == null)
                            {
                                _writerRunning = false;
                                return;
                            }
                        }

                        string finalDocument = null;
                        lock (_writeLock)
                        {
                            // Never acquire the settings lock while holding the writer
                            // lock. A synchronous save may supersede a waiting snapshot.
                            if (ReferenceEquals(document, _pendingDocument))
                            {
                                finalDocument = _settingsUtils.SaveSettingsMerged(
                                    document, baseDocument, explicitFields, "MouseWithoutBorders");
                            }
                        }

                        if (finalDocument == null)
                        {
                            continue;
                        }

                        (bool SendMatrix, bool HideCursor, bool Reopen) effects = default;
                        bool done;
                        bool scheduleReload;
                        lock (_loadingSettingsLock)
                        {
                            if (explicitFields != null)
                            {
                                _explicitFields.ExceptWith(explicitFields);
                            }

                            if (_latestCompletedSaveSequence > sequence)
                            {
                                // A synchronous save landed after this snapshot
                                // was taken and already merged over (or past)
                                // this write; its adopted state is newer, so
                                // do not roll memory or the merge base back.
                                done = _pendingDocument == null;
                                if (done)
                                {
                                    _writerRunning = false;
                                }

                                scheduleReload = done && _reloadPending;
                            }
                            else
                            {
                                _latestCompletedSaveSequence = sequence;
                                SaveFailed = false;
                                if (ReferenceEquals(document, _pendingDocument))
                                {
                                    _pendingDocument = null;
                                    _pendingBaseDocument = null;
                                    _pendingExplicitFields = null;
                                }

                                // The written document is the new merge base even
                                // if adopting it into memory were to fail below.
                                _lastDocument = finalDocument;

                                // Adopt fields the merge took from disk, without
                                // clobbering edits made while the write ran: merge
                                // current memory against the written document.
                                string current = SnapshotDocument();
                                string adoptDocument = current == document
                                    ? finalDocument
                                    : PortableSettingsStore.MergeDocuments(
                                        document, current, finalDocument, _explicitFields);
                                if (adoptDocument != current)
                                {
                                    effects = AdoptSettingsLocked(
                                        PortableSettingsStore.Parse(adoptDocument),
                                        finalDocument,
                                        clearExplicitFields: false);
                                }
                                else
                                {
                                    _lastDocument = finalDocument;
                                }

                                done = _pendingDocument == null;
                                if (done)
                                {
                                    _writerRunning = false;
                                }

                                scheduleReload = done && _reloadPending;
                            }
                        }

                        RunAdoptCallbacks(effects);
                        if (scheduleReload)
                        {
                            ScheduleReload();
                        }

                        if (done)
                        {
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Log("Could not save preferences: " + ex.Message);
                }
                System.Threading.Thread.Sleep(500);
            }
            lock (_loadingSettingsLock)
            {
                _writerRunning = false;
                if (_pendingDocument == null) return;
                SaveFailed = true;
            }
            if (Common.MainForm != null)
            {
                Common.DoSomethingInUIThread(() => Common.ShowToolTip(
                    "Preferences could not be saved. Check that the preferences file and folder are writable, then apply your changes again.",
                    10000, ToolTipIcon.Error));
            }
        }

        internal Settings() : this(SettingsUtils.Default, watchChanges: true) { }

        internal Settings(SettingsUtils settingsUtils, bool watchChanges)
        {
            _settingsUtils = settingsUtils;
            UpdateSettingsFromJson();
            if (watchChanges)
            {
                _watcher = SettingsHelper.GetFileWatcher("MouseWithoutBorders", "settings.json", ReloadWithRetry);
            }
        }

        internal string Username { get; set; }

        internal bool IsMyKeyRandom { get; set; }

        internal string MachineMatrixString
        {
            get => string.Join(",", MachineLayout);
            set => MachineLayout = value.Split(',');
        }

        // Keep the JSON array intact, even when a name is pasted from another app.
        internal string[] MachineLayout
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.MachineMatrixString.ToArray();
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    if (value.Length != MachineStuff.MAX_MACHINE || !value.All(MachineStuff.ValidTileName))
                        throw new ArgumentException("Invalid computer layout.", nameof(value));
                    MarkExplicitField("MachineMatrixString");
                    _properties.MachineMatrixString = new List<string>(value);
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal string MachinePoolString
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.MachinePool.Value;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    if (!value.Equals(_properties.MachinePool.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        _properties.MachinePool.Value = value;
                    }
                }
            }
        }

        internal string MyID => Application.ProductName + " Application";

        internal string MyIdEx => Application.ProductName + " Application-Ex";

        internal bool ShareClipboard
        {
            get
            {
                if (GPOWrapper.GetConfiguredMwbClipboardSharingEnabledValue() == GpoRuleConfigured.Disabled)
                {
                    return false;
                }

                lock (_loadingSettingsLock)
                {
                    return _properties.ShareClipboard;
                }
            }

            set
            {
                if (ShareClipboardIsGpoConfigured)
                {
                    return;
                }

                lock (_loadingSettingsLock)
                {
                    _properties.ShareClipboard = value;
                }
            }
        }

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal bool ShareClipboardIsGpoConfigured => GPOWrapper.GetConfiguredMwbClipboardSharingEnabledValue() == GpoRuleConfigured.Disabled;

        internal bool TransferFile
        {
            get
            {
                if (GPOWrapper.GetConfiguredMwbFileTransferEnabledValue() == GpoRuleConfigured.Disabled)
                {
                    return false;
                }

                lock (_loadingSettingsLock)
                {
                    return _properties.TransferFile;
                }
            }

            set
            {
                if (TransferFileIsGpoConfigured)
                {
                    return;
                }

                lock (_loadingSettingsLock)
                {
                    _properties.TransferFile = value;
                }
            }
        }

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal bool TransferFileIsGpoConfigured => GPOWrapper.GetConfiguredMwbFileTransferEnabledValue() == GpoRuleConfigured.Disabled;

        internal bool MatrixOneRow
        {
            get => _input.MatrixOneRow;

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.MatrixOneRow = value;
                    PublishInputFlags();
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal bool MatrixCircle
        {
            get => _input.WrapMouse;

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.WrapMouse = value;
                    PublishInputFlags();
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal int EasyMouse
        {
            get => _input.EasyMouse;

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.EasyMouse.Value = value;
                    PublishInputFlags();
                    if (!PauseInstantSaving)
                    {
                        // Easy Mouse can be enabled or disabled through a shortcut, so a save is required.
                        SaveSettings();
                    }
                }
            }
        }

        internal bool BlockMouseAtCorners
        {
            get => _input.BlockMouseAtScreenCorners;

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.BlockMouseAtScreenCorners = value;
                    PublishInputFlags();
                }
            }
        }

        internal bool DisableEasyMouseWhenForegroundWindowIsFullscreen
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.DisableEasyMouseWhenForegroundWindowIsFullscreen;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.DisableEasyMouseWhenForegroundWindowIsFullscreen = value;
                }
            }
        }

        internal HashSet<string> EasyMouseFullscreenSwitchBlockExcludedApps
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.EasyMouseFullscreenSwitchBlockExcludedApps.Value;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.EasyMouseFullscreenSwitchBlockExcludedApps.Value = value;
                }
            }
        }

        internal string Enc(string st, bool dec, DataProtectionScope protectionScope)
        {
            if (st == null || st.Length < 1)
            {
                return string.Empty;
            }

            byte[] ep = Common.GetBytesU(st);
            byte[] rv, st2;

            if (dec)
            {
                st2 = Convert.FromBase64String(st);
                rv = ProtectedData.Unprotect(st2, ep, protectionScope);
                return Common.GetStringU(rv);
            }
            else
            {
                st2 = Common.GetBytesU(st);
                rv = ProtectedData.Protect(st2, ep, protectionScope);
                return Convert.ToBase64String(rv);
            }
        }

        internal string MyKey
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    if (_properties.SecurityKey.Value.Length != 0)
                    {
                        Logger.LogDebug("Security key loaded.");
                        return _properties.SecurityKey.Value;
                    }
                    else
                    {
                        string randomKey = Encryption.CreateDefaultKey();
                        _properties.SecurityKey.Value = randomKey;

                        return randomKey;
                    }
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    MarkExplicitField("SecurityKey");
                    _properties.SecurityKey.Value = value;
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal int MyKeyDaysToExpire
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return int.MaxValue; // TODO(@yuyoyuppe): do we still need expiration mechanics now?
                }
            }
        }

        // Note(@htcfreek): Settings UI CheckBox is disabled in frmMatrix.cs > FrmMatrix_Load()
        // Note(@htcfreek): If this settings gets implemented in the future we need a Group Policy for it!
        internal bool DisableCAD
        {
            get
            {
                return false;
            }
        }

        // Note(@htcfreek): Settings UI CheckBox is disabled in frmMatrix.cs > FrmMatrix_Load()
        // Note(@htcfreek): If this settings gets implemented in the future we need a Group Policy for it!
        internal bool HideLogonLogo
        {
            get
            {
                return false;
            }
        }

        internal bool HideMouse
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.HideMouseAtScreenEdge;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.HideMouseAtScreenEdge = value;
                }
            }
        }

        internal bool BlockScreenSaver
        {
            get
            {
                if (GPOWrapper.GetConfiguredMwbDisallowBlockingScreensaverValue() == GpoRuleConfigured.Enabled)
                {
                    return false;
                }

                lock (_loadingSettingsLock)
                {
                    return _properties.BlockScreenSaverOnOtherMachines;
                }
            }

            set
            {
                if (BlockScreenSaverIsGpoConfigured)
                {
                    return;
                }

                lock (_loadingSettingsLock)
                {
                    _properties.BlockScreenSaverOnOtherMachines = value;
                }
            }
        }

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal bool BlockScreenSaverIsGpoConfigured => GPOWrapper.GetConfiguredMwbDisallowBlockingScreensaverValue() == GpoRuleConfigured.Enabled;

        internal bool MoveMouseRelatively
        {
            get => _input.MoveMouseRelatively;

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.MoveMouseRelatively = value;
                    PublishInputFlags();
                }
            }
        }

        internal string LastPersonalizeLogonScr
        {
            get
            {
                return string.Empty;
            }
        }

        internal uint DesMachineID
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return (uint)_properties.MachineID.Value;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.MachineID.Value = (int)value;
                }
            }
        }

        internal int LastX
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.LastX.Value;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    Common.LastX = value;
                    _properties.LastX.Value = value;
                }
            }
        }

        internal int LastY
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.LastY.Value;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    Common.LastY = value;
                    _properties.LastY.Value = value;
                }
            }
        }

        internal int PackageID
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.PackageID.Value;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.PackageID.Value = value;
                }
            }
        }

        internal bool FirstRun
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.FirstRun;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.FirstRun = value;
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal int HotKeySwitchMachine
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.HotKeySwitchMachine.Value;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.HotKeySwitchMachine.Value = value;
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal bool KeyboardShortcutsEnabled
        {
            get => _input.KeyboardShortcutsEnabled;

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.KeyboardShortcutsEnabled = value;
                    PublishInputFlags();
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal HotkeySettings HotKeySwitch2AllPC
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.Switch2AllPCShortcut;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.Switch2AllPCShortcut = value;
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal HotkeySettings HotKeyToggleEasyMouse
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.ToggleEasyMouseShortcut;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.ToggleEasyMouseShortcut = value;
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal HotkeySettings HotKeyLockMachine
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.LockMachineShortcut;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.LockMachineShortcut = value;
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal HotkeySettings HotKeyReconnect
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.ReconnectShortcut;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.ReconnectShortcut = value;
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal int HotKeyExitMM
        {
            get
            {
                return 0;
            }
        }

        private int switchCount;

        internal int SwitchCount
        {
            get
            {
                return switchCount;
            }

            set
            {
                switchCount = value;
                if (!PauseInstantSaving)
                {
                    SaveSettings();
                }
            }
        }

        internal int DumpObjectsLevel => 6;

        internal int TcpPort => _properties.TCPPort.Value;

        internal bool DrawMouse
        {
            get => _input.DrawMouseCursor;

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.DrawMouseCursor = value;
                    PublishInputFlags();
                }
            }
        }

        [CmdConfigureIgnore]
        internal bool DrawMouseEx
        {
            get => _input.DrawMouseEx;

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.DrawMouseEx = value;
                    PublishInputFlags();
                }
            }
        }

        internal string DefaultReceivingFolder
        {
            get { lock (_loadingSettingsLock) return _properties.DefaultReceivingFolder; }
        }

        internal bool AutoCloseTransferWindow
        {
            get { lock (_loadingSettingsLock) return _properties.AutoCloseTransferWindow; }
        }

        internal void SetDefaultReceivingFolder(string folder)
        {
            folder = TransferReceivePreferences.NormalizeFolder(folder);
            lock (_loadingSettingsLock)
            {
                string previous = _properties.DefaultReceivingFolder;
                _properties.DefaultReceivingFolder = folder;
                try { SaveSettingsSynchronously(); }
                catch { _properties.DefaultReceivingFolder = previous; throw; }
            }
        }

        internal bool EmergencyReturnEnabled
        {
            get => _input.EmergencyReturnEnabled;
        }

        internal void SetEmergencyReturnEnabled(bool enabled)
        {
            lock (_loadingSettingsLock)
            {
                bool previous = _properties.EmergencyReturnEnabled;
                _properties.EmergencyReturnEnabled = enabled;
                try { SaveSettingsSynchronously(); }
                catch { _properties.EmergencyReturnEnabled = previous; throw; }
                PublishInputFlags();
            }
        }

        internal string Language
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return UiLanguage.Normalize(_properties.Language);
                }
            }
        }

        internal void SetLanguage(string language)
        {
            lock (_loadingSettingsLock)
            {
                string previous = _properties.Language;
                bool marked = MarkExplicitField("Language");
                _properties.Language = UiLanguage.Normalize(language);
                try { SaveSettingsSynchronously(); }
                catch
                {
                    _properties.Language = previous;
                    UnmarkExplicitField("Language", marked);
                    throw;
                }
            }
        }

        internal bool LiteUdp
        {
            get => _input.LiteUdp;
        }

        internal void SetLiteUdp(bool enabled)
        {
            lock (_loadingSettingsLock)
            {
                bool previous = _properties.LiteUdp;
                _properties.LiteUdp = enabled;
                try { SaveSettingsSynchronously(); }
                catch { _properties.LiteUdp = previous; throw; }
                PublishInputFlags();
            }
        }

        internal bool OpenReceivedFolder
        {
            get { lock (_loadingSettingsLock) return _properties.OpenReceivedFolder; }
        }

        internal void SetOpenReceivedFolder(bool enabled)
        {
            lock (_loadingSettingsLock)
            {
                bool previous = _properties.OpenReceivedFolder;
                _properties.OpenReceivedFolder = enabled;
                try { SaveSettingsSynchronously(); }
                catch { _properties.OpenReceivedFolder = previous; throw; }
            }
        }

        internal void SetAutoCloseTransferWindow(bool enabled)
        {
            lock (_loadingSettingsLock)
            {
                bool previous = _properties.AutoCloseTransferWindow;
                _properties.AutoCloseTransferWindow = enabled;
                try { SaveSettingsSynchronously(); }
                catch { _properties.AutoCloseTransferWindow = previous; throw; }
            }
        }

        internal bool ReverseLookup
        {
            get
            {
                if (GPOWrapper.GetConfiguredMwbValidateRemoteIpValue() == GpoRuleConfigured.Enabled)
                {
                    return true;
                }
                else if (GPOWrapper.GetConfiguredMwbValidateRemoteIpValue() == GpoRuleConfigured.Disabled)
                {
                    return false;
                }

                lock (_loadingSettingsLock)
                {
                    return _properties.ValidateRemoteMachineIP;
                }
            }

            set
            {
                if (ReverseLookupIsGpoConfigured)
                {
                    return;
                }

                lock (_loadingSettingsLock)
                {
                    _properties.ValidateRemoteMachineIP = value;
                }
            }
        }

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal bool ReverseLookupIsGpoConfigured => GPOWrapper.GetConfiguredMwbValidateRemoteIpValue() == GpoRuleConfigured.Enabled || GPOWrapper.GetConfiguredMwbValidateRemoteIpValue() == GpoRuleConfigured.Disabled;

        internal bool SameSubNetOnly
        {
            get
            {
                if (GPOWrapper.GetConfiguredMwbSameSubnetOnlyValue() == GpoRuleConfigured.Enabled)
                {
                    return true;
                }
                else if (GPOWrapper.GetConfiguredMwbSameSubnetOnlyValue() == GpoRuleConfigured.Disabled)
                {
                    return false;
                }

                lock (_loadingSettingsLock)
                {
#if PORTABLE_SINGLE_FILE
                    // Removed legacy prefix filter; explicit managed policy above still applies.
                    return false;
#else
                    return _properties.SameSubnetOnly;
#endif
                }
            }

            set
            {
                if (SameSubNetOnlyIsGpoConfigured)
                {
                    return;
                }

                lock (_loadingSettingsLock)
                {
                    _properties.SameSubnetOnly = value;
                }
            }
        }

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal bool SameSubNetOnlyIsGpoConfigured => GPOWrapper.GetConfiguredMwbSameSubnetOnlyValue() == GpoRuleConfigured.Enabled || GPOWrapper.GetConfiguredMwbSameSubnetOnlyValue() == GpoRuleConfigured.Disabled;

        internal string Name2IP
        {
            get
            {
                if (GPOWrapper.GetConfiguredMwbDisableUserDefinedIpMappingRulesValue() == GpoRuleConfigured.Enabled)
                {
                    return string.Empty;
                }

                lock (_loadingSettingsLock)
                {
                    return _properties.Name2IP.Value;
                }
            }

            set
            {
                if (Name2IpIsGpoConfigured)
                {
                    return;
                }

                lock (_loadingSettingsLock)
                {
                    _properties.Name2IP.Value = value;
                }
            }
        }

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal bool Name2IpIsGpoConfigured => GPOWrapper.GetConfiguredMwbDisableUserDefinedIpMappingRulesValue() == GpoRuleConfigured.Enabled;

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal string Name2IpPolicyList => GPOWrapper.GetConfiguredMwbPolicyDefinedIpMappingRules();

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal bool Name2IpPolicyListIsGpoConfigured => !string.IsNullOrWhiteSpace(Name2IpPolicyList);

        internal bool FirstCtrlShiftS
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    return _properties.FirstCtrlShiftS;
                }
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.FirstCtrlShiftS = value;
                }
            }
        }

        // Was a value read from registry on original Mouse Without Border, but default should be true. We wrongly released it as false, so we're forcing true here.
        // This value wasn't changeable from UI, anyway.
        internal bool StealFocusWhenSwitchingMachine => true;

        private string deviceId;

        internal string DeviceId
        {
            get
            {
                string newGuid = Guid.NewGuid().ToString();

                if (deviceId == null || deviceId.Length != newGuid.Length)
                {
                    string defaultId = newGuid;
                    lock (_loadingSettingsLock)
                    {
                        _properties.DeviceID = defaultId;
                        deviceId = _properties.DeviceID.Value;

                        if (deviceId.Equals(defaultId, StringComparison.OrdinalIgnoreCase))
                        {
                            return _properties.DeviceID.Value;
                        }
                    }
                }

                return deviceId;
            }
        }

        private int? machineId;

        internal int MachineId
        {
            get
            {
                lock (_loadingSettingsLock)
                {
                    machineId ??= (machineId = _properties.MachineID.Value).Value;

                    if (machineId == 0)
                    {
                        var newMachineId = Encryption.Ran.Next();
                        _properties.MachineID.Value = newMachineId;
                        machineId = newMachineId;
                        if (!PauseInstantSaving)
                        {
                            SaveSettings();
                        }
                    }
                }

                return machineId.Value;
            }

            set
            {
                lock (_loadingSettingsLock)
                {
                    _properties.MachineID.Value = value;
                    machineId = value;
                    if (!PauseInstantSaving)
                    {
                        SaveSettings();
                    }
                }
            }
        }

        internal bool OneWayControlMode => false;

        internal bool OneWayClipboardMode => false;

        // Never inherit the obsolete upstream flag. Existing portable copies
        // were silent at the tray even if that flag happened to be set.
        internal bool ShowClipNetStatus => _input?.ShowBackgroundNotifications == true;

        internal void SetBackgroundNotifications(bool enabled)
        {
            lock (_loadingSettingsLock)
            {
                bool previous = _properties.ShowBackgroundNotifications;
                if (previous == enabled) return;
                _properties.ShowBackgroundNotifications = enabled;
                try { SaveSettingsSynchronously(); }
                catch { _properties.ShowBackgroundNotifications = previous; throw; }
                PublishInputFlags();
            }
        }

        internal bool ShowOriginalUI
        {
            get
            {
                if (GPOWrapper.GetConfiguredMwbUseOriginalUserInterfaceValue() == GpoRuleConfigured.Disabled)
                {
                    return false;
                }

                lock (_loadingSettingsLock)
                {
                    return _properties.ShowOriginalUI;
                }
            }

            set
            {
                if (GPOWrapper.GetConfiguredMwbUseOriginalUserInterfaceValue() == GpoRuleConfigured.Disabled)
                {
                    return;
                }

                lock (_loadingSettingsLock)
                {
                    _properties.ShowOriginalUI = value;
                }
            }
        }

        // If starting the service fails, work in not service mode.
        internal bool UseService
        {
            get
            {
                if (GPOWrapper.GetConfiguredMwbAllowServiceModeValue() == GpoRuleConfigured.Disabled)
                {
                    return false;
                }

                lock (_loadingSettingsLock)
                {
                    return _properties.UseService;
                }
            }

            set
            {
                if (AllowServiceModeIsGpoConfigured)
                {
                    return;
                }

                lock (_loadingSettingsLock)
                {
                    bool previous = _properties.UseService;
                    // Explicit toggle: this value wins a merge conflict with a
                    // concurrent disk edit; an unmarked stale snapshot would not.
                    bool marked = MarkExplicitField("UseService");
                    _properties.UseService = value;
                    if (!PauseInstantSaving)
                    {
                        // The service host and a restarted copy read this flag from
                        // disk, so it must be durable before the UI offers a restart;
                        // the coalesced async writer could still hold the old value.
                        try { SaveSettingsSynchronously(); }
                        catch
                        {
                            _properties.UseService = previous;
                            UnmarkExplicitField("UseService", marked);
                            throw;
                        }
                    }
                }
            }
        }

        [CmdConfigureIgnore]
        [JsonIgnore]
        internal bool AllowServiceModeIsGpoConfigured => GPOWrapper.GetConfiguredMwbAllowServiceModeValue() == GpoRuleConfigured.Disabled;

        // Note(@htcfreek): Settings UI CheckBox is disabled in frmMatrix.cs > FrmMatrix_Load()
        internal bool SendErrorLogV2
        {
            get
            {
                return false;
            }
        }
    }

    public static class Setting
    {
        internal static Settings Values = new Settings();
    }
}
