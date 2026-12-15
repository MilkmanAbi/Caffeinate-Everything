# Changelog

## 1.2.4

- With the lid closed, the built-in inputs are ignored while caffeinate keeps the PC running
  (`--ignore-lid`, `-m`, `-dismu`). In a bag the lid flexes, the screen presses on the keyboard and
  touchpad, and a touchscreen that is still on opens whatever it touches.
  - Touchscreen, pen and touchpad: an invisible window over the built-in display catches them. A mouse,
    remote control and external displays keep working.
  - Keyboard: many laptops already mute it with the lid closed. For the rest, its keys are blocked while
    no external display and no external keyboard is connected.
  - No admin rights, and no setting is changed: inputs come back when the lid opens or caffeinate ends,
    even if it is killed. If the PC doesn't report its lid, inputs stay on.
  - `--keep-input` turns this off.

## 1.2.3

- Fixed the background watcher (`caffeinate-agent.exe`) using a full CPU core and rewriting its journal
  file about 1,000 times a second for as long as caffeinate held. It woke itself up in a loop. It ran
  with `--ignore-lid`/`-m` (so also `-dismu` since 1.2.2), and on Modern Standby PCs with any hold that
  keeps the system awake without `-d`, such as plain `caffeinate`. It now sleeps until a caffeinate
  process starts or ends.
- Nothing wakes up periodically any more while holding. `-s` and `--battery-floor` polled every 5 and
  30 seconds; Windows now notifies them when the power source or battery level changes. `-t`, `--for` and
  `--until` checked the clock every 30 seconds; they now use one timer, which also counts time asleep.
- The once-a-day update check during a hold runs in its own short-lived process. Its networking code
  used to stay loaded for the rest of the hold (about 2 MB and an occasional wakeup).
- Less memory while holding. With `-dismu`, committed memory went from 17 MB to 5 MB: checking the
  agent no longer loads the whole exe twice. Memory only needed for startup is also handed back to
  Windows before waiting, which leaves about 0.6 MB resident (private), and 0.3 MB in the watcher.

## 1.2.2

- `-m` is now the same as `--ignore-lid`: it keeps the PC running with the lid closed (the lid
  close action is set to "do nothing" while holding, then put back). It still keeps the system awake
  like `-i`, so `-dismu` now also ignores the lid. Saved schedules that include `-m` ignore the lid too.

## 1.2.1

- `caffeinate --help` shows the macOS flag descriptions (`-d -i -m -s -u -t -w`) under the usage line
  again, with the Windows extended options further down.

## 1.2.0

- **Updates:**
  - `caffeinate --check-update` and `caffeinate --update`. They pick the arm64 or x64 build to match
    your PC and verify the download against the release's `SHA256SUMS.txt` before running it.
  - Installed copies update through the installer. Standalone exes replace themselves.
- **Update notice:** a once-a-day check that prints a one-line notice when a new version is out.
  It never blocks or slows caffeinate. Turn it off with `caffeinate --update-check off` or the
  installer checkbox.
- **Installer:**
  - Adds the update-check option.
  - Refreshes the windowless agent used by saved schedules on upgrade.
  - Ships the README, LICENSE and CHANGELOG.
- **Repository:** now Windows-only, building from the root, with a GitHub Actions build for both
  architectures and a `release.ps1`.
- `--version` shows the architecture.

1.1.0 has no updater, so updating from 1.1.0 to 1.2.0 is a one-time manual install. Run the 1.2.0
installer over it; it upgrades in place.

## 1.1.0

- **Installers** for x64 and arm64 (Inno Setup). They install per user with no admin rights by
  default, and add caffeinate to PATH.
- **New options:**
  - Holding: `--for`, `--until`, `--screen-off`, `--ignore-lid`, `--battery-floor`, `--hold-updates`.
  - Schedules: `--sleep`, `--wake`, `--at`, `--repeat`, `--name`, `--dry-run`.
  - Managing: `--status`, `--list`, `--remove`, `--pause-updates`, `--resume-updates`, `--restore`.
- **Help:** `--help` shows the macOS usage line, with the extended options below it.
- **Restoring settings:** every temporary setting change is journaled and restored however
  caffeinate ends: exit, Ctrl+C, closing the window, a kill, or a process-tree kill.

## 1.0.0

- First release: the macOS `caffeinate` CLI for Windows. Supports `-d -i -m -s -u -t -w` and the
  utility form, with BSD getopt parsing.
