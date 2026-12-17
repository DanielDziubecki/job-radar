using JobRadar.Api.Tests.Support;
using JobRadar.Core.Llm;
using Microsoft.Extensions.AI;

namespace JobRadar.Worker.Tests.Llm;

/// <summary>The deterministic fake LLM clients other tests use in place of OpenRouter.</summary>
public sealed class FakeLlmClientsTests
{
    [Fact]
    public async Task TheFakeChatClientAnswersTheSameInputWithTheSameText()
    {
        using var client = new FakeChatClient();

        var first = await client.GetResponseAsync("describe the offer");
        var second = await client.GetResponseAsync("describe the offer");
        var other = await client.GetResponseAsync("something else");

        Assert.False(string.IsNullOrEmpty(first.Text));
        Assert.Equal(first.Text, second.Text);
        Assert.NotEqual(first.Text, other.Text);
    }

    [Fact]
    public async Task TheFakeEmbeddingGeneratorGivesTheSameFixedDimensionVectorForTheSameInput()
    {
        using var generator = new FakeEmbeddingGenerator();

        var first = await generator.GenerateAsync("senior .NET engineer");
        var second = await generator.GenerateAsync("senior .NET engineer");

        Assert.Equal(FakeEmbeddingGenerator.Dimensions, first.Vector.Length);
        Assert.Equal(first.Vector.ToArray(), second.Vector.ToArray());
    }

    [Fact]
    public async Task TheFakeEmbeddingGeneratorGivesADifferentVectorForADifferentInput()
    {
        using var generator = new FakeEmbeddingGenerator();

        var first = await generator.GenerateAsync("senior .NET engineer");
        var other = await generator.GenerateAsync("junior Python developer");

        Assert.Equal(FakeEmbeddingGenerator.Dimensions, other.Vector.Length);
        Assert.NotEqual(first.Vector.ToArray(), other.Vector.ToArray());
    }

    [Fact]
    public async Task TheFakeChatClientRecordsMessagesOptionsAndTheProfileMarker()
    {
        using var client = new FakeChatClient();
        var marked = new ChatOptions { Temperature = 0.1f }.WithProfileData();

        await client.GetResponseAsync("with profile", marked);
        await client.GetResponseAsync("without profile");

        Assert.Collection(
            client.Calls,
            call =>
            {
                Assert.Equal(["with profile"], call.Inputs);
                Assert.Same(marked, call.Options);
                Assert.True(call.ProfileData);
            },
            call =>
            {
                Assert.Equal(["without profile"], call.Inputs);
                Assert.Null(call.Options);
                Assert.False(call.ProfileData);
            });
    }

    [Fact]
    public async Task TheFakeChatClientRecordsTheMessagesWithTheirRolesAndStructuredContent()
    {
        using var client = new FakeChatClient();
        var data = new DataContent(new byte[] { 1, 2, 3 }, "application/octet-stream");
        var call = new FunctionCallContent("call-1", "lookup", new Dictionary<string, object?> { ["id"] = 7 });
        ChatMessage[] sent =
        [
            new(ChatRole.System, "be brief"),
            new(ChatRole.User, [new TextContent("look at this"), data]),
            new(ChatRole.Assistant, [call]),
        ];

        await client.GetResponseAsync(sent);

        var recorded = Assert.Single(client.Calls).Messages;
        Assert.Equal([ChatRole.System, ChatRole.User, ChatRole.Assistant], recorded.Select(m => m.Role));
        Assert.Equal("be brief", recorded[0].Text);
        Assert.Collection(
            recorded[1].Contents,
            c => Assert.Equal("look at this", Assert.IsType<TextContent>(c).Text),
            c => Assert.Same(data, c));
        Assert.Same(call, Assert.Single(recorded[2].Contents));
    }

    [Fact]
    public async Task TheFakeEmbeddingGeneratorRecordsInputsOptionsAndTheProfileMarker()
    {
        using var generator = new FakeEmbeddingGenerator();
        var marked = new EmbeddingGenerationOptions().WithProfileData();

        await generator.GenerateAsync(["a", "b"], marked);
        await generator.GenerateAsync(["c"], new EmbeddingGenerationOptions());

        Assert.Collection(
            generator.Calls,
            call =>
            {
                Assert.Equal(["a", "b"], call.Inputs);
                Assert.Same(marked, call.Options);
                Assert.True(call.ProfileData);
            },
            call =>
            {
                Assert.Equal(["c"], call.Inputs);
                Assert.False(call.ProfileData);
            });
    }

    [Fact]
    public async Task TheScriptedGeneratorRunsABeforeCallHookOnceInsideTheNthCallBeforeItsVectorsAreProduced()
    {
        using var generator = new ScriptedEmbeddingGenerator().On("m", 1f, 0f);
        var seen = new List<int>();
        generator.BeforeCall(2, callNumber =>
        {
            seen.Add(callNumber);
            generator.On("m", 0f, 1f);
            return Task.CompletedTask;
        });

        var first = await generator.GenerateAsync("m");
        var second = await generator.GenerateAsync("m");
        var third = await generator.GenerateAsync("m");

        Assert.Equal([2], seen);
        Assert.Equal([1f, 0f], first.Vector.ToArray());
        Assert.Equal([0f, 1f], second.Vector.ToArray());
        Assert.Equal([0f, 1f], third.Vector.ToArray());
        Assert.Equal(3, generator.Calls.Count);
    }

    [Fact]
    public async Task TheScriptedGeneratorRunsAnEveryCallHookBeforeEachCallWithItsNumber()
    {
        using var generator = new ScriptedEmbeddingGenerator();
        var seen = new List<int>();
        generator.BeforeEveryCall(callNumber =>
        {
            seen.Add(callNumber);
            generator.On("m", callNumber, 0f);
            return Task.CompletedTask;
        });

        var first = await generator.GenerateAsync("m");
        var second = await generator.GenerateAsync("m");

        Assert.Equal([1, 2], seen);
        Assert.Equal([1f, 0f], first.Vector.ToArray());
        Assert.Equal([2f, 0f], second.Vector.ToArray());
    }

    [Fact]
    public async Task TheScriptedGeneratorWithoutAHookGivesScriptedAndOneHotVectorsAndThrowsOnTheChosenCall()
    {
        using var generator = new ScriptedEmbeddingGenerator().On("m", 1f, 0f).ThrowOnCall(2, new InvalidOperationException("boom"));

        var first = await generator.GenerateAsync(["m", "other"]);

        Assert.Equal([1f, 0f], first[0].Vector.ToArray());
        Assert.Equal(ScriptedEmbeddingGenerator.DefaultDimensions, first[1].Vector.Length);
        Assert.Equal(1f, first[1].Vector.Span[0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(["m"]));
        Assert.Equal(2, generator.Calls.Count);
    }

    [Fact]
    public void TheFakesExposeNoHttpClientOrOtherService()
    {
        using var client = new FakeChatClient();
        using var generator = new FakeEmbeddingGenerator();

        Assert.Null(client.GetService(typeof(HttpClient)));
        Assert.Null(generator.GetService(typeof(HttpClient)));
    }
}
