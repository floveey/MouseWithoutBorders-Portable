# Optional system service mode and UI language

This build keeps the portable product as the default and adds two opt-in
capabilities adapted from the lyqcvb standalone build:

- **Optional Windows service mode** for the sign-in, lock and UAC screens.
  It is off by default; nothing is installed until the user enables it in
  **Settings → Installation** and approves the administrator (UAC) prompt.
- **Simplified Chinese / English UI switching**, defaulting to Simplified
  Chinese. The selector sits at the top of the Settings window (and on the
  first-launch window), takes effect immediately, and is saved as the
  `Language` field in `MouseWithoutBorders.prefs.json`.

Everything else from the portable edition is unchanged: one self-contained
`MouseWithoutBorders.exe`, preferences beside the EXE (or in the per-user
install folder), encrypted transport, the file-transfer queue with resume,
the Network latency page, and the existing wire protocol. No new network
ports, phone services or telemetry were added; PowerToys telemetry remains
a no-op.

## How service mode works

The service host is the same single-file executable, started by the service
control manager as:

```text
"MouseWithoutBorders.exe" --service --prefs "<path to MouseWithoutBorders.prefs.json>"
```

- Service name: `MouseWithoutBorders.Portable.Service` (deliberately not the
  PowerToys name, so an existing PowerToys/standalone service is never
  repointed). Display name: *Mouse Without Borders (Portable)*.
- Account: LocalSystem, auto-start, so the sign-in screen works after a cold
  boot. This differs from the upstream demand-start one-shot launcher, which
  cannot cover the first sign-in after boot.
- The service stays resident as a small monitor. It launches this executable
  as SYSTEM on the `winlogon` desktop of the active console session
  (sign-in / lock / UAC) and, once a user is signed in, on the `default`
  desktop, then relaunches either instance if it disappears. The bridging
  mechanism is the upstream one: duplicate the winlogon process token and
  `CreateProcessAsUser` with `winsta0\<desktop>`.
- Child instances are started as
  `"MouseWithoutBorders.exe" winlogon --prefs "<prefs>"` (or `default`), so
  the SYSTEM instances read and write **the same preferences file and
  security key** as the interactive copy. The prefs path is also mirrored to
  `HKLM\SOFTWARE\MouseWithoutBordersPortable` (`PrefsPath`,
  `ExecutablePath`) as a fallback.
- At install time the elevated maintenance command grants SYSTEM and the
  installing user modify access to the preferences folder and file, because
  settings saves use a temporary file plus replace in that folder.
- If the preferences say service mode is off (`UseService: false`), the
  service stops itself instead of launching anything. A crash-loop guard
  limits relaunches per desktop.
- Installing, repairing and uninstalling run the same EXE elevated
  (`--install-service` / `--uninstall-service`) after a UAC prompt.
  `--start-service`, `--stop-service` and `--service-status` need no
  elevation. The service DACL lets the installing user start/stop it without
  elevation, which the logon desktop requires.

Security note: the portable folder is normally writable by your user
account, and a LocalSystem service runs whatever executable is registered.
Any program running as your user could replace the executable in that folder
and gain SYSTEM privileges at the next service start. Only enable service
mode on a trusted single-user machine, and keep the folder somewhere other
accounts cannot write.

Keep the portable folder in a fixed local location while service mode is
on. Moving or deleting it breaks the service; Settings → Installation can
repair the registration to point at the current copy.

## Logs and rollback

- Service log: `MouseWithoutBorders.service.log` beside the preferences
  file (rotated to `.previous` at 1 MB), falling back to
  `%ProgramData%\MouseWithoutBorders\MouseWithoutBorders.service.log`.
- Application log: `%TEMP%\MouseWithoutBorders\Logs\MouseWithoutBorders.log`.
- Rollback: **Settings → Installation → Uninstall service…**, approve UAC,
  then exit the SYSTEM instance if prompted and start the app normally.
  Preferences and logs are kept. Uninstalling the installed copy first
  requires removing the service, so Windows does not keep trying to start a
  deleted program.

## Two-PC test checklist

Use the same build and the same security key on both PCs.

1. Confirm normal desktop switching, clipboard and file transfer work with
   service mode off on both PCs.
2. Enable service mode on both PCs (Settings → Installation), approve UAC,
   restart the app when offered.
3. Lock one PC (Win+L) and move the mouse/keyboard across from the other;
   type the PIN/password on the lock screen.
4. Trigger a UAC prompt on the controlled PC and answer it from the other
   PC's keyboard/mouse.
5. Unlock, then sign out and back in; repeat the lock test.
6. Restart one PC and, before signing in, control its sign-in screen from
   the other PC.
7. Check clipboard, file transfer, tray and Settings saving still work
   while the default-desktop instance runs as SYSTEM.
8. Uninstall the service on one PC and confirm normal mode still works.

Until this checklist passes on real hardware, do not claim lock-screen or
UAC support as verified; a compile-only success does not prove it.
