using Xunit;

namespace Zdd.E2E;

public sealed class CustomerDemoStateTests
{
    static CustomerDemoReading Reading(long bytes = 100, int answers = 1, long rmsAt = 900,
        string id = "cx-demo", int reconnects = 0, bool disconnected = false, string error = "",
        string[]? probeErrors = null) =>
        new(id, "connected", "be--demo", "replica-a", 0, reconnects, bytes, error, answers,
            "好きな色は青です", "覚えました", rmsAt, disconnected, probeErrors ?? []);

    [Theory]
    [InlineData(100, 2, 1100, false)]
    [InlineData(200, 1, 1100, false)]
    [InlineData(200, 2, 900, false)]
    [InlineData(200, 2, 1100, true)]
    public void Requires_new_response_bytes_and_non_silent_audio_after_shrink(
        long bytes, int answers, long rmsAt, bool expected)
    {
        var evidence = new CustomerDemoEvidence("cx-demo") { Monitoring = true };
        evidence.Observe(Reading());
        evidence.MarkAfterScale(1000);
        evidence.Observe(Reading(bytes, answers, rmsAt));
        Assert.Equal(expected, evidence.Continued);
    }

    [Theory]
    [InlineData("changed-id", 0, false, "")]
    [InlineData("cx-demo", 1, false, "")]
    [InlineData("cx-demo", 0, true, "")]
    [InlineData("cx-demo", 0, false, "upstream error")]
    public void Failure_is_not_cleared_by_later_recovery(string id, int reconnects, bool disconnected, string error)
    {
        var evidence = new CustomerDemoEvidence("cx-demo") { Monitoring = true };
        evidence.Observe(Reading());
        evidence.MarkAfterScale(1000);
        evidence.Observe(Reading(id: id, reconnects: reconnects, disconnected: disconnected, error: error));
        evidence.Observe(Reading(200, 2, 1100));
        Assert.NotEmpty(evidence.Failures);
        Assert.False(evidence.Continued);
    }

    [Fact]
    public void No_scale_observation_cannot_pass_even_with_new_audio()
    {
        var evidence = new CustomerDemoEvidence("cx-demo") { Monitoring = true };
        evidence.Observe(Reading(200, 2, 1100));
        Assert.False(evidence.Continued);
        evidence.MarkAfterScale(1200);
        evidence.Observe(Reading(300, 3, 1300, probeErrors: ["meter failed"]));
        Assert.False(evidence.Continued);
    }

    [Theory]
    [InlineData("a,b", true)]
    [InlineData("a", true)]
    [InlineData("", false)]
    [InlineData("c", false)]
    [InlineData("a,c", false)]
    [InlineData("a,b,c", false)]
    public void Rejects_replacement_replica_and_total_outage(string current, bool valid)
    {
        var replicas = current.Length == 0 ? [] : current.Split(',');
        Assert.Equal(valid, CustomerDemoEvidence.CheckReplicas(["a", "b"], replicas) is null);
    }
}
