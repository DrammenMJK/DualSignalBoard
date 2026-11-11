namespace DrammenMJKConfig.Tests;

// A known two-board state for tests that depend on BoardConfig (directly, or
// through SystemConfigJson's use of BoardConfig.AllSwitchSlots()). Test
// address mode: Hoyre's chip is vaddr 0x20, Venstre's 0x21. Slots: 1, 3,
// 5/6, 7 (Hoyre) = 0-3; 101, 2, 4 (Venstre) = 4-6. Board index 0 = Hoyre,
// 1 = Venstre.
static class TestBoardsFixture
{
    public static void Apply()
    {
        var file = new BoardsFile
        {
            AddressMode = "test",
            Svb = new SvbDeclaration { Name = "Fossli", Number = 1 },
            Boards =
            [
                new BoardDeclaration
                {
                    Name = "Fossli Motors Hoyre",
                    Bus = 2,
                    Chips = ["0x20"],
                    Switches = ["1", "3", "5/6", "7"],
                    Motors = ["B0", "B1", "B2", "B3"],
                    Dreieskive = ["B4", "B5"],
                    StatusLed = "B7",
                },
                new BoardDeclaration
                {
                    Name = "Fossli Motors Venstre",
                    Bus = 2,
                    Chips = ["0x21"],
                    Switches = ["101", "2", "4"],
                    Motors = ["B0", "B1", "B2"],
                    StatusLed = "B7",
                },
            ],
        };

        BoardConfig.ApplyBoardsFile(file);
    }
}
