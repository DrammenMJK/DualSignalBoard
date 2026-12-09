# Plan: Phase 3

Collects Phase 3 scope as it's decided, same pattern as `PLAN_Phase2.md`.

## 1. Site scale: 9 boards

Declared facts from the site owner:

1. **9 boards total**, all built around the MCP23017 like FCSBR/FCSBL, but
   each genuinely different, not variations pulled from a shared template.
2. Of those 9: **6 are SCB** (drive switch motors — "switches/penser", the
   physical points themselves, matching the old Pens A-Z naming), **2 are
   SVB** (stillverk — operator panel switches only, driving nothing directly;
   "stillverk" is the interlocking/panel-control side, not the motor side —
   corrected from an earlier misreading in this doc), **1 is combined**
   (drives switch motors *and* reads operator panel switches on the same
   physical board). 6+2+1 = 9.
3. **Three boards are built so far:** Fossli Motors Hoyre, Fossli Motors
   Venstre and Vallekilen Motors. `boards.json` uses these names.
4. **The status LED is optional** on every board. `statusLedBit` may be left
   out in `boards.json`.
5. **Only one board has a dreieskive** — matches what's already built
   (`DreieskivePins` nullable, only FCSBR populates it). No further change
   needed here specifically.
6. **Done:** the board topology is declared in `boards.json`
   (`BoardConfig.Load()`), no longer compiled into `BoardConfig.cs`.
7. *(Removed: outdated. The boards are listed in 1.3 and section 3.)*

### 1.1 Motor drive: one pin or two

How the pins are stored is replaced by section 3. The hardware facts below
still hold.

1. *(Replaced by 3.4.3: both pins of a two-pin motor are stored.)*
2. *(Replaced by 3.5.4: no board-level flag; each motor lists its pins.)*
3. **Same H-bridge driver circuit either way.** The difference is upstream:
   one-pin boards generate the second H-bridge line from an **external
   inverter** (FSCB's 74HC14, see `PLAN_Phase1.md`). Two-pin boards drive
   both lines directly from the MCP23017, no inverter.
4. **Two inverter variants exist**: one needs an enable step after
   power-up, the other doesn't. A board with the needs-enabling variant
   declares its inverter-enable pin (`inverterEnable`), set as an output in
   `hardware.json`.
5. *(First cut for Vallekilen Motors: in the working tree, never committed.
   Reworked under section 3.)*

### 1.2 Combined boards

*(Removed: board categories go, see 3.5.4. A board is described by the
devices it declares.)*

### 1.3 Per-board facts, as described by the site owner (7 of 8 boards so far)

Counts and facilities, not yet full switch labels (those come later per the
site owner) except where already scanned:

| Board | Switch motors | Notable |
|---|---|---|
| Fossli Motors Hoyre | 4 (`1`,`3`,`5/6`,`7` — already scanned) | 1 dreieskive, 1 status LED |
| Fossli Motors Venstre | 3 (`101`,`2`,`4` — already scanned) | 1 signal (3 lamps, 3 bits — see below), 1 status LED |
| Sidespor Motors | 3 (`H102`,`H104`,`H106`) | 1 status LED. Being rebuilt "rather equal to Vallekilen Motors" (Port-A-only MCP variant, see "Pin-level addressing") — pin layout TBD. |
| Havna Motors | 8 (labels TBD) | **all 8 motors are two-bit drive** — the first real two-bit board, no longer hypothetical (see "Motor drive" section above). Motors live on one MCP23017, feedback on the *other* — a clean chip-per-role split, not mixed per-switch. |
| Vallekilen Motors | 1 (`V1/4`), two-bit drive on Port A bits 0-1 (held like every other motor output; `00` = uninitialized, not a rest state) | Everything on Port A, Port B unused: signal (3 lamps) on bits 2-4; bits 5-7 = 2 feedback bits + 1 panel moment switch moved here from the Vallekilen panel (Motor Scan finds which: the two bits that change when the motor is driven are feedback). No status LED for now. |
| Fossli Stillverk (SVB) | n/a | 10 toggle switches + 1 moment switch (11 total) + 19 LEDs |
| Havna Stillverk (SVB) | n/a | 9 switches + 20 LEDs |
| Vallekilen Stillverk (Combined) | has a motor driver too (count and pins TBD) | Panel switches + LEDs, plus motor drive — placed here to keep cables short. Details TBD. |

Site owner's own words: "Some of the LEDs on the SVBs have different
purposes, I'll come back to that later" — intentionally incomplete, not a
gap to chase down yet.

### 1.4 Schema gaps

1. **Signal** (3 lamps: Red/Green1/Green2): *done.* `signalBits` in
   `boards.json`, used by Fossli Motors Venstre. Moves to pins in 3.5.4.
2. **SVB switches/LEDs**: pure-SVB boards (Fossli Stillverk, Havna Stillverk)
   need to declare switch counts (with a toggle-vs-moment distinction) and LED
   counts — `BoardDeclaration` currently carries nothing for SVB-category
   boards beyond name/category/bus/chips.

Point 2 is still open, waiting for Vallekilen Stillverk and the LED-purpose
breakdown.

### 1.5 Still open

1. *(Code naming detail, `BoardSvb`. Settled during implementation; nothing
   for the site owner.)*
2. *(Answered by 3.5.4: devices declared with pins in `boards.json`.)*

## 2. Multi-chip SCB support

*(Covered by section 3: every pin carries its own vaddr, so a board can use
several chips, and a motor's feedback can be on any chip. See 3.4.2 and
3.6.1.)*

## 3. Pin-level addressing: any device on any bit

### 3.1 Principle (site owner, 2026-11-11)

Logically the system is one long series of bits covering **all** devices:
switch motors, switch feedback, panel switches, panel LEDs, signal lamps,
status LEDs, track detection, dreieskive, inverter enable. The bits come in
groups of 16, and each group has an address: the **virtual address** (vaddr).
One group is one MCP23017; its 16 bits are Port A (bits 0-7) and Port B
(bits 8-15). Each bit is input or output (`hardware.json`).

**Port A and Port B have no fixed roles.** Any device can sit on any bit,
on any MCP, wherever it is on the layout. The code has so far assumed roles
(motors/LEDs/signals on Port B, feedback/track detection on Port A) because
the first boards happened to be wired that way. That assumption goes.

Why it matters now: boards are placed to keep cables short and to keep the
number of components per board low, so devices end up on whatever chip is
physically closest. There are two MCP23017 module variants; on one, Port B
is hard to connect, so that variant is used for the simple SCBs, which then
use Port A only:

1. **Vallekilen Motors** (0x32): Port A only. A0-A1 = two-pin motor `V1/4`,
   A2-A4 = signal lamps, A5-A7 = two feedback contacts + one panel moment
   switch moved here from the Vallekilen panel (Motor Scan finds which two
   are feedback). The moment switch controls the signal lamps; it is
   stored as the green-request input (panel switch scan, `G`), and the
   runtime ignores it until the signal algorithm is designed (later).
2. **Sidespor Motors**: rebuilt "rather equal to Vallekilen Motors". Pin
   layout TBD. Open: 3 two-pin motors (6 pins) + 6 feedback = 12 bits, more
   than one port holds -- either fewer pins per motor, or Port B is used, or
   a second chip.
3. **Vallekilen Stillverk** (0x33, Combined): panel switches and LEDs **and**
   a motor driver. Count and pins TBD.

### 3.2 Pin: the one address type

A pin is `(vaddr, index 0-15)`: 0-7 = A0-A7, 8-15 = B0-B7. Every device
field that today holds a "bit" (and maybe a port) holds a pin instead.

1. **Text form** (`boards.json`, `SystemConfig.json`, console): `A0`-`A7`,
   `B0`-`B7` -- same names as on the schematic. A board with more than one
   chip prefixes the chip's real address when the pin is not on its first
   chip: `0x21:B3`.
2. **Wire form** (SCU/SCD) and **EEPROM**: one byte 0x00-0x0F next to the
   record's vaddr byte; `0xFF` = unset. No separate port field anywhere.
   (The panel LED table's `bit | isB << 3` is already exactly this.)

### 3.3 Layers

Three thin layers, both in firmware and on the PC. Not a class hierarchy.

1. **Chip/bus** -- vaddr to bus + I2C address, register read/write.
   Exists today: `resolve_vaddr`, `mcp_read_reg`/`mcp_write_reg`,
   `ArduinoDevice`.
2. **Pins** -- the only layer that knows about ports, IODIR, OLAT and GPIO.
   1. Read all 16 pins of a vaddr (GPIOA+GPIOB in one transaction).
   2. Write a set of pins of one vaddr in **one** transaction: read
      OLATA+OLATB, change the masked bits, write both back (OLATA 0x14 and
      OLATB 0x15 are adjacent, so one sequential I2C write covers both).
      This is how a two-pin motor switches without ever passing 00/11, even
      with one pin on A and one on B.
   3. Firmware: `pins_read(vaddr)` / `pins_write(vaddr, mask16, value16)`.
      New serial commands `PR <vaddr>` and `PW <vaddr> <mask16> <value16>`
      replace `MR`/`MW`/`MBIT` for device code (`MR`/`MW`/`MRR` stay for
      Bench Test diagnostics).
   4. PC: a `Pin` record (vaddr, index; `Port`/`Bit`/parse/format derived)
      and a pin I/O service behind an interface, on top of `IArduinoDevice`.
3. **Devices** -- motor, feedback, panel switch, panel LED, signal, status
   LED, track detection, dreieskive, inverter enable. They hold `Pin`s
   only and never name a port. Scans, Command Mode and the runtime loop
   work on devices.

### 3.4 Rules for device pins

1. **A two-pin motor's two pins sit on one vaddr**, so they switch in one
   write and never pass 00/11. Other devices with several pins (signal
   lamps, dreieskive) usually sit on one chip too, but nothing requires it.
2. **A motor's feedback can be on any chip**: the motor's own chip, another
   chip of the same board, or a chip on another board. Nothing assumes the
   motor driver and its feedback share a chip. Each feedback pin has its own
   vaddr.
3. Two-pin motor: both pins stored explicitly, not "second = first + 1".
   `00` = not driven yet, not a rest state; motors hold their output.
4. **Every write changes only the pins of the device it drives** (masked
   read-modify-write in one transaction). No code writes a whole port from
   a cached copy. Any chip on any board may mix motors, LEDs, signal lamps
   and inputs, Fossli included.
5. **Never assume where a switch is, or that it works both ways** (site
   owner's rule). It may have just been mounted, sit between its ends, or
   fail in one direction. Motor Scan counts a move when ONE feedback
   contact closes, a retry drives the other way, and a switch that only
   works one way can be stored with the one contact found (the other stays
   unset; the motor stays drivable, its feedback is unused until both are
   known). Feedback contacts are pulled up and close to ground: Rett pin
   low = at Rett, Avvik pin low = at Avvik.

### 3.5 EEPROM, wire and config changes

1. Every pin field becomes 0x00-0x0F (+`0xFF` unset). Port fields go:
   1. `S` switch: motor vaddr, motor pin, **motor pin 2** (`0xFF` = one-pin
      motor), polarity, Rett vaddr + pin, Avvik vaddr + pin.
   2. `D` dreieskive: vaddr, pin 1, pin 2 (explicit), CW polarity.
   3. `L` status LED, `G` signal, `V` inverter enable, `T` track detection:
      pins 0-15 (`V` loses its port field).
   4. `P` panel input: drops the port field, pins 0-15.
   5. `Q` panel LED: drops the port field, pin 0-15 (same EEPROM byte).
2. **EEPROM layout version** in the first 2 bytes (0x00-0x01), replacing the
   magic byte. At boot, a version that doesn't match the firmware's (a blank
   `0xFFFF`, or today's layout, which has no version) is **reported, not
   acted on**: `!EEPROM layout vX, firmware expects vY`, also shown in `SI`
   and in the config tool's Status. While the versions differ, the firmware
   uses nothing from EEPROM: no board bring-up from it, no runtime loop, no
   records read. So old data can't crash it or drive a wrong pin.
   **The config tool user decides** what to do: erase (the whole EEPROM,
   all 1024 bytes to `0xFF` except the Test/Prod mode byte, then write the
   new version) or convert, when a conversion exists for that version pair.
   For this change there is none: erase and rescan (site owner's call). The
   tool asks at connect when the versions differ.
3. The firmware checks every value it reads from EEPROM (vaddr range, pin
   0-15, slot numbers) and skips a record that fails, so stray bytes can
   never crash it or drive a wrong pin.
4. `boards.json`: `motorBitFirst`/`motorBits`/`motorPort`/`twoPinDrive`
   become `motors`, one entry per switch: `"B1"` or `"A0+A1"` (two-pin).
   `statusLed`, `signal` (3 pins), `trackDetect`, `dreieskive` (2 pins),
   `inverterEnable` take pins (`"B7"`; `"0x21:B3"` for the board's other
   chip). Feedback pins stay discovered, not declared. `category`
   (SCB/SVB/Combined) goes: a board that declares motors shows up in Motor
   Scan, a board with `"panel": true` shows up in the panel scans (the
   panel's inputs and LEDs are found by the scans, so the flag says where
   to look), and a board can do both. A key from the old schema stops the
   tool at startup with its name, instead of being ignored.
5. `SystemConfig.json`: every pin is written `"0x32:A5"`, a motor
   `"0x32:A0+A1"`; `port` fields go. Old files are not read (rescan).
6. `hardware.json` is unchanged: it is the chip view (direction per pin).
7. `EepromCheck` checks pins against `hardware.json` direction exactly as
   today, without assuming a port per record type.

### 3.6 Scans and runtime

1. **Motor Scan** (site owner, 2026-12-06). `boards.json` lists a board's
   pens labels and its motor pins, but not which pins drive which pens, nor
   where the feedback is. The operator never deals with pins: they answer
   with pens labels, and the tool finds and stores the pins. The steps:
   1. Write the declared board facts (dreieskive, status LED, inverter
      enable). They are not scanned.
   2. If pens on the board are already in EEPROM: K = keep them and scan
      only what is new, O = clear and rescan all.
   3. For each motor of the board, one at a time: drive it, then ask
      **which pens moved**, by label, from the pens still without a motor
      (0 = none, R = drive again). The motor pins now belong to that pens.
   4. Check the feedback (algorithm below). No contact closed: most likely
      a wiring fault. Report it, ask Rett or Avvik (the operator sees where
      it ended), and still store the pens with its motor pins and polarity,
      without feedback, so it can be driven while the wiring is fixed. Or
      retry, which drives the other way.
   5. A contact closed: ask Rett or Avvik.
   6. Drive back to find the other contact and confirm the motor reverses.
      If none closes, the pens can be stored with the one contact found.
   7. Store the pens in EEPROM and `SystemConfig.json` (keyed by its label),
      and go to the next motor. Stop when every pens has a motor.

   Feedback algorithm: after the motor is driven, Motor Scan watches
   **every input pin of that board's chips** (both ports) until a
   feedback contact **closes** (an input goes low and stays): that is the
   contact of the position reached. The move back finds the other contact
   the same way. A contact that only opens doesn't count, so a motor that
   starts between its ends (e.g. a two-pin motor at 00) scans too. The
   contacts can be on any of the board's chips (3.4.2). Nothing else on the bus is read, so one board can be
   scanned on its own and a cable fault elsewhere can't affect it; a chip
   of the board that doesn't answer is reported and left out. Output pins
   are ignored (they change with the motor itself). The PC polls each chip
   in turn (`PR`); the settle rule from `MPOLL` (both contacts changed and
   stable) moves to the PC.
2. **Signal Scan / Track Detection / Dreieskive / Command Mode / Panel
   scans**: use the declared pins, any port.
3. **Runtime loop**: watches every vaddr that holds a panel input or a
   feedback pin, 16 bits each; drives motors and LEDs through `pins_write`
   (rule 3.4.4).

### 3.7 Wire format as implemented

A pin on the wire is `VVPP` (vaddr and pin as 4 hex digits), `FFFF` = not
set. The per-board device records are keyed by the board's position in
`boards.json` (0-15), so a device can sit on any chip.

1. `S <slot> <motor> <motor pin 2|FF> <pol> <rett> <avvik>`
2. `P <slot> <kind|FF> <target> <pol> <primary> <secondary>`
3. `Z`, `Q <idx> <pin> <target> <role>`
4. `D <pinA> <pinB> <cwpol>`
5. `L|V <board> <pin>`, `G <board> <red> <green1> <green2>`,
   `T <board> <pin> <activeHigh>`

`SI` answers `SITE 1 MODE P LAYOUT <stored> <expected>`. `MPOLL` is gone
(Motor Scan polls with `PR` from the PC); `MBIT`/`MR`/`MW`/`MRR`/`MDIR`/`MPU`
stay for Bench Test only. The PC no longer knows any EEPROM address: it
reads and writes the config only as these records.

### 3.8 Order of work

1. Pin layer + `PR`/`PW` in firmware; `Pin` + pin I/O on the PC. Tests.
2. EEPROM layout, SCU/SCD, `SystemConfig.json`, `EepromCheck` on pins.
3. `boards.json` schema on pins; Fossli boards rewritten to it.
4. Motor Scan (incl. two-pin, any feedback pins, multi-chip), then Command
   Mode, Signal Scan, Track Detection, Dreieskive, panel scans.
5. Runtime loop on pins.
6. Bench: Vallekilen Motors end to end (scan, Command Mode, runtime).
7. Rescan Fossli Hoyre/Venstre.

Status 2026-11-11: steps 1-5 are implemented. Firmware compiles; 163 unit
tests pass. Step 1 (`PR`/`PW`) is tested on Vallekilen Motors; steps 2-5
are not yet run on hardware. The first cut of two-pin drive (Port A flag in
the motor-bit byte, `MotorPin.cs`) was replaced by `MotorPins.cs`, never
committed.
