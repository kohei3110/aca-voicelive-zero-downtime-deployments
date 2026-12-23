using Xunit;

namespace Zdd.E2E;

/// <summary>
/// 実際の Voice Live を使う E2E。FE（window.__zdd）を Chrome で操作し、各パターンで会話できることと、
/// 実行中のセッションが移行（make-before-break）後も会話を続けられることを確認する。
/// </summary>
[Collection("browser")]
public sealed class PatternTests(BrowserFixture fx)
{
    const string AskColor = "好きな色を1つだけ、一言で答えてください。";
    const string AskAgain = "さっき答えた色は何でしたか。色の名前だけ答えてください。";

    [Theory]
    [InlineData("p1")]
    [InlineData("p2")]
    public async Task WebSocketPattern_continues_the_conversation_after_forced_migration(string pattern)
    {
        await using var page = await ZddPage.OpenAsync(fx);
        Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, mic: false), await page.DiagnosticsAsync());

        Assert.True(await page.SendTextAsync(AskColor));
        var first = await page.WaitAssistantTranscriptAsync(1);
        var conversationId = (await page.StateAsync()).GetProperty("conversationId").GetString();

        // P1 は BE、P2 は BFF がセッションを持つ。レプリカが複数でも効くよう、台帳の行を migrating にして促す。
        await fx.Admin.PostAsync(pattern == "p1" ? "/admin/registry/migrate?app=be&pattern=p1" : "/admin/registry/migrate?app=bff&pattern=p2");

        await page.WaitStateAsync("s.migrations >= 1 && !s.migrationInProgress && s.status === 'connected'", "migration to finish", 60);
        var state = await page.StateAsync();
        Assert.Equal(conversationId, state.GetProperty("conversationId").GetString());
        Assert.Equal(2, state.GetProperty("generation").GetInt32());
        Assert.Equal(0, state.GetProperty("reconnects").GetInt32());

        Assert.True(await page.SendTextAsync(AskAgain));
        var second = await page.WaitAssistantTranscriptAsync(2);
        Assert.False(string.IsNullOrWhiteSpace(second));
        // 新しいセッションには履歴が注入されている。2 回目の答えの内容までは保証しないため、注入した件数で確認する。
        Assert.True((await page.StateAsync()).GetProperty("restoredItems").GetInt32() >= 2, $"first answer: {first}\n{await page.DiagnosticsAsync()}");
    }

    [Theory]
    [InlineData("p3a")]
    [InlineData("p3b")]
    [InlineData("p4")]
    public async Task WebRtcPattern_answers_spoken_question_over_fake_microphone(string pattern)
    {
        await using var page = await ZddPage.OpenAsync(fx);
        Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, mic: true), await page.DiagnosticsAsync());

        var answer = await page.WaitAssistantTranscriptAsync(1, 60);
        Assert.False(string.IsNullOrWhiteSpace(answer));
        await page.WaitStateAsync("s.audioBytesReceived > 2000", "audio bytes over RTP", 30);
        await page.WaitStateAsync("window.__zdd.transcripts.some(t => t.role === 'user')", "user transcript from the fake microphone", 30);

        if (pattern is "p3b" or "p4")
        {
            // 関数呼び出しは制御用 WebSocket を持つ BE が処理する。複数レプリカの管理 API ではなく、応答に稼働中リビジョンが含まれることを確認する。
            await page.WaitStateAsync(
                "window.__zdd.transcripts.some(t => t.role === 'assistant' && t.text.includes(window.__zdd.state.revision))",
                "server info tool result", 60);
        }
    }

    [Theory]
    [InlineData("p3a")]
    [InlineData("p3b")]
    [InlineData("p4")]
    public async Task WebRtcPattern_migrates_to_a_new_call_and_keeps_answering(string pattern)
    {
        await using var page = await ZddPage.OpenAsync(fx);
        Assert.True(await page.StartAsync(pattern, fx.Settings.DemoToken, mic: true), await page.DiagnosticsAsync());
        await page.WaitAssistantTranscriptAsync(1, 60);
        var firstCallId = (await page.StateAsync()).GetProperty("callId").GetString();

        // P3 は台帳の行を migrating にすると、次の heartbeat の応答でクライアントに移行が伝わる。
        await fx.Admin.PostAsync($"/admin/registry/migrate?app=be&pattern={pattern}");
        await page.WaitStateAsync("s.migrations >= 1 && !s.migrationInProgress && s.status === 'connected'", "WebRTC call migration", 90);

        var state = await page.StateAsync();
        Assert.NotEqual(firstCallId, state.GetProperty("callId").GetString());
        Assert.Equal(0, state.GetProperty("reconnects").GetInt32());
        Assert.True(state.GetProperty("restoredItems").GetInt32() >= 2, await page.DiagnosticsAsync());

        // 偽マイクは同じ質問を繰り返すので、移行後の通話でも応答が返ることを確認する。
        await page.WaitAssistantTranscriptAsync(2, 90);
        await page.WaitStateAsync("s.audioBytesReceived > 2000", "audio bytes over RTP", 30);
    }
}
