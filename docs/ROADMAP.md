# Roadmap

This roadmap records planned work so scope decisions stay visible. Dates are
intentionally omitted; versions move when the work is tested on real hardware.

## 1.3.0 — service mode, Simplified Chinese, diagnostics export

- Optional Windows system service mode (off by default) so the sign-in, lock
  and UAC screens can be shared. See [SERVICE_MODE.md](SERVICE_MODE.md).
- Simplified Chinese / English UI switching, defaulting to Simplified Chinese.
- One-click diagnostics export (Settings > About, or the diagnostic log
  window): a zip with the app version, system information, connection state,
  network latency readings, recent logs and redacted preferences. The
  pairing/security key, other key material and clipboard contents are never
  included.

## 1.4.0 — pairing experience and drag into the target app (planned)

Planned, not yet implemented:

- Smoother pairing and automatic discovery of other computers on the local
  network, so first-time setup needs less manual entry.
- Dragging files straight into the target application on the other computer,
  instead of only onto its desktop or a folder.

These ideas are inspired by the user experience of similar products. They will
be designed and implemented independently in this codebase; no code from
GPL-licensed products will be used, because this project is MIT-licensed.

## Code signing (parallel track)

Once this repository is public, apply for free open-source code signing
through SignPath so Windows SmartScreen and antivirus tools are less likely to
warn about the single-file executable and the optional service installation.
No code changes are planned for this in 1.3.0; it is a release-process task
that runs in parallel with development.

Prerequisites to prepare before applying:

- A public GitHub repository with the full source and build workflow.
- An OSI-approved license (this project is MIT) with copyright notices intact.
- Reproducible builds from the public workflow (GitHub Actions) so the signed
  artifact can be tied to a specific commit.
- A maintainer identity and contact that can complete SignPath's verification
  for open-source projects.
- Release notes that clearly describe what the program does, including the
  optional service mode and why administrator approval is requested.
