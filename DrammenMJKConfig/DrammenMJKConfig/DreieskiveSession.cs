using static DrammenMJKConfig.ConfigInputHelpers;

namespace DrammenMJKConfig;

// Command D: run the site's one dreieskive each way and have the operator say
// which way is clockwise. The motor has no feedback switches, so direction
// can't be detected -- only observed. Result goes to EEPROM (D record) and
// SystemConfig.json (dreieskive.cwPolarity):
//   0 = pin A high (B low) turns it clockwise
//   1 = pin B high (A low) turns it clockwise
sealed class DreieskiveSession(PinIo io, SystemConfigStore store)
{
    // Safety net: the motor never stops on its own, so don't let a missed
    // keypress leave it running.
    const int MaxRunMs = 15000;

    public void Run()
    {
        Console.WriteLine();
        Console.WriteLine("--- Dreieskive test — find which way is clockwise ---");

        var board = BoardConfig.Boards.FirstOrDefault(b => b.Dreieskive != null);
        if (board?.Dreieskive is not { } pins)
        {
            Console.WriteLine("No board in boards.json declares a dreieskive.");
            Console.WriteLine();
            return;
        }
        if (store.Download() is not { } onBoard) return;
        Console.WriteLine($"{board.Name}, pins A={pins.A} B={pins.B}. " +
            $"Current cwPolarity: {(onBoard.Dreieskive.CwPolarity is { } cw ? cw.ToString() : "not set")}.");

        if (!Stop(pins))
        {
            Console.WriteLine("No response from the board — is it connected and hardware.json uploaded?");
            Console.WriteLine();
            return;
        }

        try
        {
            bool? aIsCw = AskFirstDirection(pins);
            if (aIsCw == null) { Console.WriteLine("Aborted — nothing saved."); Console.WriteLine(); return; }

            if (!ConfirmOpposite(pins, expectCw: !aIsCw.Value))
            {
                Console.WriteLine("Direction didn't reverse — check the motor wiring/driver. Nothing saved.");
                Console.WriteLine();
                return;
            }

            var entry = new DreieskiveEntry { PinA = pins.A, PinB = pins.B, CwPolarity = aIsCw.Value ? 0 : 1 };
            if (store.Store([SystemConfigJson.DreieskiveLine(entry)], file => file.Dreieskive = entry))
                Console.WriteLine($"Saved: clockwise = {(aIsCw.Value ? pins.A : pins.B)} high (cwPolarity {entry.CwPolarity}).");
            Console.WriteLine();
        }
        finally
        {
            Stop(pins);
        }
    }

    // Runs with pin A high until the operator has seen it turn, then asks
    // which way that was. true = clockwise, false = counter-clockwise, null = Esc.
    bool? AskFirstDirection((Pin A, Pin B) pins)
    {
        while (true)
        {
            Console.Write("Watch the dreieskive. Press any key to start it (Esc = back): ");
            if (ReadKey() == EscKey) { Console.WriteLine("[Esc]"); return null; }
            Console.WriteLine();
            RunUntilKey(pins, on: pins.A, off: pins.B);

            Console.Write("Which way did it turn?  C = clockwise  W = counter-clockwise  R = run again  Esc = abort: ");
            char c = char.ToUpper(ReadChar(ch => ch == EscKey || "CWR".Contains(char.ToUpper(ch))));
            Console.WriteLine(c == EscKey ? "[Esc]" : c.ToString());
            if (c == EscKey) return null;
            if (c == 'C') return true;
            if (c == 'W') return false;
        }
    }

    // Runs the other way so the operator can confirm it really reverses.
    bool ConfirmOpposite((Pin A, Pin B) pins, bool expectCw)
    {
        string expected = expectCw ? "clockwise" : "counter-clockwise";
        while (true)
        {
            Console.Write($"Now the opposite way — it should turn {expected}. Press any key to start: ");
            ReadKey();
            Console.WriteLine();
            RunUntilKey(pins, on: pins.B, off: pins.A);

            Console.Write($"Did it turn {expected}?  Y = yes  N = no  R = run again: ");
            char c = char.ToUpper(ReadChar(ch => "YNR".Contains(char.ToUpper(ch))));
            Console.WriteLine(c);
            if (c != 'R') return c == 'Y';
        }
    }

    void RunUntilKey((Pin A, Pin B) pins, Pin on, Pin off)
    {
        if (!Drive(on, off)) { Console.WriteLine("  Failed to start — no response."); return; }
        Console.Write($"  Running ({on} high)... press any key to stop.");
        var deadline = DateTime.UtcNow.AddMilliseconds(MaxRunMs);
        while (!Console.KeyAvailable && DateTime.UtcNow < deadline) Thread.Sleep(20);
        bool timedOut = !Console.KeyAvailable;
        if (!timedOut) Console.ReadKey(intercept: true);
        Stop(pins);
        Console.WriteLine(timedOut ? $" auto-stopped after {MaxRunMs / 1000}s." : " stopped.");
    }

    // Drops `off` before raising `on` so both are never high together (the
    // pins may be on different chips, so this takes two writes).
    internal bool Drive(Pin on, Pin off) => io.Write((off, false)) && io.Write((on, true));

    // Both pins low = stopped.
    internal bool Stop((Pin A, Pin B) pins) => io.Write((pins.A, false), (pins.B, false));
}
