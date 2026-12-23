using System.Net;
using System.Net.Http.Headers;
using Azure.Core;
using Zdd.Core;
using Zdd.Core.VoiceLive;
using Xunit;

namespace Zdd.Tests;

public class VoiceLiveRateLimitRetryTests
{
    [Fact]
    public void GetDelay_uses_the_server_retry_after_delta()
    {
        var delay = VoiceLiveRateLimitRetry.GetDelay(RetryConditionHeaderValue.Parse("7"), 0);

        Assert.Equal(TimeSpan.FromSeconds(7), delay);
    }

    [Fact]
    public void CanRetry_enforces_attempt_and_elapsed_time_budgets()
    {
        Assert.True(VoiceLiveRateLimitRetry.CanRetry(0, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)));
        Assert.False(VoiceLiveRateLimitRetry.CanRetry(2, TimeSpan.Zero, TimeSpan.Zero));
        Assert.False(VoiceLiveRateLimitRetry.CanRetry(0, TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Http_offer_retries_429_then_returns_the_successful_answer()
    {
        var handler = new SequenceHandler(attempt => attempt < 3
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero) },
            }
            : new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("answer") });
        var calls = new VoiceLiveCalls(new ZddConfig
        {
            VoiceLiveCallsEndpoint = "https://voicelive.example.test",
            VoiceLiveApiVersion = "2025-01-01-preview",
            VoiceLiveModel = "test",
        }, new StaticCredential(), new HttpClient(handler));

        var answer = await calls.CreateByHttpAsync("offer", null, default);

        Assert.Equal("answer", answer.AnswerSdp);
        Assert.Equal(3, handler.Attempts);
    }

    [Fact]
    public async Task Http_offer_stops_when_retry_after_exceeds_the_budget()
    {
        var handler = new SequenceHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(31)) },
        });
        var calls = new VoiceLiveCalls(new ZddConfig
        {
            VoiceLiveCallsEndpoint = "https://voicelive.example.test",
            VoiceLiveApiVersion = "2025-01-01-preview",
            VoiceLiveModel = "test",
        }, new StaticCredential(), new HttpClient(handler));

        var error = await Assert.ThrowsAsync<VoiceLiveCallException>(() => calls.CreateByHttpAsync("offer", null, default));

        Assert.Equal(429, error.Status);
        Assert.Equal(TimeSpan.FromSeconds(31), error.RetryAfter);
        Assert.Equal(1, handler.Attempts);
    }

    sealed class SequenceHandler(Func<int, HttpResponseMessage> response) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(response(++Attempts));
    }

    sealed class StaticCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("test-token", DateTimeOffset.UtcNow.AddMinutes(5));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }
}
