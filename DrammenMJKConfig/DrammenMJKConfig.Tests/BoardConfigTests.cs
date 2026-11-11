namespace DrammenMJKConfig.Tests;

public class BoardConfigTests
{
    [SetUp]
    public void Setup() => TestBoardsFixture.Apply();

    static BoardsFile OneBoard(BoardDeclaration board, string addressMode = "test") =>
        new() { AddressMode = addressMode, Svb = new SvbDeclaration { Name = "Fossli", Number = 1 }, Boards = [board] };

    [Test]
    public void AllSwitchSlots_AssignsSlotsInDeclarationOrder()
    {
        var slots = BoardConfig.AllSwitchSlots().ToList();

        Assert.That(slots.Select(s => s.Switch.Label), Is.EqualTo(new[] { "1", "3", "5/6", "7", "101", "2", "4" }));
        Assert.That(slots.Select(s => s.Slot), Is.EqualTo(new[] { 0, 1, 2, 3, 4, 5, 6 }));
    }

    [Test]
    public void AllSwitchSlots_MotorsAreTheDeclaredPinsOnEachBoardsOwnChip()
    {
        var motors = BoardConfig.AllSwitchSlots().Select(s => s.Switch.Motor.ToString()).ToList();

        Assert.That(motors, Is.EqualTo(new[] { "0x20:B0", "0x20:B1", "0x20:B2", "0x20:B3", "0x21:B0", "0x21:B1", "0x21:B2" }));
    }

    [TestCase("1", 0)]
    [TestCase("7", 3)]
    [TestCase("101", 4)]
    [TestCase("4", 6)]
    public void TryFindSlotByLabel_KnownLabel_ReturnsExpectedSlot(string label, int expectedSlot)
    {
        Assert.That(BoardConfig.TryFindSlotByLabel(label, out int slot), Is.True);
        Assert.That(slot, Is.EqualTo(expectedSlot));
    }

    [Test]
    public void TryFindSlotByLabel_UnknownLabel_ReturnsFalse()
    {
        Assert.That(BoardConfig.TryFindSlotByLabel("does-not-exist", out int slot), Is.False);
        Assert.That(slot, Is.EqualTo(-1));
    }

    [Test]
    public void Boards_KeepDeclarationOrderAsTheirIndex()
    {
        Assert.That(BoardConfig.Boards.Select(b => (b.Name, b.Index)),
            Is.EqualTo(new[] { ("Fossli Motors Hoyre", 0), ("Fossli Motors Venstre", 1) }));
    }

    [Test]
    public void Hoyre_DeclaresDreieskiveAndStatusLedAsPins()
    {
        var hoyre = BoardConfig.Boards[0];

        Assert.That(hoyre.Dreieskive, Is.EqualTo((new Pin(0x20, 12), new Pin(0x20, 13))));
        Assert.That(hoyre.StatusLed, Is.EqualTo(new Pin(0x20, 15)));
        Assert.That(BoardConfig.Boards[1].Dreieskive, Is.Null);
    }

    [Test]
    public void ProdAddressMode_UsesDeclaredBus()
    {
        BoardConfig.ApplyBoardsFile(OneBoard(new BoardDeclaration { Name = "X", Bus = 2, Chips = ["0x20"], StatusLed = "A1" }, "prod"));

        Assert.That(BoardConfig.Boards[0].VAddrs, Is.EqualTo(new byte[] { 0x40 }));
        Assert.That(BoardConfig.Boards[0].StatusLed, Is.EqualTo(new Pin(0x40, 1)));
    }

    [Test]
    public void TwoPinMotorOnPortA_ResolvesBothPins()
    {
        BoardConfig.ApplyBoardsFile(OneBoard(new BoardDeclaration
        {
            Name = "Vallekilen Motors", Bus = 1, Chips = ["0x22"], Switches = ["V1/4"], Motors = ["A0+A1"],
        }, "prod"));

        var motor = BoardConfig.Boards[0].Switches[0].Motor!.Value;
        Assert.That((motor.Pin1, motor.Pin2), Is.EqualTo((new Pin(0x32, 0), (Pin?)new Pin(0x32, 1))));
    }

    [Test]
    public void PinOnTheBoardsSecondChip_UsesThatChipsVAddr()
    {
        BoardConfig.ApplyBoardsFile(OneBoard(new BoardDeclaration
        {
            Name = "Havna Motors", Bus = 1, Chips = ["0x20", "0x21"], Switches = ["H2"], Motors = ["0x21:B3"],
        }, "prod"));

        Assert.That(BoardConfig.Boards[0].Switches[0].Motor!.Value.Pin1, Is.EqualTo(new Pin(0x31, 11)));
    }

    [Test]
    public void SwitchesWithoutMotors_AreListedWithNoMotor()
    {
        BoardConfig.ApplyBoardsFile(OneBoard(new BoardDeclaration { Name = "Sidespor Motors", Chips = ["0x24"], Switches = ["H102"] }));

        Assert.That(BoardConfig.Boards[0].Switches[0].Motor, Is.Null);
        Assert.That(BoardConfig.MotorBoards, Is.Empty);
    }

    [Test]
    public void DeclaredOutputs_CoverEveryDeclaredOutputDevice()
    {
        BoardConfig.ApplyBoardsFile(OneBoard(new BoardDeclaration
        {
            Name = "X", Chips = ["0x22"], Switches = ["V1/4"], Motors = ["A0+A1"], Signal = ["A2", "A3", "A4"], Panel = true,
        }));

        Assert.That(BoardConfig.Boards[0].DeclaredOutputs.Select(p => p.Name), Is.EquivalentTo(new[] { "A0", "A1", "A2", "A3", "A4" }));
        Assert.That(BoardConfig.PanelBoards.Single().Name, Is.EqualTo("X"));
    }

    [Test]
    public void SameLabelOnTwoBoards_IsRejected()
    {
        var file = new BoardsFile
        {
            Boards =
            [
                new BoardDeclaration { Name = "Fossli Motors Hoyre", Chips = ["0x20"], Switches = ["1", "3"] },
                new BoardDeclaration { Name = "Havna Motors", Chips = ["0x20"], Switches = ["1", "2"] },
            ],
        };

        var ex = Assert.Throws<InvalidOperationException>(() => BoardConfig.ApplyBoardsFile(file));
        Assert.That(ex!.Message, Does.Contain("'1' on Fossli Motors Hoyre and Havna Motors"));
    }

    static IEnumerable<TestCaseData> InvalidBoards()
    {
        yield return new TestCaseData(new BoardDeclaration { Name = "X", Chips = ["0x20"], Switches = ["1", "2"], Motors = ["B1"] })
            .SetName("motors shorter than switches");
        yield return new TestCaseData(new BoardDeclaration { Name = "X", Chips = ["0x20"], Signal = ["B0", "B2"] })
            .SetName("signal not 3 pins");
        yield return new TestCaseData(new BoardDeclaration { Name = "X", Chips = ["0x20"], Dreieskive = ["B4"] })
            .SetName("dreieskive not 2 pins");
        yield return new TestCaseData(new BoardDeclaration { Name = "X", Chips = ["0x20"], StatusLed = "C1" })
            .SetName("pin name typo");
        yield return new TestCaseData(new BoardDeclaration { Name = "X", Chips = ["0x20"], StatusLed = "0x27:B1" })
            .SetName("pin on a chip the board doesn't have");
        yield return new TestCaseData(new BoardDeclaration { Name = "X", StatusLed = "B1" })
            .SetName("pin on a board without chips");
        yield return new TestCaseData(new BoardDeclaration { Name = "X", Chips = ["0x20"], Switches = ["1"], Motors = ["A0+A0"] })
            .SetName("two-pin motor using one pin twice");
        yield return new TestCaseData(new BoardDeclaration { Name = "X", Chips = ["0x20"], Switches = ["1"], Motors = ["A0+0x21:A1"] })
            .SetName("two-pin motor across chips");
        yield return new TestCaseData(new BoardDeclaration
            {
                Name = "X", Chips = ["0x20"],
                Unknown = new() { ["category"] = System.Text.Json.JsonDocument.Parse("\"SCB\"").RootElement },
            })
            .SetName("key from the old schema");
    }

    [TestCaseSource(nameof(InvalidBoards))]
    public void InvalidBoard_IsRejectedNamingTheBoard(object board) // object: BoardDeclaration is internal
    {
        var ex = Assert.Throws<InvalidOperationException>(() => BoardConfig.ApplyBoardsFile(OneBoard((BoardDeclaration)board)));
        Assert.That(ex!.Message, Does.Contain("board 'X'"));
    }

    [Test]
    public void Load_TheRepositorysBoardsJson_Loads()
    {
        string path = Path.Combine(ConfigFolder.Find(AppContext.BaseDirectory)!, "boards.json");

        Assert.DoesNotThrow(() => BoardConfig.Load(path));
        Assert.That(BoardConfig.BoardNamed("Vallekilen Motors")!.Switches[0].Motor.ToString(), Is.EqualTo("0x32:A0+A1"));
    }
}
