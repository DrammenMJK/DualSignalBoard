# LysKontroll — project notes for Claude

## Running hardware-in-the-loop integration tests

`DrammenMJKConfig/DrammenMJKConfig.IntegrationTests` holds tests that need a
real Arduino running `Firmware.ino` connected over USB serial (e.g.
`StatusSessionIntegrationTests`, `ArduinoConnectivityTests`). They're marked
`[Explicit("...")]` so a plain `dotnet test` on the solution skips them —
that's why the normal test run only shows 35 passing tests from
`DrammenMJKConfig.Tests` and reports 0/0 for the integration project.

To actually run them (board must be connected):

```
dotnet test DrammenMJKConfig.IntegrationTests --filter "FullyQualifiedName~StatusSessionIntegrationTests"
```

Selecting an `[Explicit]` test by name via `--filter` counts as explicitly
selecting it, which is what makes the NUnit adapter run it instead of
skipping it. This is ordinary `dotnet test`/VSTest filter syntax — nothing
Microsoft.Testing.Platform-specific about it. (`Microsoft.Testing.Platform.dll`
and friends show up in the build output only because `Microsoft.NET.Test.Sdk`
18.9.0 bundles them as a compat/bridge layer for classic VSTest via
`Microsoft.Testing.Extensions.VSTestBridge.dll` — their presence is not
evidence the MTP runner is what's actually executing tests here.)

`ArduinoTestHelper.Connect()` in that project auto-probes every available COM
port and returns whichever one answers `PING`/`SI` — don't hardcode a port
number, it isn't stable across sessions (it's been observed to drop and
reappear mid-session on this machine).

## Chatlogs

Findings from past sessions live in `chatlogs/` at the repo root, one
Markdown file per topic, named `<topic>.chatlog.md` (e.g.
`chatlogs/stillverk.chatlog.md`, `chatlogs/mcp23017-i2c-bus.chatlog.md`).
Read the relevant one before working on that topic, and write new chatlogs
there with the `.md` extension.

## Rules for switch motors and feedback (site owner)

- **Never assume where a switch is, or that it works both ways.** It may
  have just been mounted, sit between its end positions, or fail in one
  direction. Anything that drives a motor and reads its feedback (Motor
  Scan, tests, runtime) must handle that:
  - a move counts when **one** feedback contact closes -- don't require the
    other contact to open as well;
  - a retry drives the other way;
  - a switch that only works one way can still be stored with the one
    contact found (the other stays unset).
- **Feedback contacts are pulled up and close to ground.** Closed = low.
  The Rett contact closes at Rett, the Avvik contact at Avvik: Rett pin low
  + Avvik pin high = RETT, high + low = AVVIK, both high = between, both
  low = fault.
- **Don't assume the rest of the system works in order to test one part.**
  A scan or test of one board reads only that board's chips, and uses only
  the chips that answer (cable faults happen); report the missing ones.
