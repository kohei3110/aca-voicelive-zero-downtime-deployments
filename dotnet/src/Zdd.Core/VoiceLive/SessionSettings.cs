using Zdd.Core.Tools;

namespace Zdd.Core.VoiceLive;

public static class SessionSettings
{
    /// <summary>WebSocket 用の session.update ペイロード（PCM16 24 kHz 入出力）。</summary>
    public static object ForWebSocket(ZddConfig cfg) => new
    {
        type = "session.update",
        session = new
        {
            modalities = new[] { "text", "audio" },
            instructions = cfg.Instructions,
            voice = new { name = cfg.VoiceName, type = "azure-standard" },
            input_audio_format = "pcm16",
            output_audio_format = "pcm16",
            input_audio_transcription = new { model = "azure-speech", language = cfg.VoiceLanguage },
            turn_detection = TurnDetection(),
            tools = ToolCatalog.ForSession(),
            tool_choice = "auto",
        },
    };

    /// <summary>WebRTC の SDP 交換に添える session オブジェクト。音声形式は RTP 側で決まるので指定しない。</summary>
    public static object ForWebRtc(ZddConfig cfg, bool withTools = true, IReadOnlyList<ConversationItem>? history = null) => new
    {
        modalities = new[] { "text", "audio" },
        instructions = WithHistory(cfg.Instructions, history),
        voice = new { name = cfg.VoiceName, type = "azure-standard" },
        input_audio_transcription = new { model = "azure-speech", language = cfg.VoiceLanguage },
        turn_detection = TurnDetection(),
        tools = withTools ? ToolCatalog.ForSession() : Array.Empty<object>(),
        tool_choice = "auto",
    };

    /// <summary>
    /// WebRTC のデータチャネルはクライアントからのイベントを受け付けないため、制御用 WebSocket を持たない通話（P3a）は
    /// 会話履歴をイベントで注入できない。代わりに instructions へ履歴を書き込む。
    /// </summary>
    public static string WithHistory(string instructions, IReadOnlyList<ConversationItem>? history)
    {
        if (history is not { Count: > 0 }) return instructions;
        var lines = history.Select(i => $"{(i.Role == "assistant" ? "アシスタント" : "ユーザー")}: {i.Text}");
        return $"{instructions}\n\n以下は、この通話の前に行った同じ会話の記録です。内容を踏まえて会話を続けてください。\n{string.Join("\n", lines)}";
    }

    static object TurnDetection() => new
    {
        type = "azure_semantic_vad",
        threshold = 0.5,
        prefix_padding_ms = 300,
        silence_duration_ms = 500,
        create_response = true,
        interrupt_response = true,
    };

    public static object HistoryItem(string role, string text) => role == "assistant"
        ? new { type = "conversation.item.create", item = new { type = "message", role = "assistant", content = new[] { new { type = "text", text } } } }
        : new { type = "conversation.item.create", item = new { type = "message", role = "user", content = new[] { new { type = "input_text", text } } } };

    public static object FunctionCallOutput(string callId, string output) => new
    {
        type = "conversation.item.create",
        item = new { type = "function_call_output", call_id = callId, output },
    };

    public static object ResponseCreate() => new { type = "response.create" };
}
