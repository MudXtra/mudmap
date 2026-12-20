using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor.Services;

namespace MudMaps.Shared.Tests;

/// <summary>CopyLink when clipboard calls are slow: overlapping presses and disposal (review 7d25f00).</summary>
public sealed class CopyLinkTests : IAsyncLifetime
{
    private const string Url = "https://mudmap.coderproject.org/skills/mud-component-api/SKILL.md";
    private readonly BunitContext _ctx = new();
    private readonly SlowClipboard _js = new();

    public CopyLinkTests()
    {
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.Services.AddMudServices();
        _ctx.Services.AddSingleton<IJSRuntime>(_js);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ctx.DisposeAsync();

    private IRenderedComponent<CopyLink> Render() =>
        _ctx.Render<CopyLink>(p => p.Add(x => x.Url, Url).Add(x => x.Name, "mud-component-api"));

    private static string Status(IRenderedComponent<CopyLink> cut) => cut.Find(".mm-copy-status").TextContent;

    private static void Press(IRenderedComponent<CopyLink> cut) => cut.Find("button.mm-copy-button").Click();

    [Fact]
    public void A_new_press_clears_copied_while_the_clipboard_is_pending()
    {
        var cut = Render();
        Press(cut);
        _js.Settle(0, refuse: false);
        cut.WaitForAssertion(() => Assert.Equal("Copied.", Status(cut)));
        Press(cut);
        // The click is dispatched to the renderer; wait until the new clipboard call is pending, then check the status.
        cut.WaitForAssertion(() => Assert.Equal(1, _js.Pending));
        Assert.DoesNotContain("Copied.", cut.Markup);
    }

    [Fact]
    public void A_late_success_from_an_earlier_press_does_not_replace_a_later_refusal()
    {
        var cut = Render();
        Press(cut);
        Press(cut);
        Assert.Equal(2, _js.Pending);
        _js.Settle(1, refuse: true);
        cut.WaitForAssertion(() => Assert.Contains("did not allow copying", cut.Find(".mm-copy-status.mm-copy-refused").TextContent));
        _js.Settle(0, refuse: false);
        cut.WaitForAssertion(() => Assert.Contains("did not allow copying", Status(cut)));
        Assert.False(cut.Instance.ResetPending);
        Assert.All(_js.Calls, c => Assert.Equal([Url], c));
    }

    [Fact]
    public void A_late_refusal_from_an_earlier_press_does_not_replace_a_later_success()
    {
        var cut = Render();
        Press(cut);
        Press(cut);
        _js.Settle(1, refuse: false);
        cut.WaitForAssertion(() => Assert.Equal("Copied.", Status(cut)));
        Assert.True(cut.Instance.ResetPending);
        _js.Settle(0, refuse: true);
        cut.WaitForAssertion(() => Assert.Equal("Copied.", Status(cut)));
        Assert.Empty(cut.FindAll(".mm-copy-refused"));
        Assert.True(cut.Instance.ResetPending);
    }

    [Fact]
    public void A_new_press_cancels_the_pending_reset_of_the_one_before()
    {
        var cut = Render();
        Press(cut);
        _js.Settle(0, refuse: false);
        // Wait for the render that follows the reset being armed, not only the field: the field is set while that
        // continuation is still running on the renderer, and a click dispatched then can be observed before it runs.
        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Instance.ResetPending);
            Assert.Equal("Copied.", Status(cut));
        });
        Press(cut);
        cut.WaitForAssertion(() => Assert.False(cut.Instance.ResetPending));
        _js.Settle(1, refuse: true);
        cut.WaitForAssertion(() => Assert.Contains("did not allow copying", Status(cut)));
        Assert.False(cut.Instance.ResetPending);
    }

    [Fact]
    public async Task Disposal_during_the_clipboard_call_starts_no_reset_and_throws_nothing()
    {
        var cut = Render();
        var instance = cut.Instance;
        Press(cut);
        await _ctx.DisposeComponentsAsync();
        _js.Settle(0, refuse: false);
        await Task.Delay(50);
        Assert.False(instance.ResetPending);
    }

    [Fact]
    public async Task Disposal_after_copying_cancels_the_pending_reset()
    {
        var cut = Render();
        var instance = cut.Instance;
        Press(cut);
        _js.Settle(0, refuse: false);
        cut.WaitForAssertion(() => Assert.True(instance.ResetPending));
        await _ctx.DisposeComponentsAsync();
        Assert.False(instance.ResetPending);
    }

    /// <summary>A clipboard whose writeText calls stay pending until the test settles each one, in any order.</summary>
    private sealed class SlowClipboard : IJSRuntime
    {
        private readonly List<TaskCompletionSource<object?>> _calls = [];
        public List<object?[]> Calls { get; } = [];

        public int Pending
        {
            get { lock (_calls) return _calls.Count(c => !c.Task.IsCompleted); }
        }

        public void Settle(int index, bool refuse)
        {
            TaskCompletionSource<object?> call;
            lock (_calls) call = _calls[index];
            if (refuse) call.SetException(new JSException("NotAllowedError"));
            else call.SetResult(null);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier != "navigator.clipboard.writeText") return ValueTask.FromResult(default(TValue)!);
            var call = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_calls) { _calls.Add(call); Calls.Add(args ?? []); }
            return new ValueTask<TValue>(call.Task.ContinueWith(t => t.IsFaulted ? throw t.Exception!.InnerException! : default(TValue)!,
                TaskScheduler.Default));
        }
    }
}
