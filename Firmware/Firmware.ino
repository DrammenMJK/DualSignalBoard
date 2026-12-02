// Firmware.ino — LysKontroll (MCP23017 boards over I2C, behind a bus mux)
//
// Copied from Simulator.ino and trimmed of all simulated-Pens business logic
// per PLAN_Phase1.md. Transport plumbing (readLine/dispatch/OK/ERR/status)
// and the EEPROM primitive commands (PING/SI/ER/EW/EC/RST) are unchanged in
// spirit from the simulator; everything else is new.
//
// No compiled-in board topology: the board hardware table (direction/pullup
// per MCP23017 chip) and the device tables (which pins each switch motor,
// feedback, panel input and LED uses -- any pin of any chip, PLAN_Phase3.md
// section 3) are EEPROM-backed and populated entirely from the PC side (hardware.json
// via HWU, SystemConfig.json via SCU / Motor Scan). See PLAN_Phase1.md for the
// full design and reasoning.
//
// Protocol (115200 baud, line-based):
//   C# -> Arduino : "CMD [args]\n"
//   Arduino -> C# : response line(s)
//   Lines starting with '!' = status messages, always displayed by C# immediately.
//   All other lines = protocol responses, queued in C# capture mode.

#include <EEPROM.h>
#include <Wire.h>
#include <avr/pgmspace.h>
#include <avr/wdt.h>

// Defined here, ahead of everything else, because the Arduino build's
// auto-generated function prototypes are inserted right after the last
// #include — any function whose signature names one of these types must
// have the type already visible at that point, not just before its own body.
struct VAddrResolved { uint8_t bus; uint8_t realAddr; bool ok; };
// One pens: motor pin(s) on one chip, each feedback pin on any chip.
// Pins are 0-15 (0-7 = A0-A7, 8-15 = B0-B7); 0xFF = not set.
struct SwitchRec {
    uint8_t motorVAddr, motorPin, motorPin2, polarity, rettVAddr, rettPin, avvikVAddr, avvikPin;
    bool configured, hasFeedback;
};
enum SwitchState : uint8_t { SW_RETT, SW_AVVIK, SW_BETWEEN, SW_FAULT };
// Runtime loop watch lists (see "Runtime loop" below): whole chips, 16 pins each.
struct RtChip {
    uint8_t  vaddr;
    uint16_t stable;     // last debounced value
    uint16_t candidate;  // value being debounced
    uint8_t  count;      // ticks candidate has been seen in a row
    bool     valid;      // false until the first debounced read: every pin counts as changed
};
// Panel LEDs per chip: which pins are LEDs (mask) and their wanted levels.
struct RtLedChip { uint8_t vaddr; uint16_t mask, value; bool dirty; };

// ---------------------------------------------------------------------------
// EEPROM layout, version 2 (PLAN_Phase3.md, section 3). Every device pin is a
// (vaddr, pin) pair, pin 0-15 (0-7 = A0-A7, 8-15 = B0-B7), 0xFF = not set.
// No port fields: any device can sit on any pin of any chip.
// ---------------------------------------------------------------------------
// Layout version, 2 bytes little-endian. A stored version that differs from
// LAYOUT_VERSION is reported at boot and in SI, and nothing else in EEPROM is
// used until the config tool erases (EC) or converts it.
#define ADDR_LAYOUT_LO       0x00
#define ADDR_LAYOUT_HI       0x01
#define LAYOUT_VERSION       0x0002

// Test/Prod mode gate. 'P' = prod: Wire.begin() and the EEPROM-driven
// bring-up run at startup. Anything else -- including a blank/erased byte
// (0xFF) or 'T' -- is test mode, the default: the TWI peripheral is never
// touched and SDA/SCL stay plain pulled-up inputs, so bench diagnostics (I2CD,
// probing with a wire) can characterize a new install's wiring before
// anything drives the bus. See cmdSETMODE. Kept at its old address and left
// alone by EC, so an erase never switches I2C off.
#define ADDR_MODE            0x05
#define MODE_PROD            ((uint8_t)'P')

// Dreieskive (one per site): pins A and B. CW polarity: 0 = A high turns it
// clockwise, 1 = B high does, 0xFF = not found yet (then it is never driven).
#define ADDR_DREI_A_VADDR    0x08
#define ADDR_DREI_A_PIN      0x09
#define ADDR_DREI_B_VADDR    0x0A
#define ADDR_DREI_B_PIN      0x0B
#define ADDR_DREI_CWPOL      0x0C

// Switch table -- 32 slots. Motor pin 2 = 0xFF: one-pin motor (the second
// H-bridge line comes from an inverter); else both motor pins are on the
// motor vaddr and are always driven opposite. Polarity = level of motor pin 1
// that drives to Rett.
#define SWITCH_CAP           32
#define REGION_SLOT_MVADDR   0x020
#define REGION_SLOT_MPIN     0x040
#define REGION_SLOT_MPIN2    0x060
#define REGION_SLOT_POL      0x080
#define REGION_SLOT_RVADDR   0x0A0
#define REGION_SLOT_RPIN     0x0C0
#define REGION_SLOT_AVADDR   0x0E0
#define REGION_SLOT_APIN     0x100

// Board hardware table -- one row per chip (direction and pull-ups).
#define BOARD_CAP            16
#define REGION_BOARD_VADDR   0x120
#define REGION_BOARD_IODIRA  0x130
#define REGION_BOARD_IODIRB  0x140
#define REGION_BOARD_GPPUA   0x150
#define REGION_BOARD_GPPUB   0x160

// Panel inputs -- 32 slots. Kind: 0 = pens (primary pin, polarity = input
// level for Rett, target = switch slot), 1 = dreieskive (primary = CW,
// secondary = CCW), 2 = green request; 0xFF = unused.
#define SVBSW_CAP            32
#define REGION_SVBSW_KIND    0x170
#define REGION_SVBSW_TGTSLOT 0x190
#define REGION_SVBSW_POL     0x1B0
#define REGION_SVBSW_PRI_V   0x1D0
#define REGION_SVBSW_PRI_P   0x1F0
#define REGION_SVBSW_SEC_V   0x210
#define REGION_SVBSW_SEC_P   0x230

// Panel LEDs -- one entry per LED. Target is a switch-table slot (pens) or
// 0xFF for the panel's signal lamp. Role: 0 = Rett, 1 = Avvik (pens),
// 2 = Red, 3 = Green1, 4 = Green2 (signal). The runtime loop lights them
// from the pens feedback (rt_feedback_event).
#define PLED_CAP             48
#define REGION_PLED_VADDR    0x250
#define REGION_PLED_PIN      0x280
#define REGION_PLED_TARGET   0x2B0
#define REGION_PLED_ROLE     0x2E0

// Per-board devices, indexed by the board's position in boards.json.
#define DEV_CAP              16
#define REGION_LED_VADDR     0x310 // status LED
#define REGION_LED_PIN       0x320
#define REGION_SIG_R_VADDR   0x330 // signal: Red, Green1, Green2
#define REGION_SIG_R_PIN     0x340
#define REGION_SIG_G1_VADDR  0x350
#define REGION_SIG_G1_PIN    0x360
#define REGION_SIG_G2_VADDR  0x370
#define REGION_SIG_G2_PIN    0x380
#define REGION_INV_VADDR     0x390 // inverter enable (kept for backup/restore; set up by hardware.json)
#define REGION_INV_PIN       0x3A0
#define REGION_TRK_VADDR     0x3B0 // track detection
#define REGION_TRK_PIN       0x3C0
#define REGION_TRK_ACTIVEHI  0x3D0 // 1 = high means train present, 0 = low

#define EEPROM_SIZE          0x400

// ---------------------------------------------------------------------------
// MCP23017 register addresses
// ---------------------------------------------------------------------------
#define MCP_IODIRA 0x00
#define MCP_IODIRB 0x01
#define MCP_GPPUA  0x0C
#define MCP_GPPUB  0x0D
#define MCP_GPIOA  0x12
#define MCP_GPIOB  0x13
#define MCP_OLATA  0x14
#define MCP_OLATB  0x15
// Interrupt-on-change compare value -- unused (GPINTEN stays 0), so it holds
// a "this chip is set up" mark instead; a chip reset clears it to 00.
#define MCP_DEFVALA 0x06
#define CHIP_MARK   0xA5

// ---------------------------------------------------------------------------
// Helpers (unchanged in shape from Simulator.ino)
// ---------------------------------------------------------------------------
static void ok()    { Serial.println(F("OK")); }

static void errCmd(const __FlashStringHelper* msg) {
    Serial.print(F("ERR "));
    Serial.println(msg);
}

static void status(const __FlashStringHelper* msg) {
    Serial.print('!');
    Serial.println(msg);
}

static void softReset() {
    status(F("Resetting..."));
    delay(100);
    wdt_enable(WDTO_15MS);
    while (true) {}
}

// Read one line from Serial (blocking, respects setTimeout).
// Strips trailing \r\n. Returns true if any bytes were read.
static bool readLine(char* buf, uint8_t maxLen) {
    uint8_t n = Serial.readBytesUntil('\n', buf, maxLen - 1);
    buf[n] = '\0';
    if (n > 0 && buf[n - 1] == '\r') buf[--n] = '\0';
    return n > 0;
}

static bool parseHex(const char* s, uint16_t* out) {
    if (!s || !*s) return false;
    uint16_t v = 0;
    while (*s) {
        char c = *s++;
        if      (c >= '0' && c <= '9') v = (uint16_t)(v * 16 + (c - '0'));
        else if (c >= 'A' && c <= 'F') v = (uint16_t)(v * 16 + (c - 'A' + 10));
        else if (c >= 'a' && c <= 'f') v = (uint16_t)(v * 16 + (c - 'a' + 10));
        else return false;
    }
    *out = v;
    return true;
}

static bool parseUint(const char* s, uint16_t* out) {
    if (!s || !*s) return false;
    uint16_t v = 0;
    while (*s) {
        char c = *s++;
        if (c < '0' || c > '9') return false;
        v = (uint16_t)(v * 10 + (c - '0'));
    }
    *out = v;
    return true;
}

// Port token is exactly "A" or "B".
static bool parsePort(const char* s, uint8_t* isPortB) {
    if (!s || (s[0] != 'A' && s[0] != 'B') || s[1] != '\0') return false;
    *isPortB = (s[0] == 'B') ? 1 : 0;
    return true;
}

// ---------------------------------------------------------------------------
// Virtual-address resolver — bus lives here, and only here.
// vaddr = bus*0x10 + real_i2c_address (real address always 0x20-0x27)
// ---------------------------------------------------------------------------
// Valid range: buses 0-3 (vaddr 0x20-0x57), real address 0x20-0x27 only.
static VAddrResolved resolve_vaddr(uint8_t vaddr) {
    VAddrResolved r;
    r.bus      = (uint8_t)((vaddr >> 4) - 2);
    r.realAddr = 0x20 | (vaddr & 0x0F);
    r.ok       = vaddr >= 0x20 && vaddr <= 0x57 && (vaddr & 0x0F) <= 7;
    return r;
}

// I2C mux (TCA9548A/PCA9548A/PCA9546A family -- all take one control byte,
// bit n = channel n enabled). Address 0x70 = all address pins low.
// ponytail: chip/address assumed, not yet stated in the plans -- change here.
// A pin read from EEPROM or the wire is used only if it can exist.
static bool pin_ok(uint8_t vaddr, uint8_t pin) { return pin <= 15 && resolve_vaddr(vaddr).ok; }

static bool g_layoutOk = false; // set in setup() and by EC

static uint16_t stored_layout() {
    return (uint16_t)(EEPROM.read(ADDR_LAYOUT_LO) | ((uint16_t)EEPROM.read(ADDR_LAYOUT_HI) << 8));
}

#define MUX_ADDR 0x70

// Selects the bus via the mux, then the caller addresses the real chip.
// The mux's ACK is deliberately ignored: on the bench there is no mux, the
// select write just goes unanswered, and every chip sits directly on the
// one physical bus -- so the same virtual addresses work with or without
// the mux fitted, and only the real address matters on the bench.
static bool i2c_select_bus(uint8_t bus) {
    Wire.beginTransmission(MUX_ADDR);
    Wire.write((uint8_t)(1 << bus));
    Wire.endTransmission();
    return true;
}

// Set once in setup() from EEPROM (ADDR_MODE) and never touched again this
// boot. Every actual I2C transaction funnels through the two primitives
// below, so gating here is the single choke point -- test mode means
// literally nothing ever calls Wire.beginTransmission(), not just "the
// board table is empty".
static bool g_prodMode = false;

// ---------------------------------------------------------------------------
// Generic MCP23017 driver — 2 primitives, reused unchanged by every board.
// ---------------------------------------------------------------------------
static void mcp_write_reg(uint8_t vaddr, uint8_t reg, uint8_t val, bool* okOut) {
    if (!g_prodMode) { if (okOut) *okOut = false; return; }
    VAddrResolved r = resolve_vaddr(vaddr);
    if (!r.ok || !i2c_select_bus(r.bus)) { if (okOut) *okOut = false; return; }
    Wire.beginTransmission(r.realAddr);
    Wire.write(reg);
    Wire.write(val);
    uint8_t err = Wire.endTransmission();
    if (okOut) *okOut = (err == 0);
}

static uint8_t mcp_read_reg(uint8_t vaddr, uint8_t reg, bool* okOut) {
    if (!g_prodMode) { if (okOut) *okOut = false; return 0xFF; }
    VAddrResolved r = resolve_vaddr(vaddr);
    if (!r.ok || !i2c_select_bus(r.bus)) { if (okOut) *okOut = false; return 0xFF; }
    Wire.beginTransmission(r.realAddr);
    Wire.write(reg);
    uint8_t err = Wire.endTransmission(false);
    if (err != 0) { if (okOut) *okOut = false; return 0xFF; }
    Wire.requestFrom((int)r.realAddr, 1);
    if (!Wire.available()) { if (okOut) *okOut = false; return 0xFF; }
    uint8_t v = Wire.read();
    if (okOut) *okOut = true;
    return v;
}

// A and B register pair in one transaction: `reg` is the A register, reg+1
// the B register (IOCON.BANK=0 and sequential mode, the power-on defaults).
// Bits 0-7 = A, 8-15 = B.
static uint16_t mcp_read_pair(uint8_t vaddr, uint8_t reg, bool* okOut) {
    if (!g_prodMode) { if (okOut) *okOut = false; return 0xFFFF; }
    VAddrResolved r = resolve_vaddr(vaddr);
    if (!r.ok || !i2c_select_bus(r.bus)) { if (okOut) *okOut = false; return 0xFFFF; }
    Wire.beginTransmission(r.realAddr);
    Wire.write(reg);
    if (Wire.endTransmission(false) != 0) { if (okOut) *okOut = false; return 0xFFFF; }
    Wire.requestFrom((int)r.realAddr, 2);
    if (Wire.available() < 2) { if (okOut) *okOut = false; return 0xFFFF; }
    uint8_t a = Wire.read();
    uint8_t b = Wire.read();
    if (okOut) *okOut = true;
    return (uint16_t)(a | ((uint16_t)b << 8));
}

static void mcp_write_pair(uint8_t vaddr, uint8_t reg, uint16_t val, bool* okOut) {
    if (!g_prodMode) { if (okOut) *okOut = false; return; }
    VAddrResolved r = resolve_vaddr(vaddr);
    if (!r.ok || !i2c_select_bus(r.bus)) { if (okOut) *okOut = false; return; }
    Wire.beginTransmission(r.realAddr);
    Wire.write(reg);
    Wire.write((uint8_t)(val & 0xFF));
    Wire.write((uint8_t)(val >> 8));
    uint8_t err = Wire.endTransmission();
    if (okOut) *okOut = (err == 0);
}

// ---------------------------------------------------------------------------
// Pin layer (PLAN_Phase3.md, section 3). A pin is (vaddr, 0-15): 0-7 = A0-A7,
// 8-15 = B0-B7. The only code that knows about ports, GPIO and OLAT; device
// code reads and writes pins through these two.
// ---------------------------------------------------------------------------
static uint16_t pins_read(uint8_t vaddr, bool* okOut) {
    return mcp_read_pair(vaddr, MCP_GPIOA, okOut);
}

// Changes only the pins in `mask`, A and B in one write, so pins that must
// switch together (a two-pin motor) never pass through a mixed state, even
// across ports. No shadow copy: reads the latches first, never pushes stale bits.
static bool pins_write(uint8_t vaddr, uint16_t mask, uint16_t value) {
    bool okFlag;
    uint16_t cur = mcp_read_pair(vaddr, MCP_OLATA, &okFlag);
    if (!okFlag) return false;
    uint16_t next = (uint16_t)((cur & ~mask) | (value & mask));
    if (next != cur) mcp_write_pair(vaddr, MCP_OLATA, next, &okFlag);
    return okFlag;
}

// ---------------------------------------------------------------------------
// Board hardware table — data-driven boot-time bring-up, no compiled board topology.
// ---------------------------------------------------------------------------
static bool board_find_slot(uint8_t vaddr, uint8_t* slotOut) {
    for (uint8_t i = 0; i < BOARD_CAP; i++) {
        if (EEPROM.read(REGION_BOARD_VADDR + i) == vaddr) { *slotOut = i; return true; }
    }
    return false;
}

static bool board_alloc_slot(uint8_t* slotOut) {
    for (uint8_t i = 0; i < BOARD_CAP; i++) {
        if (EEPROM.read(REGION_BOARD_VADDR + i) == 0xFF) { *slotOut = i; return true; }
    }
    return false;
}

static void apply_board_hw(uint8_t slot) {
    uint8_t vaddr = EEPROM.read(REGION_BOARD_VADDR + slot);
    if (!resolve_vaddr(vaddr).ok) return;
    uint8_t iodirA = EEPROM.read(REGION_BOARD_IODIRA + slot);
    uint8_t iodirB = EEPROM.read(REGION_BOARD_IODIRB + slot);
    uint8_t gppuA  = EEPROM.read(REGION_BOARD_GPPUA  + slot);
    uint8_t gppuB  = EEPROM.read(REGION_BOARD_GPPUB  + slot);
    bool okFlag;
    mcp_write_reg(vaddr, MCP_IODIRA, iodirA, &okFlag);
    mcp_write_reg(vaddr, MCP_IODIRB, iodirB, &okFlag);
    mcp_write_reg(vaddr, MCP_GPPUA,  gppuA,  &okFlag);
    mcp_write_reg(vaddr, MCP_GPPUB,  gppuB,  &okFlag);
    mcp_write_reg(vaddr, MCP_OLATA,  0x00,   &okFlag); // universal safe default
    mcp_write_reg(vaddr, MCP_OLATB,  0x00,   &okFlag); // (see PLAN_Phase1.md)
    mcp_write_reg(vaddr, MCP_DEFVALA, CHIP_MARK, &okFlag); // last: set up completely

    // Inverter-enable pins (some one-bit-drive boards need an external
    // inverter actively enabled after bring-up, see PLAN_Phase3.md, "Motor
    // drive") are just a plain hardware.json 'out' declaration now, applied
    // by the IODIRA/IODIRB writes above like any other output -- no special
    // deferred flip. An earlier version flipped this pin's direction only
    // AFTER the OLATA/OLATB=0x00 safe-default writes, to guarantee it never
    // started driving before the motor bits were confirmed zeroed. Dropped
    // deliberately (site owner's call): the pin is wired so the motor's two
    // terminals are always hardware-complementary (this bit direct to one
    // terminal, inverted to the other) -- the only possible effect of a
    // stale OLAT bit surviving from a prior session is a reversed-direction
    // pulse lasting a single I2C register write (tens of microseconds), far
    // too short to produce any mechanical movement on a multi-second switch
    // throw, and never a same-state short since the terminals can't match
    // while the inverter is live. REGION_INV_VADDR/PIN (SCU/SCD 'V') still
    // exists purely for SystemConfig.json backup/restore visibility -- no
    // longer consulted here.
}

static void apply_all_board_hw() {
    for (uint8_t i = 0; i < BOARD_CAP; i++) apply_board_hw(i);
}

// ---------------------------------------------------------------------------
// Switch table -- resolve_switch() is the one function SW/SR and the runtime
// loop use. Every value is checked: a slot whose motor pin can't exist is not
// configured, one whose feedback pins can't exist has no feedback.
// ---------------------------------------------------------------------------
static SwitchRec resolve_switch(uint8_t slot) {
    SwitchRec r;
    r.motorVAddr = EEPROM.read(REGION_SLOT_MVADDR + slot);
    r.motorPin   = EEPROM.read(REGION_SLOT_MPIN   + slot);
    r.motorPin2  = EEPROM.read(REGION_SLOT_MPIN2  + slot);
    r.polarity   = EEPROM.read(REGION_SLOT_POL    + slot);
    r.rettVAddr  = EEPROM.read(REGION_SLOT_RVADDR + slot);
    r.rettPin    = EEPROM.read(REGION_SLOT_RPIN   + slot);
    r.avvikVAddr = EEPROM.read(REGION_SLOT_AVADDR + slot);
    r.avvikPin   = EEPROM.read(REGION_SLOT_APIN   + slot);
    r.configured = pin_ok(r.motorVAddr, r.motorPin) && r.polarity <= 1 &&
                   (r.motorPin2 == 0xFF || (r.motorPin2 <= 15 && r.motorPin2 != r.motorPin));
    r.hasFeedback = pin_ok(r.rettVAddr, r.rettPin) && pin_ok(r.avvikVAddr, r.avvikPin);
    return r;
}

// Drives a pens motor to `level` (motor pin 1's level; a second motor pin
// gets the opposite) in one write. Motors hold their output.
static bool drive_motor(const SwitchRec& r, uint8_t level) {
    uint16_t mask = (uint16_t)1 << r.motorPin;
    uint16_t value = level ? mask : 0;
    if (r.motorPin2 != 0xFF) {
        uint16_t m2 = (uint16_t)1 << r.motorPin2;
        mask |= m2;
        if (!level) value |= m2;
    }
    return pins_write(r.motorVAddr, mask, value);
}

// Feedback contacts are pulled up and close to ground: a closed contact
// reads 0. The Rett contact closes at Rett, the Avvik contact at Avvik.
static SwitchState feedback_state(uint8_t rettVal, uint8_t avvikVal) {
    if (!rettVal && avvikVal) return SW_RETT;
    if (rettVal && !avvikVal) return SW_AVVIK;
    if (rettVal && avvikVal)  return SW_BETWEEN;
    return SW_FAULT; // both closed
}

static SwitchState read_switch_state(const SwitchRec& r, bool* okOut) {
    uint16_t rv = pins_read(r.rettVAddr, okOut);
    if (!*okOut) return SW_FAULT;
    uint16_t av = r.avvikVAddr == r.rettVAddr ? rv : pins_read(r.avvikVAddr, okOut);
    if (!*okOut) return SW_FAULT;
    return feedback_state((rv >> r.rettPin) & 1, (av >> r.avvikPin) & 1);
}

static const __FlashStringHelper* switchStateName(SwitchState s) {
    switch (s) {
        case SW_RETT:    return F("RETT");
        case SW_AVVIK:   return F("AVVIK");
        case SW_BETWEEN: return F("BETWEEN");
        default:         return F("FAULT");
    }
}

// ---------------------------------------------------------------------------
// Runtime loop -- the panel controls the layout with no PC attached.
// See PLAN_Runtime.md. Event driven, no per-pens state: every 10 ms each
// watched chip (panel inputs + pens feedback, any pins) is read once,
// debounced, and a changed pin is an event:
//   panel switch changed -> set that pens' motor (or run the dreieskive)
//   feedback changed     -> LEDs follow it: left position = both off,
//                           reached Rett/Avvik = that LED on, 00 = error.
// Motors move only on panel events. Panel LEDs are active-low. Every write
// changes only the pins of the device it drives (pins_write with a mask).
// ---------------------------------------------------------------------------
#define RT_TICK_MS      10
#define RT_DEBOUNCE     3   // same reading this many ticks in a row = stable
#define RT_CHIP_CAP     16
#define RT_LEDCHIP_CAP  8

static bool          g_runtimeOn = false;
static unsigned long g_rtLastTick;
static RtChip        g_rtChips[RT_CHIP_CAP];
static uint8_t       g_rtChipCount;
static RtLedChip     g_rtLedChips[RT_LEDCHIP_CAP];
static uint8_t       g_rtLedChipCount;
static uint32_t      g_rtPensError;  // bit per switch slot: feedback reads 00 (both contacts closed)
static bool          g_rtDreiError;  // dreieskive CW and CCW both active

static RtChip* rt_chip(uint8_t vaddr) {
    for (uint8_t i = 0; i < g_rtChipCount; i++)
        if (g_rtChips[i].vaddr == vaddr) return &g_rtChips[i];
    return nullptr;
}

static void rt_watch(uint8_t vaddr) {
    if (!resolve_vaddr(vaddr).ok || rt_chip(vaddr) || g_rtChipCount == RT_CHIP_CAP) return;
    RtChip& c = g_rtChips[g_rtChipCount++];
    c.vaddr = vaddr; c.count = 0; c.valid = false;
}

// Debounced level of one pin, or 0xFF while its chip has no stable reading.
static uint8_t rt_level(uint8_t vaddr, uint8_t pin) {
    RtChip* c = rt_chip(vaddr);
    if (!c || !c->valid || pin > 15) return 0xFF;
    return (uint8_t)((c->stable >> pin) & 1);
}

static bool rt_changed(const RtChip& c, uint16_t changed, uint8_t vaddr, uint8_t pin) {
    return vaddr == c.vaddr && pin <= 15 && ((changed >> pin) & 1);
}

static RtLedChip* rt_led_chip(uint8_t vaddr) {
    for (uint8_t i = 0; i < g_rtLedChipCount; i++)
        if (g_rtLedChips[i].vaddr == vaddr) return &g_rtLedChips[i];
    return nullptr;
}

// Turns every panel LED for this pens slot and role on or off (buffered).
static void rt_set_led(uint8_t slot, uint8_t role, bool lit) {
    for (uint8_t i = 0; i < PLED_CAP; i++) {
        uint8_t va = EEPROM.read(REGION_PLED_VADDR + i), pin = EEPROM.read(REGION_PLED_PIN + i);
        if (!pin_ok(va, pin) || EEPROM.read(REGION_PLED_TARGET + i) != slot || EEPROM.read(REGION_PLED_ROLE + i) != role) continue;
        RtLedChip* lc = rt_led_chip(va);
        if (!lc) continue;
        uint16_t m = (uint16_t)1 << pin;
        uint16_t next = lit ? (uint16_t)(lc->value & ~m) : (uint16_t)(lc->value | m); // active-low
        if (next != lc->value) { lc->value = next; lc->dirty = true; }
    }
}

// Writes only the LED pins of each chip.
static void rt_flush_leds() {
    for (uint8_t i = 0; i < g_rtLedChipCount; i++) {
        RtLedChip& lc = g_rtLedChips[i];
        if (lc.dirty && pins_write(lc.vaddr, lc.mask, lc.value)) lc.dirty = false; // failed write: retried next tick
    }
}

// Pens motor to the panel's position. Motors hold their output, so writing
// the position it already has does nothing.
static void rt_drive_pens(uint8_t slot, bool rett) {
    if (slot >= SWITCH_CAP) return;
    SwitchRec r = resolve_switch(slot);
    if (!r.configured) return;
    drive_motor(r, rett ? r.polarity : (uint8_t)(1 - r.polarity));
}

static bool pin_set(uint8_t vaddr, uint8_t pin, bool high) {
    uint16_t m = (uint16_t)1 << pin;
    return pins_write(vaddr, m, high ? m : 0);
}

// dir: 0 = stop, 1 = CW, 2 = CCW. The off pin drops before the on pin rises,
// so both are never high together. Not driven until CW is known.
static void rt_drive_dreieskive(uint8_t dir) {
    uint8_t av = EEPROM.read(ADDR_DREI_A_VADDR), ap = EEPROM.read(ADDR_DREI_A_PIN);
    uint8_t bv = EEPROM.read(ADDR_DREI_B_VADDR), bp = EEPROM.read(ADDR_DREI_B_PIN);
    uint8_t pol = EEPROM.read(ADDR_DREI_CWPOL);
    if (!pin_ok(av, ap) || !pin_ok(bv, bp) || pol > 1) return;
    uint8_t cwV = pol == 0 ? av : bv, cwP = pol == 0 ? ap : bp;
    uint8_t ccwV = pol == 0 ? bv : av, ccwP = pol == 0 ? bp : ap;
    if (dir != 1) pin_set(cwV, cwP, false);
    if (dir != 2) pin_set(ccwV, ccwP, false);
    if (dir == 1) pin_set(cwV, cwP, true);
    if (dir == 2) pin_set(ccwV, ccwP, true);
}

static void rt_panel_event(const RtChip& c, uint16_t changed) {
    for (uint8_t s = 0; s < SVBSW_CAP; s++) {
        uint8_t kind = EEPROM.read(REGION_SVBSW_KIND + s);
        if (kind > 1) continue; // kind 2 (green request): not in version 1
        uint8_t pv = EEPROM.read(REGION_SVBSW_PRI_V + s), pp = EEPROM.read(REGION_SVBSW_PRI_P + s);
        uint8_t sv = EEPROM.read(REGION_SVBSW_SEC_V + s), sp = EEPROM.read(REGION_SVBSW_SEC_P + s);
        bool priChanged = rt_changed(c, changed, pv, pp), secChanged = rt_changed(c, changed, sv, sp);
        if (kind == 0 && priChanged) {
            uint8_t level = rt_level(pv, pp);
            if (level > 1) continue;
            rt_drive_pens(EEPROM.read(REGION_SVBSW_TGTSLOT + s), level == EEPROM.read(REGION_SVBSW_POL + s));
        }
        else if (kind == 1 && (priChanged || secChanged)) {
            uint8_t cwLevel = rt_level(pv, pp), ccwLevel = rt_level(sv, sp);
            if (cwLevel > 1 || ccwLevel > 1) continue; // other chip not read yet: its own event follows
            // shortcut: dreieskive inputs assumed active-low (pull-up, switch to GND);
            // add a stored polarity if a panel ever wires them the other way.
            bool cw = !cwLevel, ccw = !ccwLevel;
            bool both = cw && ccw;
            if (both && !g_rtDreiError) status(F("ERR dreieskive CW and CCW both active -- stopped"));
            g_rtDreiError = both;
            rt_drive_dreieskive(both ? 0 : cw ? 1 : ccw ? 2 : 0);
        }
    }
}

static void rt_feedback_event(const RtChip& c, uint16_t changed) {
    for (uint8_t slot = 0; slot < SWITCH_CAP; slot++) {
        SwitchRec r = resolve_switch(slot);
        if (!r.configured || !r.hasFeedback) continue;
        if (!rt_changed(c, changed, r.rettVAddr, r.rettPin) && !rt_changed(c, changed, r.avvikVAddr, r.avvikPin)) continue;
        uint8_t rettVal = rt_level(r.rettVAddr, r.rettPin), avvikVal = rt_level(r.avvikVAddr, r.avvikPin);
        if (rettVal > 1 || avvikVal > 1) continue; // other chip not read yet: its own event follows
        bool fault = !rettVal && !avvikVal;
        rt_set_led(slot, 0, !rettVal && avvikVal);  // Rett contact closed: Rett reached
        rt_set_led(slot, 1, rettVal && !avvikVal);  // Avvik contact closed: Avvik reached
        uint32_t bit = (uint32_t)1 << slot;
        if (fault && !(g_rtPensError & bit)) {
            Serial.print(F("!ERR pens "));
            Serial.print(slot);
            Serial.println(F(" feedback 00 -- both contacts closed"));
        }
        g_rtPensError = fault ? (g_rtPensError | bit) : (g_rtPensError & ~bit);
    }
}

static void rt_tick() {
    for (uint8_t i = 0; i < g_rtChipCount; i++) {
        RtChip& c = g_rtChips[i];
        bool okFlag;
        uint16_t v = pins_read(c.vaddr, &okFlag);
        if (!okFlag) { c.count = 0; continue; } // keep the last stable value, act on nothing
        if (c.count == 0 || v != c.candidate) { c.candidate = v; c.count = 1; continue; }
        if (c.count < RT_DEBOUNCE) c.count++;
        if (c.count < RT_DEBOUNCE || (c.valid && v == c.stable)) continue;

        uint16_t changed = c.valid ? (uint16_t)(v ^ c.stable) : 0xFFFF;
        c.stable = v;
        c.valid = true;
        rt_panel_event(c, changed);
        rt_feedback_event(c, changed);
    }
    rt_flush_leds();
}

// Builds the watch lists from EEPROM, darkens every panel LED, and forgets
// all readings -- so the first debounced read of every chip is an event:
// each pens is driven to its panel position and its LED follows the feedback.
// Used at boot and on "RT 1".
static void rt_start() {
    g_rtChipCount = 0;
    g_rtLedChipCount = 0;
    g_rtPensError = 0;
    g_rtDreiError = false;
    for (uint8_t s = 0; s < SVBSW_CAP; s++) {
        uint8_t kind = EEPROM.read(REGION_SVBSW_KIND + s);
        if (kind > 1) continue;
        rt_watch(EEPROM.read(REGION_SVBSW_PRI_V + s));
        if (kind == 1) rt_watch(EEPROM.read(REGION_SVBSW_SEC_V + s));
    }
    for (uint8_t slot = 0; slot < SWITCH_CAP; slot++) {
        SwitchRec r = resolve_switch(slot);
        if (!r.configured || !r.hasFeedback) continue;
        rt_watch(r.rettVAddr);
        rt_watch(r.avvikVAddr);
    }
    for (uint8_t i = 0; i < PLED_CAP; i++) {
        uint8_t va = EEPROM.read(REGION_PLED_VADDR + i), pin = EEPROM.read(REGION_PLED_PIN + i);
        if (!pin_ok(va, pin)) continue;
        RtLedChip* lc = rt_led_chip(va);
        if (!lc) {
            if (g_rtLedChipCount == RT_LEDCHIP_CAP) continue;
            lc = &g_rtLedChips[g_rtLedChipCount++];
            lc->vaddr = va; lc->mask = 0; lc->value = 0;
        }
        uint16_t m = (uint16_t)1 << pin;
        lc->mask |= m;
        lc->value |= m; // dark (active-low)
        lc->dirty = true;
    }
    rt_flush_leds();
    g_rtLastTick = millis();
    g_runtimeOn = true;
}

static void rt_service() {
    if (!g_runtimeOn || millis() - g_rtLastTick < RT_TICK_MS) return;
    g_rtLastTick = millis();
    rt_tick();
}

// ---------------------------------------------------------------------------
// Chip reset check. A MCP23017 that resets (supply dip, noise on RESET)
// comes back with every pin an input and no pull-ups: motors stop, feedback
// floats, and writes only reach the latch -- until the next reboot, since
// chips are set up only at boot and on HWU. Once a second each board's
// DEFVALA mark is read; a chip without it is set up again and reported. A
// chip that doesn't answer is left alone (cable fault, or not powered yet --
// it is set up once it answers). Bench test's direction changes don't touch
// the mark, so they are kept. Runs with the runtime paused too.
// ---------------------------------------------------------------------------
#define CHIP_CHECK_MS 1000
static unsigned long g_chipLastCheck;

static void chip_check_service() {
    if (!g_prodMode || !g_layoutOk || millis() - g_chipLastCheck < CHIP_CHECK_MS) return;
    g_chipLastCheck = millis();
    bool anyReset = false;
    for (uint8_t i = 0; i < BOARD_CAP; i++) {
        uint8_t vaddr = EEPROM.read(REGION_BOARD_VADDR + i);
        if (!resolve_vaddr(vaddr).ok) continue;
        bool okFlag;
        uint8_t mark = mcp_read_reg(vaddr, MCP_DEFVALA, &okFlag);
        if (!okFlag || mark == CHIP_MARK) continue;
        apply_board_hw(i);
        char buf[48];
        snprintf(buf, sizeof(buf), "!CHIP %02X RESET -- set up again", vaddr);
        Serial.println(buf);
        anyReset = true;
    }
    // The boot sync: every pens back to its panel position, LEDs follow the feedback.
    if (anyReset && g_runtimeOn) rt_start();
}

// ---------------------------------------------------------------------------
// Command handlers
// (strtok state is live on entry -- use strtok(nullptr, " ") for next token)
// ---------------------------------------------------------------------------

static void cmdPing() { Serial.println(F("PONG")); }

// "RT 0" stops the runtime loop, "RT 1" starts it again (with the boot sync:
// every pens to its panel position). "RT" alone reports
// "RT <0|1> <pens error mask, hex> <dreieskive error 0|1>". The config tool
// stops the runtime while connected so the two don't drive the same pins.
static void cmdRT() {
    char* arg = strtok(nullptr, " ");
    if (!arg) {
        char buf[32];
        snprintf(buf, sizeof(buf), "RT %d %08lX %d", g_runtimeOn ? 1 : 0, (unsigned long)g_rtPensError, g_rtDreiError ? 1 : 0);
        Serial.println(buf);
        return;
    }
    if (arg[1] != '\0' || (arg[0] != '0' && arg[0] != '1')) { errCmd(F("bad arg -- use 0 or 1")); return; }
    if (!g_prodMode) { errCmd(F("test mode -- runtime needs I2C")); return; }
    if (arg[0] == '1' && !g_layoutOk) { errCmd(F("eeprom layout -- erase (EC) or convert first")); return; }
    if (arg[0] == '1') rt_start(); else g_runtimeOn = false;
    ok();
}

// "SITE 1 MODE P LAYOUT <stored> <expected>", versions as 4 hex digits.
static void cmdSI() {
    char buf[40];
    snprintf(buf, sizeof(buf), "SITE 1 MODE %c LAYOUT %04X %04X", g_prodMode ? 'P' : 'T', stored_layout(), LAYOUT_VERSION);
    Serial.println(buf);
}

// Commands that use EEPROM contents refuse while the layout version differs.
static bool layout_guard() {
    if (g_layoutOk) return true;
    errCmd(F("eeprom layout -- erase (EC) or convert first"));
    return false;
}

// Test/Prod mode gate ("SETMODE T"/"SETMODE P") -- see ADDR_MODE above for
// the full reasoning. Only writes the stored EEPROM byte; g_prodMode (and
// therefore whether Wire.begin()/apply_all_board_hw() ran) is only ever set
// in setup(), so a mode change needs a reset (RST) to actually take effect
// -- deliberately, so switching modes can never interrupt a bring-up
// sequence or a switch mid-throw.
static void cmdSETMODE() {
    char* arg = strtok(nullptr, " ");
    if (!arg || arg[1] != '\0' || (arg[0] != 'T' && arg[0] != 'P')) { errCmd(F("bad mode -- use T or P")); return; }
    EEPROM.update(ADDR_MODE, arg[0] == 'P' ? MODE_PROD : (uint8_t)'T');
    ok();
}

static void cmdER() {
    uint16_t addr;
    if (!parseHex(strtok(nullptr, " "), &addr)) { errCmd(F("bad addr")); return; }
    char buf[3];
    snprintf(buf, sizeof(buf), "%02X", EEPROM.read(addr));
    Serial.println(buf);
}

static void cmdEW() {
    uint16_t addr, val;
    if (!parseHex(strtok(nullptr, " "), &addr)) { errCmd(F("bad addr")); return; }
    if (!parseHex(strtok(nullptr, " "), &val))  { errCmd(F("bad val"));  return; }
    EEPROM.update(addr, (uint8_t)val);
    ok();
}

// Erases the whole EEPROM except the Test/Prod mode byte, then writes the
// current layout version. The runtime stops: its lists came from the old data.
static void cmdEC() {
    g_runtimeOn = false;
    for (uint16_t a = 0; a < EEPROM_SIZE; a++) if (a != ADDR_MODE) EEPROM.update(a, 0xFF);
    EEPROM.update(ADDR_LAYOUT_LO, (uint8_t)(LAYOUT_VERSION & 0xFF));
    EEPROM.update(ADDR_LAYOUT_HI, (uint8_t)(LAYOUT_VERSION >> 8));
    g_layoutOk = true;
    ok();
}

// ---- Raw discovery primitives (Motor Scan / bench debug only) -------------

static void cmdMDIR() {
    uint16_t vaddr, mask; uint8_t isB;
    if (!parseHex(strtok(nullptr, " "), &vaddr)) { errCmd(F("bad vaddr")); return; }
    if (!parsePort(strtok(nullptr, " "), &isB))  { errCmd(F("bad port"));  return; }
    if (!parseHex(strtok(nullptr, " "), &mask))  { errCmd(F("bad mask"));  return; }
    bool okFlag;
    mcp_write_reg((uint8_t)vaddr, isB ? MCP_IODIRB : MCP_IODIRA, (uint8_t)mask, &okFlag);
    if (okFlag) ok(); else errCmd(F("i2c"));
}

static void cmdMPU() {
    uint16_t vaddr, mask; uint8_t isB;
    if (!parseHex(strtok(nullptr, " "), &vaddr)) { errCmd(F("bad vaddr")); return; }
    if (!parsePort(strtok(nullptr, " "), &isB))  { errCmd(F("bad port"));  return; }
    if (!parseHex(strtok(nullptr, " "), &mask))  { errCmd(F("bad mask"));  return; }
    bool okFlag;
    mcp_write_reg((uint8_t)vaddr, isB ? MCP_GPPUB : MCP_GPPUA, (uint8_t)mask, &okFlag);
    if (okFlag) ok(); else errCmd(F("i2c"));
}

static void cmdMW() {
    uint16_t vaddr, val; uint8_t isB;
    if (!parseHex(strtok(nullptr, " "), &vaddr)) { errCmd(F("bad vaddr")); return; }
    if (!parsePort(strtok(nullptr, " "), &isB))  { errCmd(F("bad port"));  return; }
    if (!parseHex(strtok(nullptr, " "), &val))   { errCmd(F("bad val"));   return; }
    bool okFlag;
    mcp_write_reg((uint8_t)vaddr, isB ? MCP_OLATB : MCP_OLATA, (uint8_t)val, &okFlag);
    if (okFlag) ok(); else errCmd(F("i2c"));
}

static void cmdMR() {
    uint16_t vaddr; uint8_t isB;
    if (!parseHex(strtok(nullptr, " "), &vaddr)) { errCmd(F("bad vaddr")); return; }
    if (!parsePort(strtok(nullptr, " "), &isB))  { errCmd(F("bad port"));  return; }
    bool okFlag;
    uint8_t v = mcp_read_reg((uint8_t)vaddr, isB ? MCP_GPIOB : MCP_GPIOA, &okFlag);
    if (!okFlag) { errCmd(F("i2c")); return; }
    char buf[3];
    snprintf(buf, sizeof(buf), "%02X", v);
    Serial.println(buf);
}

// Generic MCP register read -- "MRR <vaddr> <reg>", reg in hex. A raw
// diagnostic for bring-up: lets the PC read IODIR/OLAT/GPPU directly to
// verify a pin's actual configured direction and latch, not just its
// live level (MR / GPIO).
static void cmdMRR() {
    uint16_t vaddr, reg;
    if (!parseHex(strtok(nullptr, " "), &vaddr)) { errCmd(F("bad vaddr")); return; }
    if (!parseHex(strtok(nullptr, " "), &reg))   { errCmd(F("bad reg"));   return; }
    bool okFlag;
    uint8_t v = mcp_read_reg((uint8_t)vaddr, (uint8_t)reg, &okFlag);
    if (!okFlag) { errCmd(F("i2c")); return; }
    char buf[3];
    snprintf(buf, sizeof(buf), "%02X", v);
    Serial.println(buf);
}

// Generic MCP register write -- "MRW <vaddr> <reg> <val>", hex. MRR's
// counterpart for bench diagnostics, e.g. faking a chip reset (IODIR FF,
// GPPU 00, DEFVALA 00) to test the reset check.
static void cmdMRW() {
    uint16_t vaddr, reg, val;
    if (!parseHex(strtok(nullptr, " "), &vaddr)) { errCmd(F("bad vaddr")); return; }
    if (!parseHex(strtok(nullptr, " "), &reg))   { errCmd(F("bad reg"));   return; }
    if (!parseHex(strtok(nullptr, " "), &val))   { errCmd(F("bad val"));   return; }
    bool okFlag;
    mcp_write_reg((uint8_t)vaddr, (uint8_t)reg, (uint8_t)val, &okFlag);
    if (okFlag) ok(); else errCmd(F("i2c"));
}

// Mux presence check ("MUX", no args). i2c_select_bus() ignores the mux's
// ACK on purpose, so nothing else can tell whether one is fitted. Probes
// MUX_ADDR with an address-only write (changes nothing), then reads back the
// control byte -- the channel(s) left selected by the last transaction.
// -> "ACK <ctrl hex>" | "NACK <endTransmission code>" (2 = no device,
// 5 = timeout, i.e. a bus fault rather than just no mux).
// "MUX <ctrl hex>" writes the control byte instead (00 = no channel) ->
// "OK" | "NACK <code>". Lets I2CD measure one bus segment at a time; holds
// only until the next MCP access selects its own bus.
static void cmdMUX() {
    if (!g_prodMode) { errCmd(F("test mode -- I2C off")); return; }
    char* arg = strtok(nullptr, " ");
    uint16_t ctrl = 0;
    if (arg && (!parseHex(arg, &ctrl) || ctrl > 0xFF)) { errCmd(F("bad ctrl")); return; }
    Wire.beginTransmission(MUX_ADDR);
    if (arg) Wire.write((uint8_t)ctrl);
    uint8_t err = Wire.endTransmission();
    char buf[10];
    if (arg && err == 0) { ok(); return; }
    if (err != 0) {
        snprintf(buf, sizeof(buf), "NACK %u", err);
        Serial.println(buf);
        return;
    }
    Wire.requestFrom((int)MUX_ADDR, 1);
    if (!Wire.available()) { Serial.println(F("ACK --")); return; }
    snprintf(buf, sizeof(buf), "ACK %02X", Wire.read());
    Serial.println(buf);
}

// I2C bus diagnostic ("I2CD", no args). SDA/SCL (PC4/PC5 on this Uno, also
// ADC4/ADC5) are plain AVR GPIO -- and analog-readable -- pins once the TWI
// peripheral releases them. For diagnosing an install where the board
// worked on the bench (short cable) but not once mounted with the real
// cable run. Detaches TWI, samples both lines first with the AVR's internal
// pull-up enabled (matches Wire's normal idle state), then again with it
// disabled (isolates whether an external pull-up -- e.g. on the SCB board
// -- is actually reaching this line), then restores both pull-up and TWI
// before returning so I2C keeps working afterward.
//
// Each phase runs ~1s (N digital samples at 1ms apart -- 50 mains cycles at
// 50Hz), not a quick snapshot: a genuinely open/floating wire can pick up
// enough mains hum to swing across the logic threshold, which a handful of
// microsecond-spaced reads can miss entirely. Alongside the digital
// high-count, ~20 analogRead() snapshots spread across the same second
// track min/max millivolts -- a wide swing is the noise/floating signature
// even on samples that all happened to read digitally high; a narrow band
// well below ~4.7-5.1V is a weak/resistive connection instead. The PC side
// (cmdI2CD's caller) does the classification from these raw numbers.
static void cmdI2CD() {
    uint8_t twcrSaved = TWCR;
    TWCR &= (uint8_t)~(1 << TWEN); // release SDA/SCL from the TWI peripheral

    const uint16_t N = 1000;       // ~1s at 1ms/sample
    const uint16_t MV_EVERY = 50;  // an analogRead pair every 50 digital samples (~20 across the window)

    DDRC  &= (uint8_t)~((1 << 4) | (1 << 5)); // input
    PORTC |= (1 << 4) | (1 << 5);             // internal pull-up on
    delay(2);
    uint16_t sdaHiPu = 0, sclHiPu = 0;
    uint16_t sdaMvPuMin = 9999, sdaMvPuMax = 0, sclMvPuMin = 9999, sclMvPuMax = 0;
    for (uint16_t i = 0; i < N; i++) {
        uint8_t p = PINC;
        if (p & (1 << 4)) sdaHiPu++;
        if (p & (1 << 5)) sclHiPu++;
        if (i % MV_EVERY == 0) {
            uint16_t sMv = (uint16_t)((uint32_t)analogRead(A4) * 5000UL / 1023UL);
            uint16_t cMv = (uint16_t)((uint32_t)analogRead(A5) * 5000UL / 1023UL);
            if (sMv < sdaMvPuMin) sdaMvPuMin = sMv;
            if (sMv > sdaMvPuMax) sdaMvPuMax = sMv;
            if (cMv < sclMvPuMin) sclMvPuMin = cMv;
            if (cMv > sclMvPuMax) sclMvPuMax = cMv;
        }
        delay(1);
    }

    PORTC &= (uint8_t)~((1 << 4) | (1 << 5)); // internal pull-up off, still input
    delay(2);
    uint16_t sdaHiNp = 0, sclHiNp = 0;
    uint16_t sdaMvNpMin = 9999, sdaMvNpMax = 0, sclMvNpMin = 9999, sclMvNpMax = 0;
    // Transition timing, piggybacked on the same 1ms-spaced PINC reads
    // already being taken for the high-count above (no extra ADC cost, no
    // change to sample cadence). Every sample index is 1ms, so the gap
    // between consecutive transitions is directly in ms. A real 50Hz pickup
    // crosses the logic threshold roughly every ~10ms (twice per 20ms
    // cycle) fairly consistently -- narrow min/max gap clustering near 10ms
    // is that signature; wide/irregular gaps point at a flaky mechanical
    // connection (intermittent contact) instead of ambient noise.
    uint8_t prevP = PINC;
    uint16_t sdaTrans = 0, sclTrans = 0, sdaLastIdx = 0, sclLastIdx = 0;
    uint16_t sdaGapMin = 0xFFFF, sdaGapMax = 0, sclGapMin = 0xFFFF, sclGapMax = 0;
    for (uint16_t i = 0; i < N; i++) {
        uint8_t p = PINC;
        if (p & (1 << 4)) sdaHiNp++;
        if (p & (1 << 5)) sclHiNp++;
        if ((p & (1 << 4)) != (prevP & (1 << 4))) {
            if (sdaTrans > 0) {
                uint16_t gap = (uint16_t)(i - sdaLastIdx);
                if (gap < sdaGapMin) sdaGapMin = gap;
                if (gap > sdaGapMax) sdaGapMax = gap;
            }
            sdaLastIdx = i;
            sdaTrans++;
        }
        if ((p & (1 << 5)) != (prevP & (1 << 5))) {
            if (sclTrans > 0) {
                uint16_t gap = (uint16_t)(i - sclLastIdx);
                if (gap < sclGapMin) sclGapMin = gap;
                if (gap > sclGapMax) sclGapMax = gap;
            }
            sclLastIdx = i;
            sclTrans++;
        }
        prevP = p;
        if (i % MV_EVERY == 0) {
            uint16_t sMv = (uint16_t)((uint32_t)analogRead(A4) * 5000UL / 1023UL);
            uint16_t cMv = (uint16_t)((uint32_t)analogRead(A5) * 5000UL / 1023UL);
            if (sMv < sdaMvNpMin) sdaMvNpMin = sMv;
            if (sMv > sdaMvNpMax) sdaMvNpMax = sMv;
            if (cMv < sclMvNpMin) sclMvNpMin = cMv;
            if (cMv > sclMvNpMax) sclMvNpMax = cMv;
        }
        delay(1);
    }
    if (sdaGapMin == 0xFFFF) sdaGapMin = 0; // fewer than 2 transitions -- no gap to report
    if (sclGapMin == 0xFFFF) sclGapMin = 0;

    PORTC |= (1 << 4) | (1 << 5); // restore idle state (input, pull-up on)
    TWCR = twcrSaved;             // restore TWI

    char buf[128];
    snprintf(buf, sizeof(buf), "%u %u %u %u %u %u %u %u %u %u %u %u %u %u %u %u %u %u %u",
             sdaHiPu, sdaHiNp, sclHiPu, sclHiNp, N,
             sdaMvPuMin, sdaMvPuMax, sdaMvNpMin, sdaMvNpMax,
             sclMvPuMin, sclMvPuMax, sclMvNpMin, sclMvNpMax,
             sdaTrans, sdaGapMin, sdaGapMax, sclTrans, sclGapMin, sclGapMax);
    Serial.println(buf);
}

// "PR <vaddr>" -> all 16 pin levels as 4 hex digits (bit 0 = A0, bit 15 = B7).
static void cmdPR() {
    uint16_t vaddr;
    if (!parseHex(strtok(nullptr, " "), &vaddr)) { errCmd(F("bad vaddr")); return; }
    bool okFlag;
    uint16_t v = pins_read((uint8_t)vaddr, &okFlag);
    if (!okFlag) { errCmd(F("i2c")); return; }
    char buf[5];
    snprintf(buf, sizeof(buf), "%04X", v);
    Serial.println(buf);
}

// "PW <vaddr> <mask16> <value16>" -> sets the masked pins, one write.
static void cmdPW() {
    uint16_t vaddr, mask, value;
    if (!parseHex(strtok(nullptr, " "), &vaddr)) { errCmd(F("bad vaddr")); return; }
    if (!parseHex(strtok(nullptr, " "), &mask))  { errCmd(F("bad mask"));  return; }
    if (!parseHex(strtok(nullptr, " "), &value)) { errCmd(F("bad value")); return; }
    if (pins_write((uint8_t)vaddr, mask, value)) ok(); else errCmd(F("i2c"));
}

static void cmdMBIT() {
    uint16_t vaddr, bit, val; uint8_t isB;
    if (!parseHex(strtok(nullptr, " "), &vaddr))            { errCmd(F("bad vaddr")); return; }
    if (!parsePort(strtok(nullptr, " "), &isB))             { errCmd(F("bad port"));  return; }
    if (!parseUint(strtok(nullptr, " "), &bit) || bit > 7)  { errCmd(F("bad bit"));   return; }
    if (!parseUint(strtok(nullptr, " "), &val) || val > 1)  { errCmd(F("bad val"));   return; }

    uint8_t iodirReg = isB ? MCP_IODIRB : MCP_IODIRA;
    uint8_t olatReg  = isB ? MCP_OLATB  : MCP_OLATA;
    bool okFlag;

    // MBIT is a raw "just set the pin" primitive (Command mode's signal/
    // status-light/Motor Pin Test writes) -- force this one bit to output
    // first, rather than assuming it already is. A bit whose board-hardware-
    // table fact (e.g. inverter-enable) was declared via SCU after the last
    // reset/HWU is still configured as input at this point -- apply_board_hw()
    // only re-applies IODIR on a reset or HWU, not on a plain SCU write -- and
    // an OLAT write to an input-configured pin is silently ignored by the
    // MCP23017.
    uint8_t iodir = mcp_read_reg((uint8_t)vaddr, iodirReg, &okFlag);
    if (!okFlag) { errCmd(F("i2c read")); return; }
    uint8_t iodirNext = iodir & (uint8_t)~(1 << bit);
    if (iodirNext != iodir) {
        mcp_write_reg((uint8_t)vaddr, iodirReg, iodirNext, &okFlag);
        if (!okFlag) { errCmd(F("i2c write")); return; }
    }

    uint8_t cur = mcp_read_reg((uint8_t)vaddr, olatReg, &okFlag);
    if (!okFlag) { errCmd(F("i2c read")); return; }
    uint8_t next = val ? (uint8_t)(cur | (1 << bit)) : (uint8_t)(cur & ~(1 << bit));
    mcp_write_reg((uint8_t)vaddr, olatReg, next, &okFlag);
    if (okFlag) ok(); else errCmd(F("i2c write"));
}

// ---- Board hardware table bulk transfer (HWU/HWD) --------------------------

static void cmdHWU() {
    if (!layout_guard()) return;
    Serial.println(F("READY"));
    char line[48];
    bool okAll = true;
    while (okAll) {
        if (!readLine(line, sizeof(line))) { Serial.println(F("ERR timeout")); okAll = false; break; }
        if (strcmp_P(line, PSTR("END")) == 0) break;

        uint16_t vaddr, iodirA, iodirB, gppuA, gppuB;
        char* t1 = strtok(line, " ");
        char* t2 = strtok(nullptr, " ");
        char* t3 = strtok(nullptr, " ");
        char* t4 = strtok(nullptr, " ");
        char* t5 = strtok(nullptr, " ");
        if (!parseHex(t1, &vaddr) || !parseHex(t2, &iodirA) || !parseHex(t3, &iodirB) ||
            !parseHex(t4, &gppuA) || !parseHex(t5, &gppuB)) {
            Serial.println(F("ERR parse")); okAll = false; break;
        }
        uint8_t slot;
        if (!board_find_slot((uint8_t)vaddr, &slot) && !board_alloc_slot(&slot)) {
            Serial.println(F("ERR full")); okAll = false; break;
        }
        EEPROM.update(REGION_BOARD_VADDR  + slot, (uint8_t)vaddr);
        EEPROM.update(REGION_BOARD_IODIRA + slot, (uint8_t)iodirA);
        EEPROM.update(REGION_BOARD_IODIRB + slot, (uint8_t)iodirB);
        EEPROM.update(REGION_BOARD_GPPUA  + slot, (uint8_t)gppuA);
        EEPROM.update(REGION_BOARD_GPPUB  + slot, (uint8_t)gppuB);
        Serial.println(F("OK"));
    }
    if (okAll) {
        Serial.println(F("STORED"));
        apply_all_board_hw(); // live re-apply, no reboot needed
    }
}

static void cmdHWD() {
    if (!layout_guard()) { Serial.println(F("END")); return; }
    for (uint8_t i = 0; i < BOARD_CAP; i++) {
        uint8_t vaddr = EEPROM.read(REGION_BOARD_VADDR + i);
        if (vaddr == 0xFF) continue;
        char buf[24];
        snprintf(buf, sizeof(buf), "%02X %02X %02X %02X %02X",
            vaddr,
            EEPROM.read(REGION_BOARD_IODIRA + i),
            EEPROM.read(REGION_BOARD_IODIRB + i),
            EEPROM.read(REGION_BOARD_GPPUA  + i),
            EEPROM.read(REGION_BOARD_GPPUB  + i));
        Serial.println(buf);
    }
    Serial.println(F("END"));
}

// ---- Switch-table commands (Command mode; later the autonomous loop) ------

static void cmdSW() {
    if (!layout_guard()) return;
    uint16_t slot, timeoutMs;
    char* slotTok = strtok(nullptr, " ");
    char* posTok  = strtok(nullptr, " ");
    char* toTok   = strtok(nullptr, " ");
    if (!parseUint(slotTok, &slot) || slot >= SWITCH_CAP) { errCmd(F("bad slot")); return; }
    if (!posTok || (posTok[0] != 'R' && posTok[0] != 'A') || posTok[1] != '\0') { errCmd(F("bad pos")); return; }
    if (!parseUint(toTok, &timeoutMs)) { errCmd(F("bad timeout")); return; }

    SwitchRec r = resolve_switch((uint8_t)slot);
    if (!r.configured) { errCmd(F("unconfigured")); return; }
    if (!drive_motor(r, (posTok[0] == 'R') ? r.polarity : (uint8_t)(1 - r.polarity))) { errCmd(F("i2c")); return; }
    if (!r.hasFeedback) { ok(); return; }

    unsigned long deadline = millis() + timeoutMs;
    while ((long)(millis() - deadline) < 0) {
        bool okFlag;
        SwitchState s = read_switch_state(r, &okFlag);
        if (okFlag && (s == SW_RETT || s == SW_AVVIK)) {
            Serial.print(F("OK "));
            Serial.println(switchStateName(s));
            return;
        }
        delay(5);
    }
    Serial.println(F("TIMEOUT"));
}

static void cmdSR() {
    if (!layout_guard()) return;
    uint16_t slot;
    if (!parseUint(strtok(nullptr, " "), &slot) || slot >= SWITCH_CAP) { errCmd(F("bad slot")); return; }
    SwitchRec r = resolve_switch((uint8_t)slot);
    if (!r.configured) { errCmd(F("unconfigured")); return; }
    if (!r.hasFeedback) { errCmd(F("no feedback")); return; }
    bool okFlag;
    SwitchState s = read_switch_state(r, &okFlag);
    if (!okFlag) { errCmd(F("i2c")); return; }
    Serial.println(switchStateName(s));
}

// ---- System-config bulk transfer (SCU/SCD) ---------------------------------
// A pin is written "VVPP": vaddr and pin 0-15 as 4 hex digits, FFFF = not set.
//   S <slot> <motor VVPP> <motor pin 2|FF> <pol> <rett VVPP> <avvik VVPP>
//   P <slot> <kind|FF> <target> <pol> <primary VVPP> <secondary VVPP>
//   Z                                   (clear the panel LED table)
//   Q <idx> <VVPP> <target> <role>
//   D <A VVPP> <B VVPP> <cwpol>
//   L <board> <VVPP>                    (status LED)
//   G <board> <red> <green1> <green2>   (signal lamps)
//   V <board> <VVPP>                    (inverter enable)
//   T <board> <VVPP> <activeHigh>       (track detection)
// <board> is the board's position in boards.json (0-15).

static bool parsePinRef(const char* s, uint8_t* vaddr, uint8_t* pin) {
    uint16_t v;
    if (!s || strlen(s) != 4 || !parseHex(s, &v)) return false;
    *vaddr = (uint8_t)(v >> 8);
    *pin = (uint8_t)(v & 0xFF);
    return v == 0xFFFF || pin_ok(*vaddr, *pin);
}

static bool parseByte(const char* s, uint8_t* out) {
    uint16_t v;
    if (!parseHex(s, &v) || v > 0xFF) return false;
    *out = (uint8_t)v;
    return true;
}

static void put_pin(uint16_t vaddrAddr, uint16_t pinAddr, uint8_t vaddr, uint8_t pin) {
    EEPROM.update(vaddrAddr, vaddr);
    EEPROM.update(pinAddr, pin);
}

static void cmdSCU() {
    if (!layout_guard()) return;
    Serial.println(F("READY"));
    char line[48];
    bool okAll = true;
    while (okAll) {
        if (!readLine(line, sizeof(line))) { Serial.println(F("ERR timeout")); okAll = false; break; }
        if (strcmp_P(line, PSTR("END")) == 0) break;

        char* tag = strtok(line, " ");
        bool parsed = false;
        uint16_t idx;
        uint8_t v1, p1, v2, p2, v3, p3, b1, b2, b3;

        if (!tag) {
        }
        else if (strcmp_P(tag, PSTR("S")) == 0) {
            parsed = parseUint(strtok(nullptr, " "), &idx) && idx < SWITCH_CAP &&
                     parsePinRef(strtok(nullptr, " "), &v1, &p1) &&
                     parseByte(strtok(nullptr, " "), &b1) && (b1 <= 15 || b1 == 0xFF) &&
                     parseByte(strtok(nullptr, " "), &b2) &&
                     parsePinRef(strtok(nullptr, " "), &v2, &p2) &&
                     parsePinRef(strtok(nullptr, " "), &v3, &p3);
            if (parsed) {
                put_pin(REGION_SLOT_MVADDR + idx, REGION_SLOT_MPIN + idx, v1, p1);
                EEPROM.update(REGION_SLOT_MPIN2 + idx, b1);
                EEPROM.update(REGION_SLOT_POL + idx, b2);
                put_pin(REGION_SLOT_RVADDR + idx, REGION_SLOT_RPIN + idx, v2, p2);
                put_pin(REGION_SLOT_AVADDR + idx, REGION_SLOT_APIN + idx, v3, p3);
            }
        }
        else if (strcmp_P(tag, PSTR("P")) == 0) {
            parsed = parseUint(strtok(nullptr, " "), &idx) && idx < SVBSW_CAP &&
                     parseByte(strtok(nullptr, " "), &b1) &&
                     parseByte(strtok(nullptr, " "), &b2) &&
                     parseByte(strtok(nullptr, " "), &b3) &&
                     parsePinRef(strtok(nullptr, " "), &v1, &p1) &&
                     parsePinRef(strtok(nullptr, " "), &v2, &p2);
            if (parsed) {
                EEPROM.update(REGION_SVBSW_KIND    + idx, b1);
                EEPROM.update(REGION_SVBSW_TGTSLOT + idx, b2);
                EEPROM.update(REGION_SVBSW_POL     + idx, b3);
                put_pin(REGION_SVBSW_PRI_V + idx, REGION_SVBSW_PRI_P + idx, v1, p1);
                put_pin(REGION_SVBSW_SEC_V + idx, REGION_SVBSW_SEC_P + idx, v2, p2);
            }
        }
        else if (strcmp_P(tag, PSTR("Z")) == 0) {
            for (uint8_t i = 0; i < PLED_CAP; i++) EEPROM.update(REGION_PLED_VADDR + i, 0xFF);
            parsed = true;
        }
        else if (strcmp_P(tag, PSTR("Q")) == 0) {
            parsed = parseUint(strtok(nullptr, " "), &idx) && idx < PLED_CAP &&
                     parsePinRef(strtok(nullptr, " "), &v1, &p1) &&
                     parseByte(strtok(nullptr, " "), &b1) &&
                     parseByte(strtok(nullptr, " "), &b2);
            if (parsed) {
                put_pin(REGION_PLED_VADDR + idx, REGION_PLED_PIN + idx, v1, p1);
                EEPROM.update(REGION_PLED_TARGET + idx, b1);
                EEPROM.update(REGION_PLED_ROLE   + idx, b2);
            }
        }
        else if (strcmp_P(tag, PSTR("D")) == 0) {
            parsed = parsePinRef(strtok(nullptr, " "), &v1, &p1) &&
                     parsePinRef(strtok(nullptr, " "), &v2, &p2) &&
                     parseByte(strtok(nullptr, " "), &b1);
            if (parsed) {
                put_pin(ADDR_DREI_A_VADDR, ADDR_DREI_A_PIN, v1, p1);
                put_pin(ADDR_DREI_B_VADDR, ADDR_DREI_B_PIN, v2, p2);
                EEPROM.update(ADDR_DREI_CWPOL, b1);
            }
        }
        else if (strcmp_P(tag, PSTR("L")) == 0 || strcmp_P(tag, PSTR("V")) == 0) {
            bool isLed = tag[0] == 'L';
            parsed = parseUint(strtok(nullptr, " "), &idx) && idx < DEV_CAP &&
                     parsePinRef(strtok(nullptr, " "), &v1, &p1);
            if (parsed) put_pin((isLed ? REGION_LED_VADDR : REGION_INV_VADDR) + idx, (isLed ? REGION_LED_PIN : REGION_INV_PIN) + idx, v1, p1);
        }
        else if (strcmp_P(tag, PSTR("G")) == 0) {
            parsed = parseUint(strtok(nullptr, " "), &idx) && idx < DEV_CAP &&
                     parsePinRef(strtok(nullptr, " "), &v1, &p1) &&
                     parsePinRef(strtok(nullptr, " "), &v2, &p2) &&
                     parsePinRef(strtok(nullptr, " "), &v3, &p3);
            if (parsed) {
                put_pin(REGION_SIG_R_VADDR + idx,  REGION_SIG_R_PIN + idx,  v1, p1);
                put_pin(REGION_SIG_G1_VADDR + idx, REGION_SIG_G1_PIN + idx, v2, p2);
                put_pin(REGION_SIG_G2_VADDR + idx, REGION_SIG_G2_PIN + idx, v3, p3);
            }
        }
        else if (strcmp_P(tag, PSTR("T")) == 0) {
            parsed = parseUint(strtok(nullptr, " "), &idx) && idx < DEV_CAP &&
                     parsePinRef(strtok(nullptr, " "), &v1, &p1) &&
                     parseByte(strtok(nullptr, " "), &b1) && b1 <= 1;
            if (parsed) {
                put_pin(REGION_TRK_VADDR + idx, REGION_TRK_PIN + idx, v1, p1);
                EEPROM.update(REGION_TRK_ACTIVEHI + idx, b1);
            }
        }
        if (parsed) Serial.println(F("OK"));
        else { Serial.println(F("ERR parse")); okAll = false; }
    }
    if (okAll) Serial.println(F("STORED"));
}

static void printPin(uint8_t vaddr, uint8_t pin) {
    char buf[6];
    snprintf(buf, sizeof(buf), " %02X%02X", vaddr, pin);
    Serial.print(buf);
}

static void printByte(uint8_t b) {
    char buf[4];
    snprintf(buf, sizeof(buf), " %02X", b);
    Serial.print(buf);
}

// Raw values, unchecked, so the config tool's Verify EEPROM sees bad ones too.
static void cmdSCD() {
    if (!layout_guard()) { Serial.println(F("END")); return; }
    for (uint8_t i = 0; i < SWITCH_CAP; i++) {
        if (EEPROM.read(REGION_SLOT_MVADDR + i) == 0xFF) continue;
        Serial.print(F("S ")); Serial.print(i);
        printPin(EEPROM.read(REGION_SLOT_MVADDR + i), EEPROM.read(REGION_SLOT_MPIN + i));
        printByte(EEPROM.read(REGION_SLOT_MPIN2 + i));
        printByte(EEPROM.read(REGION_SLOT_POL + i));
        printPin(EEPROM.read(REGION_SLOT_RVADDR + i), EEPROM.read(REGION_SLOT_RPIN + i));
        printPin(EEPROM.read(REGION_SLOT_AVADDR + i), EEPROM.read(REGION_SLOT_APIN + i));
        Serial.println();
    }
    for (uint8_t i = 0; i < SVBSW_CAP; i++) {
        if (EEPROM.read(REGION_SVBSW_KIND + i) == 0xFF) continue;
        Serial.print(F("P ")); Serial.print(i);
        printByte(EEPROM.read(REGION_SVBSW_KIND + i));
        printByte(EEPROM.read(REGION_SVBSW_TGTSLOT + i));
        printByte(EEPROM.read(REGION_SVBSW_POL + i));
        printPin(EEPROM.read(REGION_SVBSW_PRI_V + i), EEPROM.read(REGION_SVBSW_PRI_P + i));
        printPin(EEPROM.read(REGION_SVBSW_SEC_V + i), EEPROM.read(REGION_SVBSW_SEC_P + i));
        Serial.println();
    }
    for (uint8_t i = 0; i < PLED_CAP; i++) {
        if (EEPROM.read(REGION_PLED_VADDR + i) == 0xFF) continue;
        Serial.print(F("Q ")); Serial.print(i);
        printPin(EEPROM.read(REGION_PLED_VADDR + i), EEPROM.read(REGION_PLED_PIN + i));
        printByte(EEPROM.read(REGION_PLED_TARGET + i));
        printByte(EEPROM.read(REGION_PLED_ROLE + i));
        Serial.println();
    }
    if (EEPROM.read(ADDR_DREI_A_VADDR) != 0xFF) {
        Serial.print('D');
        printPin(EEPROM.read(ADDR_DREI_A_VADDR), EEPROM.read(ADDR_DREI_A_PIN));
        printPin(EEPROM.read(ADDR_DREI_B_VADDR), EEPROM.read(ADDR_DREI_B_PIN));
        printByte(EEPROM.read(ADDR_DREI_CWPOL));
        Serial.println();
    }
    for (uint8_t i = 0; i < DEV_CAP; i++) {
        if (EEPROM.read(REGION_LED_VADDR + i) != 0xFF) {
            Serial.print(F("L ")); Serial.print(i);
            printPin(EEPROM.read(REGION_LED_VADDR + i), EEPROM.read(REGION_LED_PIN + i));
            Serial.println();
        }
        if (EEPROM.read(REGION_SIG_R_VADDR + i) != 0xFF) {
            Serial.print(F("G ")); Serial.print(i);
            printPin(EEPROM.read(REGION_SIG_R_VADDR + i),  EEPROM.read(REGION_SIG_R_PIN + i));
            printPin(EEPROM.read(REGION_SIG_G1_VADDR + i), EEPROM.read(REGION_SIG_G1_PIN + i));
            printPin(EEPROM.read(REGION_SIG_G2_VADDR + i), EEPROM.read(REGION_SIG_G2_PIN + i));
            Serial.println();
        }
        if (EEPROM.read(REGION_INV_VADDR + i) != 0xFF) {
            Serial.print(F("V ")); Serial.print(i);
            printPin(EEPROM.read(REGION_INV_VADDR + i), EEPROM.read(REGION_INV_PIN + i));
            Serial.println();
        }
        if (EEPROM.read(REGION_TRK_VADDR + i) != 0xFF) {
            Serial.print(F("T ")); Serial.print(i);
            printPin(EEPROM.read(REGION_TRK_VADDR + i), EEPROM.read(REGION_TRK_PIN + i));
            printByte(EEPROM.read(REGION_TRK_ACTIVEHI + i));
            Serial.println();
        }
    }
    Serial.println(F("END"));
}

// ---------------------------------------------------------------------------
// Command dispatcher
// ---------------------------------------------------------------------------
static void dispatch(char* line) {
    char* cmd = strtok(line, " ");
    if (!cmd || !*cmd) return;

    if      (strcmp_P(cmd, PSTR("PING"))  == 0) cmdPing();
    else if (strcmp_P(cmd, PSTR("SI"))    == 0) cmdSI();
    else if (strcmp_P(cmd, PSTR("ER"))    == 0) cmdER();
    else if (strcmp_P(cmd, PSTR("EW"))    == 0) cmdEW();
    else if (strcmp_P(cmd, PSTR("EC"))    == 0) cmdEC();
    else if (strcmp_P(cmd, PSTR("MDIR"))  == 0) cmdMDIR();
    else if (strcmp_P(cmd, PSTR("MPU"))   == 0) cmdMPU();
    else if (strcmp_P(cmd, PSTR("MW"))    == 0) cmdMW();
    else if (strcmp_P(cmd, PSTR("MR"))    == 0) cmdMR();
    else if (strcmp_P(cmd, PSTR("MRR"))   == 0) cmdMRR();
    else if (strcmp_P(cmd, PSTR("MRW"))   == 0) cmdMRW();
    else if (strcmp_P(cmd, PSTR("I2CD"))  == 0) cmdI2CD();
    else if (strcmp_P(cmd, PSTR("MUX"))   == 0) cmdMUX();
    else if (strcmp_P(cmd, PSTR("MBIT"))  == 0) cmdMBIT();
    else if (strcmp_P(cmd, PSTR("PR"))    == 0) cmdPR();
    else if (strcmp_P(cmd, PSTR("PW"))    == 0) cmdPW();
    else if (strcmp_P(cmd, PSTR("HWU"))   == 0) cmdHWU();
    else if (strcmp_P(cmd, PSTR("HWD"))   == 0) cmdHWD();
    else if (strcmp_P(cmd, PSTR("SW"))    == 0) cmdSW();
    else if (strcmp_P(cmd, PSTR("SR"))    == 0) cmdSR();
    else if (strcmp_P(cmd, PSTR("SCU"))   == 0) cmdSCU();
    else if (strcmp_P(cmd, PSTR("SCD"))   == 0) cmdSCD();
    else if (strcmp_P(cmd, PSTR("SETMODE")) == 0) cmdSETMODE();
    else if (strcmp_P(cmd, PSTR("RT"))    == 0) cmdRT();
    else if (strcmp_P(cmd, PSTR("RST"))   == 0) softReset();
    else {
        Serial.print(F("ERR unknown: "));
        Serial.println(cmd);
    }
}

// ---------------------------------------------------------------------------
// setup / loop
// ---------------------------------------------------------------------------
void setup() {
    wdt_disable();
    Serial.begin(115200);
    Serial.setTimeout(5000);

    g_prodMode = EEPROM.read(ADDR_MODE) == MODE_PROD;
    g_layoutOk = stored_layout() == LAYOUT_VERSION;
    if (g_prodMode) {
        Wire.begin();
        // Bound every TWI wait: without this the AVR Wire lib spins forever on
        // a bus fault (no pull-ups / no device / SDA or SCL stuck low), so a
        // single configured-but-absent board would hang the whole firmware
        // here at boot, before the command loop ever runs. On timeout
        // endTransmission() returns non-zero, which mcp_*_reg() already
        // reports as "not OK" and apply_board_hw() already tolerates --
        // bring-up just skips the missing board.
        Wire.setWireTimeout(3000 /* us */, true /* reset TWI HW on timeout */);
        if (g_layoutOk) {
            apply_all_board_hw(); // data-driven bring-up; a no-op until hardware.json is uploaded once
            rt_start();           // panel controls the layout from here on, PC or not
        }
    } else {
        // Test mode (default): TWI peripheral is never touched -- mcp_*_reg()
        // refuses on g_prodMode alone, before ever reaching Wire. Set SDA/SCL
        // to the same idle state Wire.begin() would (input, internal
        // pull-up), so a plain digital read looks normal even though nothing
        // is driving the bus.
        pinMode(A4, INPUT_PULLUP);
        pinMode(A5, INPUT_PULLUP);
    }

    status(F("LysKontroll Firmware -- EEPROM layout v2"));
    if (!g_layoutOk) {
        char buf[48];
        snprintf(buf, sizeof(buf), "!EEPROM layout %04X, firmware expects %04X", stored_layout(), LAYOUT_VERSION);
        Serial.println(buf);
        status(F("EEPROM not used until the config tool erases (EC) or converts it."));
    }
    status(g_prodMode ? F("Mode: PROD (I2C active)") : F("Mode: TEST (I2C off -- SETMODE P, then RST, to enable)"));
    status(F("Commands: PING SI ER EW EC MDIR MPU MW MR MRR MRW I2CD MUX SETMODE MBIT PR PW HWU HWD SW SR SCU SCD RT RST"));
}

// Collects serial bytes without waiting and dispatches each complete line,
// so the runtime keeps polling with no PC attached. Bulk commands (HWU, SCU)
// still read their follow-up lines with the blocking readLine().
static void serviceSerial() {
    static char line[48];
    static uint8_t n = 0;
    static bool overflow = false;
    while (Serial.available()) {
        char c = (char)Serial.read();
        if (c == '\n') {
            if (n > 0 && line[n - 1] == '\r') n--;
            line[n] = '\0';
            if (!overflow && n > 0) dispatch(line);
            n = 0;
            overflow = false;
            return; // one command per pass, so the runtime gets its turn
        }
        if (n < sizeof(line) - 1) line[n++] = c;
        else overflow = true; // too long: drop the whole line
    }
}

void loop() {
    serviceSerial();
    rt_service();
    chip_check_service();
}
