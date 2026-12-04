using System.Buffers.Binary;
using System.Net.Sockets;
using CTVLink.Protocol;

namespace CTVLink.Core.Control;

/// <summary>
/// TCP 控制通道（协议 5.4.1）：<c>[u32 LE len][UTF-8 JSON]</c> 长连接。
///
/// 收发在独立读循环里完成，所有应答通过「按 t 匹配的 TaskCompletionSource」回给请求方，
/// 非应答消息（stats / keyframe_req / nack / stream_stop ...）走 <see cref="Received"/>。
///
/// 心跳与断线检测也在这里：每 2s 发 ping，6s 收不到 pong 就判死并触发 <see cref="Disconnected"/>。
/// 这样上层 CastSession 只需要关心「连上了 / 断了」，不用自己算超时。
/// </summary>
public sealed class TcpControlChannel : IControlChannel
{
    /// <summary>请求类型 → 可接受的应答类型。pair_req / stream_start 都可能被 busy / err 打断。</summary>
    private static readonly Dictionary<string, string[]> ExpectedResponses = new(StringComparer.Ordinal)
    {
        [ControlMessageTypes.PairReq] = [ControlMessageTypes.PairOk, ControlMessageTypes.PairErr, ControlMessageTypes.Busy],
        [ControlMessageTypes.Hello] = [ControlMessageTypes.Welcome, ControlMessageTypes.PairErr],
        [ControlMessageTypes.StreamStart] =
            [ControlMessageTypes.StreamReady, ControlMessageTypes.Busy, ControlMessageTypes.StreamStop],
        [ControlMessageTypes.StreamReconfig] = [ControlMessageTypes.StreamReady],
        [ControlMessageTypes.Ping] = [ControlMessageTypes.Pong],
        [ControlMessageTypes.KeyframeReq] = [ControlMessageTypes.KeyframeAck],
    };

    private sealed class Pending
    {
        public required string[] Types;
        public readonly TaskCompletionSource<ControlMessage?> Tcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly List<Pending> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _rxCts;
    private Task? _rxTask;
    private Task? _hbTask;
    private long _lastPongMs;
    private volatile bool _connected;
    private int _disconnectFired;

    public event Action<ControlMessage>? Received;

    /// <summary>心跳超时或对端关闭时触发（仅一次）。</summary>
    public event Action? Disconnected;

    public bool IsConnected => _connected;

    /// <summary>最近一次测得的 RTT（ping→pong），供自适应策略使用。</summary>
    public int LastRttMs { get; private set; }

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        if (_client is not null) throw new InvalidOperationException("控制通道已连接，先 Dispose");

        var client = new TcpClient { NoDelay = true };
        try
        {
            await ConnectWithTimeoutAsync(client, host, port, ct).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        _client = client;
        _stream = client.GetStream();
        _lastPongMs = Environment.TickCount64;
        _connected = true;
        _disconnectFired = 0;

        _rxCts = new CancellationTokenSource();
        _rxTask = Task.Run(() => ReceiveLoopAsync(_rxCts.Token));
        _hbTask = Task.Run(() => HeartbeatLoopAsync(_rxCts.Token));
    }

    private static async Task ConnectWithTimeoutAsync(TcpClient client, string host, int port, CancellationToken ct)
    {
        var connect = client.ConnectAsync(host, port, ct).AsTask();
        var timeout = Task.Delay(TimeSpan.FromSeconds(5), ct);
        var done = await Task.WhenAny(connect, timeout).ConfigureAwait(false);
        if (done != connect)
        {
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"连接 {host}:{port} 超时");
        }
        await connect.ConfigureAwait(false);
    }

    public async ValueTask SendAsync(ControlMessage message, CancellationToken ct = default)
    {
        var stream = _stream ?? throw new InvalidOperationException("控制通道未连接");
        var frame = ControlCodec.EncodeFrame(message);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async ValueTask<ControlMessage?> RequestAsync(ControlMessage message, TimeSpan timeout,
        CancellationToken ct = default)
    {
        var expected = ExpectedResponses.TryGetValue(message.Type, out var types)
            ? types
            : [message.Type];

        var pending = new Pending { Types = expected };
        lock (_pending) _pending.Add(pending);

        try
        {
            await SendAsync(message, ct).ConfigureAwait(false);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(timeout, linked.Token);
            var done = await Task.WhenAny(pending.Tcs.Task, delay).ConfigureAwait(false);
            if (done == delay)
            {
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                return null; // 超时
            }
            linked.Cancel();
            return await pending.Tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_pending) _pending.Remove(pending);
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null) return;
        var lenBuf = new byte[4];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false)) break;
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
                if (len == 0 || len > ProtocolConstants.CONTROL_MAX_JSON) break;

                var json = new byte[len];
                if (!await ReadExactAsync(stream, json, ct).ConfigureAwait(false)) break;

                var msg = ControlCodec.DecodeJson(json);
                if (msg is null) continue;
                Dispatch(msg);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            if (!ct.IsCancellationRequested) FireDisconnected();
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int off = 0;
        while (off < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer[off..], ct).ConfigureAwait(false);
            if (n == 0) return false;
            off += n;
        }
        return true;
    }

    private void Dispatch(ControlMessage msg)
    {
        if (msg is PongMessage pong)
        {
            _lastPongMs = Environment.TickCount64;
            long rtt = _lastPongMs - pong.T0;
            if (rtt is >= 0 and <= 60_000) LastRttMs = (int)rtt;
            return;
        }

        if (TryCompletePending(msg)) return;

        try { Received?.Invoke(msg); }
        catch (Exception) { /* 订阅者异常不能打死读循环 */ }
    }

    private bool TryCompletePending(ControlMessage msg)
    {
        Pending? hit = null;
        lock (_pending)
        {
            for (int i = 0; i < _pending.Count; i++)
            {
                if (Array.IndexOf(_pending[i].Types, msg.Type) >= 0)
                {
                    hit = _pending[i];
                    _pending.RemoveAt(i);
                    break;
                }
            }
        }
        hit?.Tcs.TrySetResult(msg);
        return hit is not null;
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(ProtocolConstants.HEARTBEAT_MS, ct).ConfigureAwait(false);
                if (Environment.TickCount64 - _lastPongMs > ProtocolConstants.HEARTBEAT_TIMEOUT_MS)
                {
                    FireDisconnected();
                    return;
                }
                try
                {
                    await SendAsync(new PingMessage { T0 = Environment.TickCount64 }, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    FireDisconnected();
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private void FireDisconnected()
    {
        if (!_connected) return;
        _connected = false;
        if (Interlocked.Exchange(ref _disconnectFired, 1) != 0) return;

        lock (_pending)
        {
            foreach (var p in _pending) p.Tcs.TrySetResult(null);
            _pending.Clear();
        }

        try { _rxCts?.Cancel(); } catch { }
        try { Disconnected?.Invoke(); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _connected = false;
        FireDisconnected();
        try { _rxCts?.Cancel(); } catch { }
        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }

        var tasks = new[] { _rxTask, _hbTask }.Where(t => t is not null).Cast<Task>().ToArray();
        if (tasks.Length > 0)
        {
            try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch { }
        }

        _rxCts?.Dispose();
        _sendLock.Dispose();
        _stream = null;
        _client = null;
        _rxTask = null;
        _hbTask = null;
        _rxCts = null;
    }
}
