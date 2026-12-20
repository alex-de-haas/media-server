using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MediaServer.Api.Native.Playback;

namespace MediaServer.Api.Tests.Native;

public sealed class ViewingVoiceTests
{
    [Fact]
    public void Live_history_is_bounded_and_prioritizes_completed_dialogue()
    {
        var sources = Enumerable.Range(1, 48)
            .Select(i => new ViewingSource($"S01E{i:00}", new string('я', 600))).ToList();
        sources[0] = new("S01E01", "Алексей нашёл письмо." + new string('я', 350));
        sources.Add(new("00:12:34", new string('д', 2500) + "Последняя реплика"));
        var data = ViewingVoice.Reference(new("Series", 2, 1, 754, sources));
        Assert.True(Encoding.UTF8.GetByteCount(data) <= 6000);
        var matched = ViewingVoice.Reference(new("Series", 2, 1, 754, sources), "Где Алексей?");
        Assert.Contains("Алексей", matched);
        Assert.Contains("Последняя реплика", data);
        Assert.Contains("S01E48", data);
        Assert.DoesNotContain("S01E01", data);
        Assert.DoesNotContain("Алексей", data);
        Assert.Equal(754, JsonDocument.Parse(data).RootElement.GetProperty("positionSeconds").GetInt32());
    }

    private static async Task<(WebSocket, WebSocket)> PairAsync(CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndpoint, ct);
        var server = await listener.AcceptSocketAsync(ct);
        return (WebSocket.CreateFromStream(new NetworkStream(client, true), false, null, Timeout.InfiniteTimeSpan),
            WebSocket.CreateFromStream(new NetworkStream(server, true), true, null, Timeout.InfiniteTimeSpan));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Relay_preserves_fragmented_questions_and_separates_microphone_from_dictation(bool mic)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var (tv, input) = await PairAsync(ct);
        var (output, provider) = await PairAsync(ct);
        using (tv) using (input) using (output) using (provider)
        {
            var relay = ViewingVoice.RelayAsync(input, output, true, mic, ct);
            await tv.SendAsync("Who "u8.ToArray().AsMemory(), WebSocketMessageType.Text, false, ct);
            await tv.SendAsync("was it?"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
            var buffer = new byte[128];
            var (kind, size) = await ViewingVoice.ReceiveAsync(provider, buffer, ct);
            Assert.Equal(WebSocketMessageType.Text, kind);
            Assert.Equal("Who was it?", Encoding.UTF8.GetString(buffer, 0, size));
            await tv.SendAsync(new byte[] { 1, 2 }.AsMemory(), WebSocketMessageType.Binary, true, ct);
            if (mic)
            {
                Assert.Equal((WebSocketMessageType.Binary, 2), await ViewingVoice.ReceiveAsync(provider, buffer, ct));
                await tv.SendAsync(new byte[] { 1 }.AsMemory(), WebSocketMessageType.Binary, true, ct);
            }
            await relay;
            Assert.False(ct.IsCancellationRequested);
        }
    }
}
