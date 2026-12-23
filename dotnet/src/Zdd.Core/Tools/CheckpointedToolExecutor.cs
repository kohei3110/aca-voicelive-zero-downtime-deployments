using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zdd.Core.Storage;

namespace Zdd.Core.Tools;

public sealed record ToolExecutionResult(string Output, bool OutcomeKnown);

internal static class CheckpointedToolExecutor
{
    public static async Task<ToolExecutionResult> ExecuteAsync(
        string conversationId, string callId, string name, string args, IToolInvoker tools,
        IToolOperationCheckpointStore checkpoints, IConversationStore conversations, CancellationToken ct)
    {
        var (checkpoint, created) = await checkpoints.BeginAsync(
            new(conversationId, callId, name, args, "running", null, DateTimeOffset.UtcNow), ct);
        if (checkpoint.State == "completed")
        {
            await RecordResultAsync(checkpoint, conversations, ct);
            return new(checkpoint.Output!, true);
        }
        if (!created) return new(JsonSerializer.Serialize(new { error = "tool_outcome_unknown" }), false);

        string output;
        try { output = await tools.InvokeAsync(name, args, ct); }
        catch
        {
            // The durable running record also remains recoverable if this update fails.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await checkpoints.MarkUnknownAsync(conversationId, callId, cleanup.Token);
            throw;
        }
        await checkpoints.CompleteAsync(conversationId, callId, output, ct);
        await RecordResultAsync(checkpoint with { State = "completed", Output = output }, conversations, ct);
        return new(output, true);
    }

    public static async Task RecordResultAsync(ToolOperationCheckpoint checkpoint, IConversationStore conversations, CancellationToken ct)
    {
        if (checkpoint.Output is null) throw new InvalidOperationException("Completed tool checkpoint has no output.");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(checkpoint.CallId)));
        await conversations.AppendOnceAsync(checkpoint.ConversationId, $"tool-result-{digest}", "assistant",
            $"[保存済みツール結果: {checkpoint.ToolName}] {checkpoint.Output}", ct);
    }
}
