using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace TobiiAdvanced.BrokenEye;

public class Client : IDisposable
{
    private readonly ILogger _logger;
    private TcpClient? _client;
    private IPAddress? _ipAddress;
    private int _port;
    private readonly CancellationTokenSource _cts = new();

    public event Action<EyeData>? OnData;

    public Client(ILogger logger)
    {
        _logger = logger;
    }

    public bool Connect(string host, int port)
    {
        if (!IPAddress.TryParse(host, out _ipAddress))
        {
            // Allow DNS too
            var addresses = Dns.GetHostAddresses(host);
            _ipAddress = addresses.FirstOrDefault();
        }
        if (_ipAddress is null)
        {
            _logger.LogError("BrokenEye: could not resolve host {Host}", host);
            return false;
        }
        _port = port;

        // Attempt an initial connection synchronously so we can report success/failure
        try
        {
            _client = new TcpClient { NoDelay = true };
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            connectCts.CancelAfter(TimeSpan.FromSeconds(3));
            _client.ConnectAsync(_ipAddress, _port, connectCts.Token).GetAwaiter().GetResult();
            _ = Task.Run(() => RunAsync(_cts.Token));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("BrokenEye initial connect failed: {Message}", ex.Message);
            // Still start background supervisor so we can reconnect later
            _ = Task.Run(() => RunAsync(_cts.Token));
            return false;
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromMilliseconds(200);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_client is null || !_client.Connected)
                {
                    _client?.Close();
                    _client = new TcpClient { NoDelay = true };
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(3));
                    await _client.ConnectAsync(_ipAddress!, _port, connectCts.Token);
                    backoff = TimeSpan.FromMilliseconds(200);
                }

                using var stream = _client.GetStream();
                // Request processed gaze stream (id 0x00)
                await stream.WriteAsync(new byte[] { 0x00 }, ct);
                await stream.FlushAsync(ct);

                while (!ct.IsCancellationRequested)
                {
                    // Expect: [id=0x00][len:4 little-endian][json bytes...]
                    var idBuf = await ReadExactlyAsync(stream, 1, ct);
                    if (idBuf[0] != 0x00)
                        throw new IOException($"Unexpected message id {idBuf[0]}");

                    var lenBuf = await ReadExactlyAsync(stream, 4, ct);
                    uint len = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
                    if (len == 0 || len > 1_000_000)
                        throw new IOException($"Invalid payload length {len}");

                    var payload = await ReadExactlyAsync(stream, (int)len, ct);

                    try
                    {
                        EyeData? data = JsonSerializer.Deserialize<EyeData>(payload);
                        if (data.HasValue)
                            OnData?.Invoke(data.Value);
                    }
                    catch (JsonException jx)
                    {
                        _logger.LogWarning("BrokenEye JSON parse error: {Message}", jx.Message);
                        // Bad frame? Skip without reconnecting.
                        continue;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("BrokenEye loop error: {Message}", ex.Message);
                try { _client?.Close(); } catch { }
                await Task.Delay(backoff, ct);
                // Exponential backoff up to 5s
                backoff = TimeSpan.FromMilliseconds(Math.Min(backoff.TotalMilliseconds * 2, 5000));
            }
        }
    }

    private static async Task<byte[]> ReadExactlyAsync(NetworkStream stream, int length, CancellationToken ct)
    {
        var buf = new byte[length];
        int offset = 0;
        while (offset < length)
        {
            int read = await stream.ReadAsync(buf.AsMemory(offset, length - offset), ct);
            if (read == 0) throw new IOException("Socket closed");
            offset += read;
        }
        return buf;
    }

    public bool IsConnected() => _client?.Connected ?? false;

    public void Dispose()
    {
        _cts.Cancel();
        try { _client?.Close(); } catch { }
    }
}
