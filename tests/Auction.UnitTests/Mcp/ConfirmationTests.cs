using Auction.Mcp;

namespace Auction.UnitTests.Mcp;

/// <summary>What the operator is asked before a write (ADR-0006): the action, its target and the reason the model gave.</summary>
public sealed class ConfirmationTests
{
    [Fact]
    public void Prompt_names_the_action_target_and_reason()
    {
        var prompt = Confirmation.Prompt("Suspend auction", "0193b0d4-6f1e-7a2c-9a51-3c2d8e4f5a6b", "duplicate listing");

        Assert.Equal("Suspend auction 0193b0d4-6f1e-7a2c-9a51-3c2d8e4f5a6b? Reason: duplicate listing", prompt);
    }

    [Fact]
    public void Prompt_without_reason_has_no_reason_clause()
    {
        Assert.Equal("Reset the demo?", Confirmation.Prompt("Reset", "the demo", null));
    }
}
