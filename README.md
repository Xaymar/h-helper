# H-Helper

An open-source control tool for MSI laptops, in the spirit of G-Helper for ASUS: one small tray
app instead of MSI Center. Windows only. GPL-3.0-or-later.

> **Status: v0.2, WMI only.** H-Helper talks to the laptop only through the firmware's own WMI data
> blocks and the keyboard's HID lighting controller. There is no kernel driver and no raw
> embedded-controller (EC) port access yet. The only supported model so far is the
> **MSI Alpha 15 B5EEK (board MS-158L)**.

## What it does

| Feature | State |
| --- | --- |
| CPU temperature, GPU/system temperature, fan duty, raw tachometers | Read |
| Hotkey and state-change events (Fn keys, brightness, mode changes) | Logged; related values re-read |
| Performance mode (Balanced, Quiet, Eco, Turbo), optionally per power source | After checks P1 and P2 |
| Fan mode (Auto, Silent) | Experimental, after checks F1 and F2 |
| Custom fan curves (six speed points; thresholds and the full-load point stay fixed) | Experimental, after checks F1 and F3 |
| Webcam on/off (firmware switch) | Experimental, after check C1 |
| Touchpad toggle (the Windows Ctrl + Win + F24 shortcut) | Always available |
| Keyboard RGB (effect and colour; speed and brightness after check R2) | Experimental, after check R1 |
| Battery calibration: charge, forced discharge on AC with a CPU load down to a floor, recharge | Experimental, after checks B1 and B2 |
| EC firmware string, mode selectors, flag bytes, raw battery values | Diagnostics tab |
| Report file (`HHelper.exe --report [file.json]`) | Read-only dump for bug reports and new models |
| Autostart | Logon scheduled task, elevated |

**First-use checks.** Every feature that writes is enabled only after its checks pass on this
laptop and firmware (Checks tab). Read-only checks run on start; the others change a setting
briefly, always put it back, and ask first.

**MSI Center.** While MSI Center's services run (MSIAPService, MSI.CentralServer), performance,
fan and calibration controls are off so the two tools do not fight; keyboard lighting is off while
LEDKeeper2 runs. H-Helper never stops or changes MSI's services.

Not yet: battery charge limit, Cooler Boost and Win/Fn swap. On MS-158L these need raw EC access;
they come in a later phase through the PawnIO ACPI EC module with H-Helper's own write allowlist.
GPU/MUX switching is out of scope for now.

## Requirements

- Windows 10 or 11, x64
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- Administrator rights: the MSI WMI blocks refuse normal users
- MSI Center does **not** need to be installed. H-Helper addresses the firmware's WMI blocks by
  GUID, so it does not depend on the class descriptions MSI Center installs.

## Safety model

All hardware access goes through one component, `MsiBroker` (`src/HHelper.Core/Broker`). The UI
can only make typed requests (telemetry, diagnostics, performance mode, fan mode, fan curve,
webcam, forced discharge for calibration, first-use checks). There is no "read or write any
instance" call.

- **Allowlist, not enumeration.** Each model profile lists exactly which (block, instance) pairs
  may be read. Anything else is refused. Blocks are never enumerated.
- **Hard rules in code**, independent of profiles (`SafetyRules.cs`): instances whose read has side
  effects are refused even if a profile lists them, and every writable instance has a ceiling in
  code (allowed values, allowed bits or a range): performance mode only 0xC0/0xC1/0xC2/0xC4, fan
  mode only bits 7/6/4, fan speeds 0..100 on instances 11..16, webcam only bit 1, forced
  discharge only bit 0. A profile that asks for more fails to load.
- **Keyboard lighting** sends only the two allowlisted queries and the set report; the bootloader
  and reset commands can not be built. Every set starts from the state the keyboard reports.
- **Model gate.** Nothing is read unless the SMBIOS board ID matches a profile.
- **Writes** need all of: the feature's first-use checks passed on this firmware, the user typed
  this laptop's board ID into Settings › Experimental controls (not needed for performance mode
  once P1 and P2 pass), and MSI Center is not running. Every write is read back; bit writes put
  the whole byte back if any other bit moved.
- **Fan curves.** The factory speeds are saved to `%ProgramData%\H-Helper\snapshots` before the
  first write. Return to Auto, exit and the next start after a crash restore them unless "keep
  curve" is on.
- **Battery calibration** keeps Windows' critical-battery action as a safety net (it must do
  something and sit below the floor), writes a run record to `%ProgramData%\H-Helper`, and
  registers a SYSTEM start-up task (`HHelper.exe --boot-check`) that restores an interrupted run.

## Adding a laptop

Every model difference lives in a JSON profile under `profiles/`, never in code. A profile names
the boards it matches, the WMI blocks by GUID, the allowlist, event codes and fan-table layout.
Each profile must be backed by a written spec in `docs/specs/` that says which instances are safe.
Run `HHelper.exe --report` on an unsupported laptop: it reads nothing hardware-specific there, but
the identity it records is the starting point.

## Building

```
dotnet build HHelper.sln -c Release
dotnet test tests/HHelper.Core.Tests
dotnet publish src/HHelper.App -c Release -p:PublishSingleFile=true -o publish
```

The core library and its tests also build and run on Linux; the app builds there with
`EnableWindowsTargeting` but only runs on Windows.

## Layout

```
profiles/             model profiles (JSON, embedded into the core library)
docs/specs/           functional specs the profiles and code are written from
src/HHelper.Core/     broker, checks, calibration, keyboard lighting, safety rules, profiles, Win32 transports (no UI)
src/HHelper.App/      WinForms tray app, layout built in code
tests/                unit tests against a fake transport
```

## How the hardware knowledge is obtained

Interfaces without public documentation are handled clean-room: one person observes the hardware,
a second writes a functional spec from those notes (no code, no vendor text), and a third writes
the code from the spec alone. Only the spec enters this repository. H-Helper contains no code or
text from MSI software.
