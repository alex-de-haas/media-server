using System.Net;
using System.Net.Http.Json;
using System.Text;
using MediaServer.Api.Tests.Jellyfin;
using MediaServer.Api.Transcoding;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaServer.Api.Tests.Transcoding;

public sealed class RemoteTranscodeRecoveryTests
{
    [Theory]
    [InlineData("Completed")]
    [InlineData("Failed")]
    public async Task Reconnect_recovers_a_missed_terminal_state_before_processing_buffered_progress(string terminal)
    {
        var client = new Responses(terminal);
        using var engine = Create(client);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.JobStarted += (_, id) => { if (id == "other") received.TrySetResult(); };

        await engine.StartAsync(default);
        try
        {
            await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(terminal, engine.GetSnapshot("job")?.State);
            Assert.True(client.RefreshAfterReconnect);
        }
        finally { await engine.StopAsync(default); }
    }

    [Fact]
    public async Task A_dropped_terminal_frame_triggers_a_rate_limited_lookup_without_a_reconnect()
    {
        var client = new Responses("Completed");
        var clock = new TestTimeProvider(DateTimeOffset.UtcNow);
        using var engine = Create(client, clock);
        Assert.Equal("Running", (await engine.GetProgressAsync("job", default))?.State);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal("Running", (await engine.GetProgressAsync("job", default))?.State);
        Assert.Equal(1, client.Lookups);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("Completed", (await engine.GetProgressAsync("job", default))?.State);
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("Completed", (await engine.GetProgressAsync("job", default))?.State);
        Assert.Equal(2, client.Lookups);
    }

    private static RemoteTranscodeEngine Create(Responses handler, TimeProvider? clock = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://engine.local/") },
            new(), NullLogger<RemoteTranscodeEngine>.Instance, clock);

    private sealed class Responses(string terminal) : HttpMessageHandler
    {
        private int _connections;
        public int Lookups { get; private set; }
        public bool RefreshAfterReconnect { get; private set; }

        private static JobSnapshot Snapshot(string state) => new("job", "Film", state, state == "Completed", 55, 0, 0, 0, null);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            HttpContent body;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/jobs":
                    RefreshAfterReconnect |= _connections >= 2;
                    body = JsonContent.Create(new[] { Snapshot(RefreshAfterReconnect ? terminal : "Running") });
                    break;
                case "/jobs/job":
                    body = JsonContent.Create(Snapshot(++Lookups == 1 ? "Running" : terminal));
                    break;
                case "/events":
                    // EOF on the first stream, then a late running frame followed by a different event.
                    var data = ++_connections == 1 ? ": connected\n\n" :
                        """data: {"type":"progress","jobId":"job","snapshot":{"jobId":"job","state":"Running"}}""" + "\n\n" +
                        """data: {"type":"started","jobId":"other"}""" + "\n\n";
                    body = new StringContent(data, Encoding.UTF8, "text/event-stream");
                    break;
                default: throw new InvalidOperationException("Unexpected HTTP request");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body });
        }
    }
}
