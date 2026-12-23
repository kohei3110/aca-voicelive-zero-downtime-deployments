namespace Zdd.E2E;

public sealed record CustomerDemoReading(
    string ConversationId, string Status, string Revision, string Replica,
    int Migrations, int Reconnects, long AudioBytesReceived, string LastError,
    int Answers, string LastUser, string LastAssistant, long LastNonSilentAt,
    bool NonConnectedSample, string[] ProbeErrors);

public sealed class CustomerDemoEvidence(string conversationId)
{
    public HashSet<string> Failures { get; } = [];
    public CustomerDemoReading? Latest { get; private set; }
    public CustomerDemoReading? BeforeScale { get; private set; }
    public long? AfterScaleAt { get; private set; }
    public bool Monitoring { get; set; }
    public bool Continued => BeforeScale is { } before && Latest is { } now &&
        AfterScaleAt is { } at && Failures.Count == 0 &&
        now.Status == "connected" && now.Answers > before.Answers &&
        now.AudioBytesReceived > before.AudioBytesReceived && now.LastNonSilentAt >= at;

    public void Observe(CustomerDemoReading reading)
    {
        Latest = reading;
        if (!Monitoring) return;
        if (reading.ConversationId != conversationId) Failures.Add("会話IDが変わりました");
        if (reading.Status != "connected" || reading.NonConnectedSample) Failures.Add("接続状態がconnected以外になりました");
        if (reading.Reconnects != 0) Failures.Add("再接続が発生しました");
        if (reading.LastError.Length > 0) Failures.Add("FEがエラーを報告しました");
        if (reading.ProbeErrors.Length > 0) Failures.Add("音声プローブでエラーが発生しました");
    }

    public void MarkAfterScale(long at)
    {
        BeforeScale = Latest ?? throw new InvalidOperationException("No call reading");
        AfterScaleAt = at;
    }

    public static string? CheckReplicas(IReadOnlyCollection<string> original, IReadOnlyCollection<string> current)
    {
        if (original.Count != 2 || current.Count is < 1 or > 2 || current.Except(original).Any())
            return "当初の2レプリカからの縮退ではありません。新規・置換レプリカを検出したか、0台になりました";
        return null;
    }
}
