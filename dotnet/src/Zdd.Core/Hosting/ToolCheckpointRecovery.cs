using System.Security.Cryptography;
using System.Text;
using Zdd.Core.Storage;
using Zdd.Core.Tools;

namespace Zdd.Core.Hosting;

internal static class ToolCheckpointRecovery
{
    const string UncertainMessage = "前回のツール操作は完了したか確認できません。結果を確認してから再実行してください。";

    public static async Task RecordUncertainAsync(
        string conversationId, IConversationStore conversations, IToolOperationCheckpointStore checkpoints, CancellationToken ct)
    {
        foreach (var completed in await checkpoints.GetPendingDeliveryAsync(conversationId, ct))
            await CheckpointedToolExecutor.RecordResultAsync(completed, conversations, ct);
        foreach (var checkpoint in await checkpoints.GetUnresolvedAsync(conversationId, ct))
        {
            // A make-before-break overlap can still have a live executor. Do not
            // overwrite its running state merely because another session resumed.
            await RecordOneAsync(conversationId, checkpoint.CallId, conversations, ct);
        }
    }

    public static Task RecordOneAsync(string conversationId, string callId, IConversationStore conversations, CancellationToken ct)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callId))).ToLowerInvariant();
        return RecordOneCoreAsync(conversationId, digest, conversations, ct);
    }

    static async Task RecordOneCoreAsync(string conversationId, string digest, IConversationStore conversations, CancellationToken ct) =>
        _ = await conversations.AppendOnceAsync(conversationId, $"tool-uncertain-{digest}", "assistant", UncertainMessage, ct);
}
