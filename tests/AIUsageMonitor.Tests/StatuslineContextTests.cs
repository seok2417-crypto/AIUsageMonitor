using AIUsageMonitor.Services;

namespace AIUsageMonitor.Tests;

public class StatuslineContextTests
{
    const string Base = "{\"model\":{\"display_name\":\"Opus 5.5\"},\"context_window\":";

    [Theory]
    [InlineData("{\"used_percentage\":42.4}", "ctx 42%")]
    [InlineData("{\"used_percentage\":42.5}", "ctx 43%")]
    [InlineData("{\"used_percentage\":0}", "ctx 0%")]
    [InlineData("{\"used_percentage\":100}", "ctx 100%")]
    [InlineData("{\"used_percentage\":null}", "ctx --")]
    [InlineData("{}", "ctx --")]
    [InlineData("null", "ctx --")]
    [InlineData("{\"used_percentage\":\"42\"}", "ctx --")]
    public void Context_text_rounds_value_and_falls_back(string contextWindow, string expected) =>
        Assert.Equal(expected, StatuslineBridge.ContextText(Base + contextWindow + "}"));

    [Fact]
    public void Context_text_is_dashes_when_field_missing_or_input_invalid()
    {
        Assert.Equal("ctx --", StatuslineBridge.ContextText("{\"model\":{\"display_name\":\"x\"}}"));
        Assert.Equal("ctx --", StatuslineBridge.ContextText(""));
        Assert.Equal("ctx --", StatuslineBridge.ContextText("not json"));
        Assert.Equal("ctx --", StatuslineBridge.ContextText("[1,2]"));
    }

    [Fact]
    public void Append_adds_to_single_line()
    {
        var input = Base + "{\"used_percentage\":42.4}}";
        Assert.Equal("5시간 10% | ctx 42%", StatuslineBridge.AppendContext("5시간 10%", input));
    }

    [Fact]
    public void Append_uses_dashes_for_null_and_missing()
    {
        Assert.Equal("a | ctx --", StatuslineBridge.AppendContext("a", Base + "{\"used_percentage\":null}}"));
        Assert.Equal("a | ctx --", StatuslineBridge.AppendContext("a", "{}"));
    }

    [Fact]
    public void Append_without_existing_output_has_no_leading_separator() =>
        Assert.Equal("ctx 7%", StatuslineBridge.AppendContext("", Base + "{\"used_percentage\":7}}"));

    [Fact]
    public void Append_targets_first_line_and_keeps_the_rest()
    {
        var input = Base + "{\"used_percentage\":42}}";
        Assert.Equal("l1 | ctx 42%\nl2\nl3", StatuslineBridge.AppendContext("l1\nl2\nl3", input));
        Assert.Equal("l1 | ctx 42%\r\nl2\r\n", StatuslineBridge.AppendContext("l1\r\nl2\r\n", input));
        Assert.Equal("l1 | ctx 42%\n", StatuslineBridge.AppendContext("l1\n", input));
    }
}
