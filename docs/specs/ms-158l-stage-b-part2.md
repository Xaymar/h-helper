# H-Helper stage B spec, part 2: MSI Center feature set on Shibela (MS-158L)

Stage: B (specification) of the clean-room process. Date: 2026-11-30.
Input: only the stage A report `stage-a-msi-center-plugins-20261130T220000-2204.md` (project files) and the part 1 spec
(`h-helper-probe/stage-b-spec.md`, published at https://claude.ai/artifact/JRhe62szFgzeWFYun1d6jv).
No MSI binaries, decompiled code, logs or MSI Center itself were opened for this document. It quotes no MSI code or text.
Stage C writes code from this document and part 1 only. If something is missing, stage C asks for a new stage A observation.

Part 1 stays in force (tags [S]/[I]/[H]/[L], the allowlist, snapshot-before-write, write-then-verify, experimental switch, model gate).
Section 9 lists exactly which part 1 rules this part amends.

## 0. Scope and phases

Features: performance mode, fan mode, fan curves, Cooler Boost, charge limit, battery calibration, webcam, Win/Fn swap,
touchpad toggle, keyboard RGB. Windows only. Model: MS-158L only (part 1 rule 10).
Out of scope: Win key lock (person's decision 2026-11-29), GPU switching, UEFI variable writes, keyboard backlight writes,
anything on the WMI2 layout (other models).

The features fall into three phases by the access path they need:

| Phase | Path | Needs a kernel driver? | Features |
|---|---|---|---|
| **W** | MSI WMI data blocks by GUID (part 1 mechanism) | no | performance mode, fan mode, fan curve speeds, webcam, battery calibration (basic) |
| **U** | plain user-mode Windows APIs | no | touchpad toggle, keyboard RGB (HID) |
| **E** | raw EC access | **yes** | charge limit, Cooler Boost, Win/Fn swap, calibration extras (lift charge limit, Cooler Boost during drain) |

W and U fit the person's WMI-only v1 decision (2026-11-25) and can be built now. E is a later phase and starts only after
the person decides on an EC route (section 7). Nothing in W or U may depend on E being present.

Confidence tags as in part 1. **[L]** here means stage A saw it live on Shibela (MSI's logs, registry or a person-run test).

## 1. Register map (Shibela, WMI1 layout)

| Feature | EC byte | Phase W path (block, instance) | Phase E path | Write rule | Tag |
|---|---|---|---|---|---|
| Performance mode | 0xF2 | MSI_System 7 | (EC 0xF2) | whole byte, one of the fixed values in 2.1 | [S] path, [I] meaning |
| Fan mode | 0xF4 | MSI_System 9 | (EC 0xF4) | read-modify-write of bits 7, 6, 4 only | [S] path, [I] meaning |
| CPU fan curve speeds | 0x72..0x77 | MSI_CPU 11..16 | | duty % per point | [S] path, [I] meaning |
| GPU fan curve speeds | 0x8A..0x8F | MSI_VGA 11..16 | | duty % per point | [S] path, [I] meaning |
| Keyboard backlight level | 0xF3 | MSI_System 8 | | read-only in this spec | [S] path, [I] meaning |
| Webcam | 0x2E bit 1 | MSI_Device 0 | | read-modify-write of bit 1 only | [S] path, [I] meaning |
| Webcam supported | 0x2F bit 1 | MSI_Device 1 | | read-only | [I] |
| Forced discharge on AC | 0xCF bit 0 | MSI_AP 0 | | see 4.3 | [L] works |
| Charge limit | 0xEF | none | EC 0xEF | (old & 0x80) or percent | [I] |
| Cooler Boost | 0x98 bit 7 | none | EC 0x98 | read-modify-write of bit 7 only | [I] |
| Win/Fn swap | 0xBF bit 4 | none | EC 0xBF | read-modify-write of bit 4 only, **single byte** | [I], polarity [H] |

Never use the WMI2 offsets (0xD2, 0xD3, 0xD4, 0xD7, EC 0xE8 for Win/Fn) on this model. On Shibela they are other, partly unnamed
bytes [S]. The layout is chosen by the model gate, not guessed.

## 2. Phase W features

### 2.1 Performance mode

- Interface: MSI_System instance 7 (EC 0xF2) [S].
- Values [I]: bit 7 = supported, bit 6 = active, bits 2..0 = mode. The byte written is always exactly one of:

| H-Helper mode | Byte |
|---|---|
| Balanced | 0xC0 |
| Quiet | 0xC1 |
| Eco | 0xC2 |
| Custom | 0xC3 (not offered in the UI; reserved) |
| Turbo | 0xC4 |

  0xC5 and 0xC6 exist in the value space but have no known meaning: never write them.
  H-Helper's own names are deliberate; the UI must not copy MSI's naming.
- Read: decode bits 2..0. If bits 7 and 6 are not both set, or bits 5..3 are not zero, or mode > 4, report "unknown mode"
  and disable writes for this feature until the next start (first-use check P1).
- Write: write the table value, then read back (part 1 rule 7). Retry up to 3 times, 500 ms apart, if the read-back differs; then fail and
  restore the previous value.
- Expected live value now: 0xC1 [H], since the person's current MSI setting maps to it.
- Power-source profiles: the user may pick one mode for AC and one for battery. On a Windows power-source change, apply the matching
  mode. Default: same mode on both (no automatic switching).

### 2.2 Fan mode

- Interface: MSI_System instance 9 (EC 0xF4) [S].
- Bits [I]: bit 7 = advanced (custom curve active), bit 4 = silent, bit 6 = cleared together with bit 7 when returning to auto. All other
  bits are preserved.
- Modes H-Helper offers:

| Fan mode | Change |
|---|---|
| Auto | clear bits 7, 6 and 4 |
| Silent | clear bits 7 and 6, set bit 4 |
| Custom curve | set bit 7, clear bit 4 (curve must be written first, 2.3) |

- Each change is read-modify-write followed by read-back.
- Bit 4 is an [H] for Shibela specifically: stage A saw it set only when a "silent" scenario is entered and skipped on models with TDP
  control. Offer Silent only after first-use check F2 passes.

### 2.3 Fan curve speeds

- Interface: CPU = MSI_CPU instances 11..16 (EC 0x72..0x77), GPU = MSI_VGA instances 11..16 (EC 0x8A..0x8F) [S].
  The seventh point (instance 17, EC 0x78 / 0x90) is read for display but **not written** (MSI never writes it [I]).
- Values: fan duty in percent, 0..100 [I]. The stock curve on Shibela is CPU 38, 43, 48, 54, 60, 70 and GPU 0, 43, 48, 54, 60, 70 [L, from
  the registry copy; first-use check F1 confirms against the live EC].
- Thresholds (MSI_CPU / MSI_VGA 5..10) stay **read-only**. MSI does not write them either [I], so the part 1 hysteresis concern is avoided.
- The curve only takes effect while fan mode bit 7 is set [I]. This answers part 1 Q3: write the speeds, then switch to "Custom curve".
- Validation (replaces the speed rules in part 1 section 3.6):
  - six values per fan, each 0..100, non-decreasing;
  - each point >= the factory snapshot's point at the same index minus 10, and never below the factory minimum
    (the GPU's first point may be 0 because the factory value is 0);
  - the last written point (index 6 of 6) >= the factory last point (never weaken full-load cooling).
- Leaving custom mode: switch fan mode to Auto, then write the factory snapshot speeds back, then verify.

### 2.4 Webcam on/off

- Interface: MSI_Device instance 0 (EC 0x2E), bit 1 [I]. 1 = camera enabled [H; first-use check C1].
- Supported only if MSI_Device instance 1 (EC 0x2F) bit 1 is set [I]. Otherwise hide the feature.
- Write rule: read the byte, change bit 1 only, write, read back, compare all other bits with the pre-read.
  If any other bit differs after the write, write the pre-read byte back with bit 1 restored to its old state and disable the feature.
  This is the only write ever allowed to MSI_Device 0 (bit 6 of the same byte is GPU-related and must never change).
- The webcam can also be flipped by the Fn hotkey on the EC side [I]. Re-read on MSI_Event codes that part 1 maps to EC 0x2E.

### 2.5 Battery calibration (basic)

See section 4. In phase W the calibration runs without lifting the charge limit and without Cooler Boost.

## 3. Phase U features

### 3.1 Touchpad toggle

- No EC or firmware involvement [I]. The toggle is the standard Windows precision-touchpad shortcut: synthesize key down for Left Ctrl,
  Left Win, F24, then key up in reverse order, as one input sequence (SendInput).
- Runs in the user's session (the UI process), not in the privileged component; injected input from a service does not reach the desktop.
- State is not readable this way. Show it as a "Toggle touchpad" action, not an on/off switch.

### 3.2 Keyboard RGB

- Device: USB HID, vendor 0x1462, product 0x1562 [L, present on Shibela]. Find it by HID enumeration with that VID/PID and use the
  collection that accepts 64-byte feature reports. If not found, hide the feature.
- Protocol (feature reports, 64 bytes including the report ID byte) [I]:
  - **Query**: buffer of 64 bytes filled with 0xCC; byte 0 = 0x01; byte 1 = command; byte 2 = sub-command. Send as feature report 1,
    then get feature report 1 for the answer.
    - command 0x91, sub 0x01: firmware version in answer bytes 4 and 5.
    - command 0x91, sub 0x02: current lighting state as a full 64-byte state buffer.
  - **Set**: feature report 2, a full 64-byte state buffer:

| Byte | Meaning | Allowed range |
|---|---|---|
| 0 | report ID, always 0x02 | 0x02 |
| 1 | unknown; copy from the state read back, never invent | as read |
| 2 | effect: 0 off, 1 static, 2 breathing, 3 flashing, 4 double flash, 5 colour cycle, 6 rainbow | 0..6 |
| 3 | parameter A, probably speed [H] | 0..2 |
| 4 | parameter B, probably brightness [H] | 0..10 |
| 5 | number of colours used | 1..7 |
| 6..26 | colours 0..6 as R, G, B | 0..255 |
| 27..63 | unknown; copy from the state read back | as read |

- **Command allowlist.** The tool may send only: query 0x91/0x01, query 0x91/0x02, and set (report 2). Commands 0x5A (bootloader) and
  0x5B (controller reset) must never be sent, and no other command byte may be sent either. Enforce this in the function that builds buffers,
  not only in the UI.
- **No built-in template.** MSI ships a default 64-byte template that stage A did not extract. H-Helper must not make one up. Every set
  starts from the state buffer returned by query 0x91/0x02, with only bytes 2..26 changed. If the query fails, refuse to write and say so.
  On first successful read, save that buffer to disk as the user's "factory" lighting state, for "Restore lighting".
- Presets: static / breathing / flash / double flash use 1 colour; colour cycle uses 7; off sets effect 0 and B = 0.
- After sleep or a device removal/arrival, re-open the device and re-send the last applied state.
- Admin rights: probably not needed for a vendor HID collection [H]. If opening fails as a normal user, route through the privileged
  component with the same allowlist.

## 4. Battery calibration

### 4.1 Goal and what is known

The fuel gauge relearns capacity after a full charge, a deep discharge and a full recharge. MSI's run on Shibela (2026-11-30) fixed the
person's invalid percentages: 90 % to 100 % in about 42 min, then 100 % to 8 % in 2 h 52 min on the stock passive load (about 21 W), then
recharge [L]. The only hardware lever is the forced-discharge flag, EC 0xCF bit 0 via MSI_AP instance 0: while set, the system runs from
the battery with the charger still plugged in, and Windows reports AC offline [L].

H-Helper's improvement (person's direction): shorten the discharge half with an artificial load, stop at a minimum-% floor, keep
Windows' own critical-battery protection on. The recharge half cannot be sped up meaningfully (180 W charger, 150 W system) [L, person].

### 4.2 Parameters

| Parameter | Default | Range | Note |
|---|---|---|---|
| Floor | 8 % | 5..15 % | 8 % is confirmed to make this gauge relearn [L]. Higher may not calibrate |
| Load | Medium | Off / Low / Medium / High | CPU worker threads, see 4.5 |
| Cooling assist | On | On / Off | Turbo plus Cooler Boost (phase E) or a temporary max fan curve (phase W) |
| CPU temperature limit | 90 °C | 80..95 °C | pauses load when exceeded |
| Quiet recharge | Off | On / Off | Eco performance + Silent fan during the recharge half |
| Refresh interval | 60 s | fixed | re-assert the discharge flag |

Expected discharge time: about 92 % of capacity at the chosen load. At ~21 W passive this was 2 h 52 min [L], so the usable capacity is
roughly 60 Wh [H]. Medium load is expected to roughly halve the time; show an estimate from the live discharge rate, smoothed over 5 minutes
(MSI's instantaneous estimate jumps between minutes and days [L]).

### 4.3 The forced-discharge flag

- Address MSI_AP **instance 0 by GUID and index only**. Never enumerate MSI_AP (part 1 rule 2: reading instance 1 writes EC 0xCE).
- Write rule: read the byte first and store it in the run record. Set = (stored with bit 0 set). Clear = (stored with bit 0 cleared).
  This preserves bit 2 and the unknown bits, which MSI's whole-byte write does not [I]. If stored bits other than bit 0 are zero, this is
  identical to MSI's proven write. If they are non-zero, log it, and first-use check B1 decides whether the gentler write works.
- Confirm by effect, not by read-back alone: within 15 s of setting, Windows must report AC offline and a discharge rate > 0. Otherwise
  clear the flag and abort with "the EC did not accept forced discharge".
- Re-assert every 60 s while discharging: read bit 0; if clear, log it and set it again. If it has to be re-set 3 times in 10 minutes,
  abort (something keeps clearing it).
- Whether the EC clears the flag by itself on reboot, sleep or replug is unknown [H]. The design assumes it may survive a crash or
  reboot (section 4.6).

### 4.4 State machine

```
states: Idle -> Precheck -> Charge -> Settle -> Discharge -> Recharge -> Restore -> Done
        any state -> Abort -> Restore -> Done (with reason)

Precheck:
    require AC online, battery present, model gate passed
    require Windows critical battery level < floor and critical action != "do nothing"
        (if not: refuse with a message; H-Helper never changes the critical action or level)
    require no other calibration tool running and MSI Center services not running (section 8)
    read and store in the run record (on disk, flushed):
        MSI_AP 0 byte, performance mode, fan mode, fan curve snapshot, charge limit (phase E),
        Cooler Boost (phase E), floor, start time
    request "system required" from Windows for the run (no sleep); the display may still turn off
    if phase E available: set charge limit to 100 (write rule in 5.1), else check it (see Charge)

Charge:
    normal AC charging until Windows reports 100 % or "fully charged"
    phase W only: if the battery stops gaining for 20 minutes below 100 %, tell the user that a charge limit is probably
        active (H-Helper cannot lift it without phase E) and offer: continue from here, or abort
Settle:
    wait 60 s on AC with no load

Discharge:
    set the forced-discharge flag (4.3); confirm by effect
    if cooling assist: set performance mode Turbo; then Cooler Boost on (phase E, only if first-use check B2 passed)
                       else (phase W) switch to a temporary curve with every point at the factory last point, fan mode Custom
    start the load (4.5)
    every 5 s:
        p = Windows battery percent
        if p <= floor: go to Recharge
        if CPU temperature (part 1 telemetry) > limit: pause load until it is 10 °C below the limit
        if AC truly unplugged by the user (charger removed, detected when the flag is cleared and AC stays offline): Abort
    every 60 s: re-assert the flag (4.3)
    every 60 s: write progress to the run record

Recharge:
    stop the load
    clear the forced-discharge flag; confirm Windows reports AC online within 15 s, else Abort
    restore cooling (Cooler Boost off, fan mode and curve from the run record)
    if quiet recharge: performance mode Eco and fan mode Silent, else the stored performance mode
    charge until Windows reports 100 % or "fully charged"

Restore (also the Abort path; every step runs even if an earlier one fails):
    stop the load
    clear the forced-discharge flag (write stored byte with bit 0 cleared); verify
    restore performance mode, fan mode, fan curve, Cooler Boost, charge limit from the run record; verify each
    release "system required"
    delete the run record
```

### 4.5 Load generator

- N worker threads at below-normal priority, N = logical CPU count for High, half for Medium, a quarter for Low. Each runs a tight
  floating-point loop in slices of 100 ms and checks a pause/stop flag between slices.
- The load runs in the privileged component's process (or a child it owns), so closing the UI does not stop the run but stopping the
  component does stop the load.
- GPU load is not part of this spec (later, if the person wants it).
- If the user starts using the machine heavily, the load does not need to change; the floor and temperature checks still apply.

### 4.6 Crash and reboot safety

- The run record on disk is the source of truth. On every start of the privileged component:
  - if a run record exists and no run is active: perform Restore from it and tell the user the last calibration was interrupted;
  - else, read MSI_AP 0 once; if bit 0 is set, clear it (bit 0 only) and log a warning. This covers a flag left by any other tool too.
- Install the privileged component so it starts at boot, before user logon, so the check above runs even if nobody logs in.
- Windows' critical-battery action stays on throughout (H-Helper never disables it; MSI does). That is the last-resort guard if H-Helper
  dies mid-discharge and the flag survives.
- H-Helper never launches MSI's calibration tool.

## 5. Phase E features (raw EC; later phase)

All three need a raw EC byte read and write (section 7). Each one is disabled until its first-use checks pass.

### 5.1 Charge limit

- EC 0xEF. Bits 6..0 = stop-charging percent; bit 7 = unknown, probably "limit enabled" [H]. Bit 7 is always preserved as read.
- Write: new = (old & 0x80) | percent. Read back and compare.
- Offered values: 100, 80, 60 (the only ones known to be used [I]). A custom percent 50..100 in steps of 5 is offered only behind the
  experimental switch and only after check L3.
- The EC restarts charging roughly 10 points below the limit [H]. H-Helper does not control the restart point; the UI says "stops at N %".
- Re-apply the stored limit on component start (the EC may not keep it across a full power loss [H]).

### 5.2 Cooler Boost

- EC 0x98 bit 7 (1 = on) [I]. Other bits preserved (bits 2 and 1 were seen set: live value 0x06 [L]).
- On: old | 0x80. Off: old & 0x7F. Read back.
- Safety: Cooler Boost is "more cooling", so failure modes are noise, not heat. Still, turn it off on exit unless the user pinned it.
- Interaction: while Cooler Boost is on, the fan mode and curve are left alone; turning it off returns to whatever fan mode was active.

### 5.3 Win/Fn swap

- EC 0xBF bit 4 [I]. Which state means "swapped" is unknown [H] (check K1).
- **Single-byte write only.** Never write a 16- or 32-bit value at 0xBF: that would also rewrite 0xC0..0xC2. Bits 0 and 1 of 0xBF have
  firmware names [S] and must be preserved like every other bit.
- MSI may also keep the swap in a UEFI variable so firmware remembers it. H-Helper writes no UEFI variables (part 1 decision), so the swap may
  reset on reboot [H]: re-apply the user's choice on component start and after resume from sleep.

## 6. First-use verification checks

Each feature has checks that run once per machine (results stored on disk with the EC firmware string). A feature is enabled only when its
checks pass. Read-only checks run automatically; checks that change state ask the user first and always restore.

| Id | Feature | Check | Pass | On fail |
|---|---|---|---|---|
| P1 | Perf mode | read MSI_System 7 | value in {0xC0..0xC4}; expected 0xC1 now | disable perf mode |
| P2 | Perf mode | with consent: write Turbo, wait 5 s, read back; run the 4.5 load for 30 s; compare CPU temp / fan duty with Quiet | read-back matches; Turbo shows higher fan duty or temp under the same load | disable, restore |
| F1 | Fan curve | read MSI_CPU/MSI_VGA 5..17 and MSI_System 9 | speeds non-decreasing 0..100, thresholds rising; fan mode bit 7 = 0 | disable fan features |
| F2 | Fan mode | with consent: Silent, then Auto; read MSI_System 9 after each | bits change as in 2.2 and nothing else changes | disable Silent |
| F3 | Fan curve | with consent: Custom with every point at the factory last point for 30 s | CPU fan duty (MSI_CPU 2) or tach rises | disable curve writes |
| C1 | Webcam | with consent: toggle bit 1, check Windows camera device presence/state, toggle back | camera disappears or reports off when the bit flips one way | disable webcam |
| B1 | Calibration | read MSI_AP 0 | bit 0 = 0; record other bits | if bit 0 = 1, clear it and warn |
| B2 | Calibration | with consent, on AC above 50 %: set flag for 30 s, then clear | AC offline and discharge rate > 0 within 15 s; AC online within 15 s after clear | disable calibration |
| L1 | Charge limit (E) | read EC 0xEF | low 7 bits in {60, 80, 100}; record bit 7 | disable charge limit |
| L2 | Charge limit (E) | with consent, on AC above 85 %: set 80, wait up to 5 min | Windows reports "plugged in, not charging"; then restore | disable charge limit |
| L3 | Custom limit (E) | as L2 with 75 | stops at 75 | offer only 60/80/100 |
| CB1 | Cooler Boost (E) | read EC 0x98 | bit 7 = 0 | disable |
| CB2 | Cooler Boost (E) | with consent: on for 15 s, then off | fan tach (part 1 3.7) or duty rises clearly within 10 s; back down after off | disable, write the pre-read byte back |
| K1 | Win/Fn (E) | read EC 0xBF, then with consent: ask the user to press the key labelled Win while a temporary keyboard hook listens | Win key event seen = bit 4's current state means "not swapped"; flip bit 4 and repeat; no Win event = swapped | disable |
| R1 | RGB | query 0x91/0x01 and 0x91/0x02 | both answer; byte 0 of state = 0x02 | disable RGB |
| R2 | RGB | with consent: breathing with A = 0, 1, 2 (5 s each), then static with B = 0, 5, 10; ask the user what changed | user confirms A = speed, B = brightness | keep A = 1 and B = 10 fixed, hide those sliders |

Answers to stage A's open questions come from P1, L1, L2, CB1, CB2, K1, B1 and R2; feed them back as stage A observations if they contradict this spec.

## 7. EC access route for phase E

**Decided by the person on 2026-11-30: option A, PawnIO's ACPI EC module**, with H-Helper's own allowlist on top. Options B to E below are kept for the record.

Phase E needs a byte read and write to EC registers 0xEF, 0x98 and 0xBF (and read of 0xF2/0xF4 as a cross-check). Windows has no user-mode path.

| Option | How | Security | Effort | Verdict |
|---|---|---|---|---|
| A. PawnIO | existing signed driver that runs small signed modules; use its ACPI EC module (port protocol, 0x62/0x66) | driver is generic, but modules are restricted to their own job [I]; H-Helper adds its own allowlist on top | low | **recommended** |
| B. Own minimal driver | KMDF driver that only accepts read/write of a hard-coded byte list over the EC port protocol | smallest attack surface | high: EV certificate, Microsoft attestation signing, ongoing maintenance | possible later |
| C. Physical-memory window | map 0xFC000800 + offset (what MSI does) | needs a general physical-memory driver: the exact risk H-Helper exists to remove | | reject |
| D. WinRing0 and similar | generic port/memory driver | known vulnerable, on Microsoft's driver blocklist | | reject |
| E. Stay WMI-only | no phase E | no new risk | none | charge limit, Cooler Boost, Win/Fn unavailable |

Whatever the route, the EC port protocol must:

```
function ec_read(addr):
    require addr in EC_ALLOWLIST_READ
    acquire the global EC lock (the route's own lock; plus ACPI global lock if the route offers it)
    wait until status(0x66).IBF == 0     (timeout 50 ms)
    out 0x66 <- 0x80                      # read command (ACPI standard)
    wait IBF == 0; out 0x62 <- addr
    wait status.OBF == 1; v = in 0x62
    release lock; return v

function ec_write(addr, value):
    require addr in EC_ALLOWLIST_WRITE    # {0xEF, 0x98, 0xBF} only
    lock; wait IBF == 0; out 0x66 <- 0x81 # write command (ACPI standard)
    wait IBF == 0; out 0x62 <- addr
    wait IBF == 0; out 0x62 <- value
    wait IBF == 0; release lock
    if ec_read(addr) != value: raise WriteVerifyFailed

on any timeout: release the lock, wait 100 ms, retry up to 3 times, then fail the operation (never partially continue)
```

Windows' own ACPI EC driver uses the same ports. Concurrent use can race [H]; keep each transaction short, never hold the lock across
sleeps, and verify every write by read-back. The bit-level helpers in section 5 are always read-modify-write on top of these.

## 8. Coexistence with MSI Center

MSI Center re-applies charge limit, performance mode and fan settings on start and on AC/DC changes [I]; two tools will fight.
On component start and before any write, check for MSI Center's service processes (MSIAPService, MSI.CentralServer and the Mystic Light
LEDKeeper2 process for RGB). If running: show a warning, and disable the conflicting H-Helper features until they stop. Never stop or
modify MSI's services.

## 9. Amendments to part 1

| Part 1 rule / section | Change |
|---|---|
| 3.12 "do not use" list | MSI_System 7 and 9 become read/write (2.1, 2.2). MSI_System 8 becomes read-only. MSI_AP 0 becomes read/write, bit 0 only, calibration and B1 only. MSI_Device 1 becomes read-only |
| Rule 5 (whole-byte flag instances read-only) | Exception: MSI_Device 0 bit 1 (webcam), with the verify rule in 2.4. MSI_Power 0 stays read-only |
| 3.6 fan curve | Speeds only (instances 11..16), thresholds stay read-only; new validation in 2.3; effect requires fan mode bit 7 |
| 3.9 Win/Fn candidate at EC 0xE8 | Withdrawn for this model: Win/Fn is EC 0xBF bit 4 (phase E). Keep MSI_Master_Battery 12 excluded |
| 4.1 out of scope | Performance mode and fan mode are reachable by WMI on this model (phase W). Charge limit, Cooler Boost stay raw-EC (phase E) |
| Rule 8 experimental switch | Still applies to every write in this part, except performance mode after P1 and P2 pass, and touchpad (no hardware write) |

## 10. Privileged component: new requests

```
GetPerfMode() / SetPerfMode(mode)                   # W
GetFanMode() / SetFanMode(auto|silent|custom)       # W
GetFanCurve(fan) / SetFanCurve(fan, six speeds)     # W (replaces part 1 shape)
GetWebcam() / SetWebcam(on)                         # W
StartCalibration(params) / GetCalibration() / CancelCalibration()   # W, uses E when present
RunFirstUseCheck(id)                                # W/E, consent given by the UI
GetChargeLimit() / SetChargeLimit(pct)              # E
GetCoolerBoost() / SetCoolerBoost(on)               # E
GetWinFnSwap() / SetWinFnSwap(swapped)              # E
(RGB and touchpad live in the user-mode UI process unless R1 shows admin is needed)
```

Each request maps to exactly one feature's rules above. There is still no generic "read/write instance" or "read/write EC byte" request.

## 11. Provenance

All register facts come from the stage A report named at the top, which records MSI behaviour as observations (offsets, bit values,
sequences) without code. Live facts come from MSI's own logs and registry on Shibela and the person's calibration run of 2026-11-30.
The EC port protocol in section 7 is the public ACPI specification's embedded-controller interface. H-Helper's mode names, the calibration
improvements, the first-use checks and the route comparison are this stage's own design.
