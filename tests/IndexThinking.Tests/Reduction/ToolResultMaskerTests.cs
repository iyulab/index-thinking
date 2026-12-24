using AwesomeAssertions;
using IndexThinking.Reduction;
using Microsoft.Extensions.AI;
using Xunit;

namespace IndexThinking.Tests.Reduction;

/// <summary>
/// <see cref="ToolResultMasker"/> masks old tool results (outside the newest user turns, or past a token budget) with a
/// placeholder naming the call; with a retention it names the id to read the original back by. Over the budget, the
/// reducer masks before it drops anything.
/// </summary>
public class ToolResultMaskerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string Page = string.Join(' ', Enumerable.Repeat("the quick brown fox jumps over the lazy dog", 40));

    /// <summary><paramref name="turns"/> user turns, each with one tool round returning a page.</summary>
    private static List<ChatMessage> Turns(int turns)
    {
        var messages = new List<ChatMessage>();
        for (var t = 1; t <= turns; t++)
        {
            messages.Add(new ChatMessage(ChatRole.User, $"question {t}"));
            messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"c{t}", "send_report",
                new Dictionary<string, object?> { ["section"] = t })]));
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"c{t}", $"section {t}: {Page}")]));
            messages.Add(new ChatMessage(ChatRole.Assistant, $"answer {t}"));
        }

        return messages;
    }

    private static string ResultOf(IReadOnlyList<ChatMessage> messages, string callId) =>
        messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == callId).Result!.ToString()!;

    [Fact]
    public void ResultsOutsideTheNewestTurns_AreMasked_NamingTheCall()
    {
        var masked = new ToolResultMasker(protectedTurns: 3).Mask(Turns(5));

        ResultOf(masked, "c1").Should().StartWith("[Masked: send_report {\"section\":1} result,")
            .And.Contain("call send_report again with the same arguments");
        ResultOf(masked, "c2").Should().StartWith("[Masked:");
        ResultOf(masked, "c3").Should().StartWith("section 3:");
        ResultOf(masked, "c5").Should().StartWith("section 5:");
    }

    [Fact]
    public void WithARetention_ThePlaceholderNamesTheIdAndTheOriginalIsKept()
    {
        var retention = new Retention();

        var masked = new ToolResultMasker(protectedTurns: 3).Mask(Turns(5), retention);

        ResultOf(masked, "c1").Should().Contain("call retrieve_tool_result with id \"c1\" to read it again (do not repeat the call)");
        retention.Kept["c1"].Should().Be($"section 1: {Page}");
    }

    [Fact]
    public void ATokenBudget_MasksInsideOneTurn_ButNeverTheNewestRound()
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Read everything.") };
        for (var r = 1; r <= 4; r++)
        {
            messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"r{r}", "read")]));
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"r{r}", $"part {r}: {Page}")]));
        }

        var masked = new ToolResultMasker(protectedTurns: 3, protectedTokens: 1).Mask(messages);

        ResultOf(masked, "r1").Should().StartWith("[Masked:");
        ResultOf(masked, "r3").Should().StartWith("[Masked:");
        ResultOf(masked, "r4").Should().StartWith("part 4:");
    }

    [Fact]
    public void NothingToMask_ReturnsTheSameList()
    {
        var messages = Turns(2);

        new ToolResultMasker(protectedTurns: 3).Mask(messages).Should().BeSameAs(messages);
    }

    [Fact]
    public async Task OverTheBudget_TheReducerMasksBeforeItDrops()
    {
        var messages = Turns(6);
        var budget = new IndexThinking.Tokenization.ApproximateTokenCounter();
        var masked = new ToolResultMasker().Mask(messages);
        var maskedTokens = masked.Sum(m => budget.Count(m));

        var reduced = (await new ContextBudgetChatReducer(new ContextBudgetOptions { MaxInputTokens = maskedTokens + 10 })
            .ReduceAsync(messages, Ct)).ToList();

        reduced.Should().HaveCount(messages.Count, "masking alone fits the budget, so nothing is dropped");
        ResultOf(reduced, "c1").Should().StartWith("[Masked:");
        reduced.Should().NotContain(m => m.Text.Contains("earlier messages omitted"));
    }

    /// <summary>One user message, then <paramref name="rounds"/> rounds that each return <paramref name="text"/> and an image.</summary>
    private static List<ChatMessage> ImageRounds(int rounds, string text)
    {
        var messages = new List<ChatMessage> { new(ChatRole.User, "Look at every page.") };
        for (var r = 1; r <= rounds; r++)
        {
            messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent($"i{r}", "read_file",
                new Dictionary<string, object?> { ["path"] = $"page{r}.png" })]));
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent($"i{r}",
                new List<AIContent> { new TextContent(text), new DataContent(new byte[64], "image/png") })]));
        }

        return messages;
    }

    private static object? RawResult(IReadOnlyList<ChatMessage> messages, string callId) =>
        messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Single(r => r.CallId == callId).Result;

    [Fact]
    public void ImagesCountAgainstTheTokenBudget_AndOldOnesBecomeText()
    {
        var retention = new Retention();

        var masked = new ToolResultMasker(protectedTokens: 3_500).Mask(ImageRounds(10, "page"), retention);

        for (var r = 1; r <= 7; r++)
        {
            RawResult(masked, $"i{r}").Should().BeOfType<string>()
                .Which.Should().StartWith($"[Masked: read_file {{\"path\":\"page{r}.png\"}} result, 1 image, ")
                .And.Contain("call read_file again with the same arguments");
        }

        for (var r = 8; r <= 10; r++)
        {
            RawResult(masked, $"i{r}").Should().BeAssignableTo<IEnumerable<AIContent>>("three images of 1,000 tokens fit 3,500");
        }

        retention.Kept.Should().BeEmpty("a kept text cannot bring an image back");
    }

    [Fact]
    public void LongTextBesideAnImage_IsKept_AndThePlaceholderSaysHowToSeeTheImage()
    {
        var retention = new Retention();

        var masked = new ToolResultMasker(protectedTokens: 1_000).Mask(ImageRounds(3, Page), retention);

        RawResult(masked, "i1").Should().BeOfType<string>().Which.Should()
            .Contain("with id \"i1\" to read its text again, or repeat the call to see the image again");
        retention.Kept["i1"].Should().StartWith(Page);
    }

    [Fact]
    public void AnImageOutsideTheNewestTurns_IsMasked_AndWaitsForTheClearThresholdByItsImageTokens()
    {
        var messages = ImageRounds(1, "page");
        messages.Add(new ChatMessage(ChatRole.User, "next"));

        RawResult(new ToolResultMasker(protectedTurns: 1, minimumClearTokens: 900).Mask(messages), "i1").Should().BeOfType<string>();
        new ToolResultMasker(protectedTurns: 1, minimumClearTokens: 1_500).Mask(messages).Should().BeSameAs(messages);
    }

    private sealed class Retention : IToolResultRetention
    {
        public Dictionary<string, string> Kept { get; } = [];

        public string ToolName => "retrieve_tool_result";

        public string Retain(FunctionResultContent result, string text)
        {
            Kept[result.CallId] = text;
            return result.CallId;
        }
    }
}
