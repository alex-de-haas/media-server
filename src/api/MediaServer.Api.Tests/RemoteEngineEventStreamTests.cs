using System.Net;
using System.Text;
using MediaServer.Api.Torrents;
using MediaServer.Api.Transcoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace MediaServer.Api.Tests;

public sealed class RemoteEngineEventStreamTests
{
    public enum Engine { Torrent, Transcode }
    public enum FirstRequest { Cancelled, Disconnected, EndOfStream, Pending }

    [Theory]
    [InlineData(Engine.Torrent, FirstRequest.Cancelled)]
    [InlineData(Engine.Transcode, FirstRequest.Cancelled)]
    [InlineData(Engine.Torrent, FirstRequest.Disconnected)]
    [InlineData(Engine.Transcode, FirstRequest.Disconnected)]
    [InlineData(Engine.Torrent, FirstRequest.EndOfStream)]
    [InlineData(Engine.Transcode, FirstRequest.EndOfStream)]
    public async Task Reconnects_and_delivers_the_next_event(Engine engine, FirstRequest first)
    {
        var handler = new Responses(engine, first);
        var service = handler.CreateService();
        using var lifetime = (IDisposable)service;
        await service.StartAsync(default);
        try
        {
            Assert.Equal("item", await handler.Received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally { await service.StopAsync(default); }
        Assert.Equal(2, handler.Requests);
        Assert.Equal(1, handler.Events);
    }

    [Theory]
    [InlineData(Engine.Torrent, FirstRequest.Pending)]
    [InlineData(Engine.Transcode, FirstRequest.Pending)]
    [InlineData(Engine.Torrent, FirstRequest.EndOfStream)]
    [InlineData(Engine.Transcode, FirstRequest.EndOfStream)]
    public async Task Stop_interrupts_the_request_or_retry_delay(Engine engine, FirstRequest first)
    {
        var handler = new Responses(engine, first);
        var service = handler.CreateService();
        using var lifetime = (IDisposable)service;
        await service.StartAsync(default);
        await handler.ReadyToStop.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Shutdown must interrupt the two-second reconnect delay.
        await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, handler.Requests);
        Assert.Equal(0, handler.Events);
    }

    private sealed class Responses(Engine engine, FirstRequest first) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public int Events { get; private set; }
        public TaskCompletionSource ReadyToStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IHostedService CreateService()
        {
            var http = new HttpClient(this) { BaseAddress = new Uri("http://engine.local/") };
            if (engine == Engine.Torrent)
            {
                var torrent = new RemoteTorrentEngine(http, new(), NullLogger<RemoteTorrentEngine>.Instance);
                torrent.DownloadErrored += OnEvent;
                return torrent;
            }
            var transcode = new RemoteTranscodeEngine(http, new(), NullLogger<RemoteTranscodeEngine>.Instance);
            transcode.JobFailed += OnEvent;
            return transcode;
        }

        private void OnEvent(object? sender, string id)
        {
            Events++;
            Received.TrySetResult(id);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path != "/events")
                return new(HttpStatusCode.OK) { Content = new StringContent(path is "/jobs" or "/downloads" ? "[]" : "null") };

            if (++Requests == 1)
            {
                switch (first)
                {
                    case FirstRequest.Cancelled: throw new TaskCanceledException("Transport cancelled the request");
                    case FirstRequest.Disconnected: throw new HttpRequestException("Connection lost");
                    case FirstRequest.EndOfStream: return new EmptyStream(ReadyToStop);
                    case FirstRequest.Pending:
                        ReadyToStop.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        break;
                }
            }

            var frame = engine == Engine.Torrent
                ? """data: {"type":"errored","infoHash":"item"}"""
                : """data: {"type":"errored","jobId":"item"}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(frame + "\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }

    private sealed class EmptyStream(TaskCompletionSource closed) : HttpResponseMessage(HttpStatusCode.OK)
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) closed.TrySetResult();
        }
    }
}
