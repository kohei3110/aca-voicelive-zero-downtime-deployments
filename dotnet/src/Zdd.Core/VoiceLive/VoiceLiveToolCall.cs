using System.Text.Json;

namespace Zdd.Core.VoiceLive;

internal sealed record VoiceLiveToolCall(string CallId, string Name, string Arguments)
{
    public static VoiceLiveToolCall? Parse(JsonElement e)
    {
        var type = VoiceLiveJson.Type(e);
        if (type == "response.output_item.done")
        {
            if (!e.TryGetProperty("item", out e) || VoiceLiveJson.Str(e, "type") != "function_call") return null;
        }
        else if (type != "response.function_call_arguments.done") return null;
        return new(
            VoiceLiveJson.Str(e, "call_id") ?? throw new InvalidOperationException("Tool call ID is missing."),
            VoiceLiveJson.Str(e, "name") ?? throw new InvalidOperationException("Tool name is missing."),
            VoiceLiveJson.Str(e, "arguments") ?? "{}");
    }
}
