using System.Collections;
using System.Reflection;
using Laraue.Apps.Boards.McpHost.Tools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Laraue.Apps.Boards.IntegrationTests;

public class McpToolResultTests
{
    public static TheoryData<string> ToolMethods => new(GetToolMethods().Select(x => x.Name));

    [Theory]
    [MemberData(nameof(ToolMethods))]
    public void Tool_ShouldReturnNamedObjectWithoutContentField(string methodName)
    {
        var returnType = GetToolMethods().Single(x => x.Name == methodName).ReturnType;

        Assert.True(returnType.IsGenericType, "The tool returns nothing.");
        var result = returnType.GetGenericArguments().Single();

        // get_attachment builds its content blocks itself.
        if (result == typeof(CallToolResult))
            return;

        Assert.True(result.IsClass && result != typeof(string), $"{result.Name} isn't an object.");
        Assert.False(typeof(IEnumerable).IsAssignableFrom(result), "A top-level array can't be extended.");
        Assert.Null(result.GetProperty("Content"));
    }

    private static IEnumerable<MethodInfo> GetToolMethods() => typeof(IssueTools)
        .GetMethods()
        .Where(x => x.GetCustomAttribute<McpServerToolAttribute>() is not null);
}
