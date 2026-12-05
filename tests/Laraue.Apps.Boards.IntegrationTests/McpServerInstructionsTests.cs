using Laraue.Apps.Boards.McpHost;

namespace Laraue.Apps.Boards.IntegrationTests;

public class McpServerInstructionsTests
{
    [Fact]
    public void Text_ShouldFitWhatClientsKeep()
    {
        Assert.True(
            McpServerInstructions.Text.Length <= McpServerInstructions.MaxLength,
            $"Server instructions are {McpServerInstructions.Text.Length} characters, over {McpServerInstructions.MaxLength}.");
    }
}
