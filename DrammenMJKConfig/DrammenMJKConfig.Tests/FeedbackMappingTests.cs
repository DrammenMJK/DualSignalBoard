namespace DrammenMJKConfig.Tests;

// Motor scan's mapping from the two moves to polarity + feedback pins:
// `reached` closed on the first move, `other` on the way back.
public class FeedbackMappingTests
{
    static readonly Pin A5 = new(0x32, 5), B2 = new(0x40, 10);

    [TestCase(true, true, 1, TestName = "Fired high, ended at Rett")]
    [TestCase(false, true, 0, TestName = "Fired low, ended at Rett")]
    [TestCase(true, false, 0, TestName = "Fired high, ended at Avvik")]
    [TestCase(false, false, 1, TestName = "Fired low, ended at Avvik")]
    public void FeedbackMapping_PolarityIsTheMotorLevelForRett(bool fireState, bool atRett, int polarity)
    {
        var m = ConfigSession.FeedbackMapping(fireState, atRett, reached: A5, other: B2);

        Assert.That(m, Is.EqualTo(atRett ? (polarity, (Pin?)A5, (Pin?)B2) : (polarity, (Pin?)B2, (Pin?)A5)));
    }

    // A switch stuck in one direction: only the contact reached is known.
    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public void FeedbackMapping_NoOtherContact_LeavesItUnset(bool atRett, int polarity)
    {
        var m = ConfigSession.FeedbackMapping(fireState: true, atRett, reached: A5, other: null);

        Assert.That(m, Is.EqualTo(atRett ? (polarity, (Pin?)A5, (Pin?)null) : (polarity, (Pin?)null, (Pin?)A5)));
    }
}
