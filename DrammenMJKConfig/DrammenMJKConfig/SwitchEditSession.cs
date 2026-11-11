namespace DrammenMJKConfig;

// Post-scan corrections for human error: the operator judged R/A wrong, or
// misidentified which physical switch moved and gave it the wrong label.
// These edit EEPROM (source of truth) and SystemConfig.json (its mirror)
// directly, no motor movement involved. The mirror is only updated once the
// board has accepted the change.
sealed class SwitchEditSession(SystemConfigStore store, SwitchTable switchTable)
{
    public void Run()
    {
        Console.WriteLine();
        Console.WriteLine("--- Edit switch config (fix labeling/polarity mistakes) ---");
        switchTable.Print();

        new Menu(
            [
                ('T', "Show table",                                            switchTable.Print),
                ('P', "Swap Rett/Avvik for one switch (fixes a misjudged R/A)", SwapPolarity),
                ('S', "Swap two switches (fixes a mislabeled switch)",         SwapLabels),
            ],
            quitOption: ('Q', "Back")
        ).Run();

        Console.WriteLine();
    }

    static bool TryPromptLabel(string prompt, out string label, out int slot)
    {
        Console.Write($"{prompt}: ");
        string? input = Console.ReadLine()?.Trim();
        if (!string.IsNullOrEmpty(input) && BoardConfig.TryFindSlotByLabel(input, out slot)) { label = input; return true; }
        Console.WriteLine("  Unknown label.");
        label = "";
        slot = -1;
        return false;
    }

    void SwapPolarity()
    {
        Console.WriteLine();
        if (!TryPromptLabel("Label", out string label, out int slot)) return;
        if (store.Download() is not { } onBoard) return;
        if (onBoard.Switches.GetValueOrDefault(label) is not { IsConfigured: true } e) { Console.WriteLine("  Not configured yet."); return; }

        var swapped = new SwitchEntry { Motor = e.Motor, Polarity = e.Polarity == 0 ? 1 : 0, Rett = e.Avvik, Avvik = e.Rett };
        if (!store.Store([SystemConfigJson.SwitchLine(slot, swapped)], file => file.Switches[label] = swapped)) return;

        Console.WriteLine($"  {label}: polarity {e.Polarity} -> {swapped.Polarity}, Rett/Avvik {e.Rett}/{e.Avvik} -> {swapped.Rett}/{swapped.Avvik}.");
        switchTable.Print();
    }

    void SwapLabels()
    {
        Console.WriteLine();
        if (!TryPromptLabel("First label", out string labelA, out int slotA)) return;
        if (!TryPromptLabel("Second label", out string labelB, out int slotB)) return;
        if (labelA == labelB) { Console.WriteLine("  Same label twice -- nothing to do."); return; }
        if (store.Download() is not { } onBoard) return;

        var a = onBoard.Switches.GetValueOrDefault(labelA) ?? new SwitchEntry();
        var b = onBoard.Switches.GetValueOrDefault(labelB) ?? new SwitchEntry();
        bool ok = store.Store([SystemConfigJson.SwitchLine(slotA, b), SystemConfigJson.SwitchLine(slotB, a)], file =>
        {
            Put(file, labelA, b);
            Put(file, labelB, a);
        });
        if (!ok) return;

        Console.WriteLine($"  Swapped {labelA} <-> {labelB}.");
        switchTable.Print();
    }

    static void Put(SystemConfigFile file, string label, SwitchEntry entry)
    {
        if (entry.IsConfigured) file.Switches[label] = entry;
        else file.Switches.Remove(label);
    }
}
