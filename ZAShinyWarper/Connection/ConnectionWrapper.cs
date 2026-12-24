using System.Diagnostics;
using SysBot.Base;
using static SysBot.Base.SwitchButton;
using static SysBot.Base.SwitchCommand;

namespace ZAShinyWarper;

public enum WarpResult
{
    Success,
    Cancelled,
    ConnectionLost,
    Failed
}

public class ConnectionWrapper(SwitchConnectionConfig Config) : IDisposable
{
    public readonly ISwitchConnectionAsync Connection = Config.Protocol switch
    {
        SwitchProtocol.USB => new SwitchUSBAsync(Config.Port),
        _ => new SwitchSocketAsync(Config),
    };

    public bool Connected => IsConnected;
    public bool IsWifi { get; } = Config.Protocol is SwitchProtocol.WiFi;
    private bool IsConnected { get; set; }
    private bool _disposed;

    private readonly long[] jumpsPos = [0x47D71A0, 0x248, 0x00, 0x138, 0x90];
    private readonly long[] weatherManagerPointer = [0x40FE500, 0x38, 0x00];
    private readonly long[] weatherPointer = [0x40FE500, 0x38, 0x70, 0x2C];
    private readonly long[] timePointer = [0x40FE500, 0x20, 0x40, 0x30];
    private readonly long[] basePointer = [0x40FE500, 0xB8, 0x00];
    private readonly long[] arrayStartPointer = [0x40FE500, 0xB8, 0x378, 0x00];
    private readonly long[] invalidStartPointer = [0x40FE500, 0xB8, 0x380, 0x00];

    // StreamingManager (g_sceneMgr = main + 0x60FFB00) offsets for 2.0.2
    // Single 0x21C-byte read from 0x6109EE8 covers:
    //   +0x000 (0x6109EE8): byte streamingBusyFlag (!= 0 while busy)
    //   +0x1B0 (0x610A098): ulong pendingStreamCount (!= 0 while chunks are streaming)
    //   +0x218 (0x610A100): uint sceneMgrInitFlag (!= 0 when singleton is initialized)
    private const ulong StreamingStatusBaseOffset = 0x6109EE8;
    private const int StreamingPendingRelOffset = 0x1B0;
    private const int StreamingInitRelOffset = 0x218;
    private const int StreamingStatusReadSize = 0x21C;

    private readonly SemaphoreSlim _connectionLock = new(1, 1);

    public async Task Connect(CancellationToken token)
    {
        if (Connected)
            return;

        try
        {
            Connection.Connect();
            IsConnected = true;
            await Connection.SendAsync(DetachController(IsWifi), token).ConfigureAwait(false);
        }
        catch
        {
            IsConnected = false;
            throw;
        }
    }

    public async Task Disconnect(CancellationToken token)
    {
        if (!Connected)
            return;

        try
        {
            await Connection.SendAsync(DetachController(IsWifi), token).ConfigureAwait(false);
            Connection.Disconnect();
            IsConnected = false;
        }
        catch
        {
            IsConnected = false;
        }
    }

    public async Task ToggleScreen(bool state, CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            await Connection.SendAsync(SetScreen(state ? ScreenState.On : ScreenState.Off, IsWifi), token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<ulong> GetArrayStartOffset(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            return await Connection.PointerAll(arrayStartPointer, token);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<ulong> GetInvalidStartOffset(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            return await Connection.PointerAll(invalidStartPointer, token);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<ulong> GetMetaBaseOffset(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            return await Connection.PointerAll(basePointer, token);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<byte[]> ReadBytesAbsolute(ulong offset, int length, CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            return await Connection.ReadBytesAbsoluteAsync(offset, length, token);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task WriteBytesAbsolute(byte[] data, ulong offset, CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            await Connection.WriteBytesAbsoluteAsync(data, offset, token);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private static byte[] EncodeVector3(float x, float y, float z)
    {
        var bytes = new byte[12];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), x);
        BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), y);
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 4), z);
        return bytes;
    }

    public async Task MovePlayer(float dx, float dy, float dz, int distance, CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            var offset = await Connection.PointerAll(jumpsPos, token).ConfigureAwait(false);
            var bytes = await Connection.ReadBytesAbsoluteAsync(offset, 12, token).ConfigureAwait(false);

            float xn = BitConverter.ToSingle(bytes, 0) + (dx * distance);
            float yn = BitConverter.ToSingle(bytes, 4) + (dy * distance);
            float zn = BitConverter.ToSingle(bytes, 8) + (dz * distance);

            await Connection.WriteBytesAbsoluteAsync(EncodeVector3(xn, yn, zn), offset, token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<Vector3> GetPlayerPositionAsync(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            var offset = await Connection.PointerAll(jumpsPos, token);
            var bytes = await Connection.ReadBytesAbsoluteAsync(offset, 12, token);

            float xn = BitConverter.ToSingle(bytes, 0);
            float yn = BitConverter.ToSingle(bytes, 4);
            float zn = BitConverter.ToSingle(bytes, 8);

            return new Vector3 { X = xn, Y = yn, Z = zn };
        }
        catch
        {
            return new Vector3();
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task SetPlayerPosition(float x, float y, float z, CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            var offset = await Connection.PointerAll(jumpsPos, token).ConfigureAwait(false);
            await Connection.WriteBytesAbsoluteAsync(EncodeVector3(x, y, z), offset, token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task<bool> IsZoneStreamingUnlockedAsync(CancellationToken token)
    {
        try
        {
            var bytes = await Connection.ReadBytesMainAsync(StreamingStatusBaseOffset, StreamingStatusReadSize, token).ConfigureAwait(false);
            if (bytes.Length < StreamingStatusReadSize)
                return false;

            uint initFlag = BitConverter.ToUInt32(bytes, StreamingInitRelOffset);
            if (initFlag == 0)
                return false;

            bool busyFlag = bytes[0] != 0;
            ulong pendingCount = BitConverter.ToUInt64(bytes, StreamingPendingRelOffset);
            return busyFlag || pendingCount > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> HoverPinWhileStreamingAsync(
        ulong posAddr,
        byte[] hoverBytes,
        Func<bool> shouldContinue,
        int minPinMs,
        int maxWaitMs,
        Action<string>? onStatus,
        CancellationToken token)
    {
        var totalWatch = Stopwatch.StartNew();
        long lastStreamCheckMs = 0;
        int quietChecks = 0;
        bool reportedStreaming = false;

        while (totalWatch.ElapsedMilliseconds < maxWaitMs)
        {
            if (!shouldContinue() || token.IsCancellationRequested)
                return false;

            bool notifyStreaming = false;
            await _connectionLock.WaitAsync(token);
            try
            {
                await Connection.WriteBytesAbsoluteAsync(hoverBytes, posAddr, token).ConfigureAwait(false);

                long elapsed = totalWatch.ElapsedMilliseconds;
                if (elapsed >= minPinMs && elapsed - lastStreamCheckMs >= 150)
                {
                    lastStreamCheckMs = elapsed;
                    bool streaming = await IsZoneStreamingUnlockedAsync(token).ConfigureAwait(false);
                    if (streaming)
                    {
                        quietChecks = 0;
                        if (!reportedStreaming)
                        {
                            reportedStreaming = true;
                            notifyStreaming = true;
                        }
                    }
                    else
                    {
                        quietChecks++;
                    }
                }
            }
            finally
            {
                _connectionLock.Release();
            }

            if (notifyStreaming)
                onStatus?.Invoke("Loading zone...");

            if (totalWatch.ElapsedMilliseconds >= minPinMs && quietChecks >= 2)
                break;

            await Task.Delay(50, token).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<WarpResult> WarpToPositionAsync(
        Vector3 target,
        Func<bool> shouldContinue,
        CancellationToken token,
        float maxDropBelowTarget = 0.25f,
        int maxAttempts = 20,
        bool markSpawnAfterLanding = false,
        Action<string>? onStatus = null)
    {
        ulong posAddr;
        await _connectionLock.WaitAsync(token);
        try
        {
            posAddr = await Connection.PointerAll(jumpsPos, token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }

        if (posAddr == 0)
            return WarpResult.ConnectionLost;

        var hoverBytes = EncodeVector3(target.X, target.Y + 0.5f, target.Z);
        var dropBytes = EncodeVector3(target.X, target.Y + 0.15f, target.Z);

        // Phase 1: Single-hop streaming-aware hover-pin until chunk streaming settles
        if (!await HoverPinWhileStreamingAsync(
                posAddr,
                hoverBytes,
                shouldContinue,
                minPinMs: 200,
                maxWaitMs: 15000,
                onStatus: onStatus,
                token: token).ConfigureAwait(false))
        {
            return WarpResult.Cancelled;
        }

        // Phase 2: Ground-probe loop; re-pin and wait for streaming on retries
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (!shouldContinue() || token.IsCancellationRequested)
                return WarpResult.Cancelled;

            if (attempt > 1)
            {
                onStatus?.Invoke($"Waiting for ground ({attempt}/{maxAttempts})...");
                if (!await HoverPinWhileStreamingAsync(
                        posAddr,
                        hoverBytes,
                        shouldContinue,
                        minPinMs: 350,
                        maxWaitMs: 3000,
                        onStatus: null,
                        token: token).ConfigureAwait(false))
                {
                    return WarpResult.Cancelled;
                }
            }

            // Ground probe phase: drop briefly and verify terrain caught the player
            byte[] p1Bytes;
            await _connectionLock.WaitAsync(token);
            try
            {
                await Connection.WriteBytesAbsoluteAsync(dropBytes, posAddr, token).ConfigureAwait(false);
            }
            finally
            {
                _connectionLock.Release();
            }

            await Task.Delay(200, token).ConfigureAwait(false);

            await _connectionLock.WaitAsync(token);
            try
            {
                p1Bytes = await Connection.ReadBytesAbsoluteAsync(posAddr, 12, token).ConfigureAwait(false);
            }
            finally
            {
                _connectionLock.Release();
            }

            float p1X = BitConverter.ToSingle(p1Bytes, 0);
            float p1Y = BitConverter.ToSingle(p1Bytes, 4);
            float p1Z = BitConverter.ToSingle(p1Bytes, 8);
            if (p1X == 0 && p1Z == 0)
                return WarpResult.ConnectionLost;

            if (p1Y < target.Y - maxDropBelowTarget)
                continue;

            await Task.Delay(150, token).ConfigureAwait(false);

            byte[] p2Bytes;
            await _connectionLock.WaitAsync(token);
            try
            {
                p2Bytes = await Connection.ReadBytesAbsoluteAsync(posAddr, 12, token).ConfigureAwait(false);
            }
            finally
            {
                _connectionLock.Release();
            }

            float p2X = BitConverter.ToSingle(p2Bytes, 0);
            float p2Y = BitConverter.ToSingle(p2Bytes, 4);
            float p2Z = BitConverter.ToSingle(p2Bytes, 8);
            if (p2X == 0 && p2Z == 0)
                return WarpResult.ConnectionLost;

            if (Math.Abs(p2Y - p1Y) <= 0.05f && p2Y >= target.Y - maxDropBelowTarget && p2Y <= target.Y + 0.35f)
            {
                if (markSpawnAfterLanding)
                    await MarkSpawn(token).ConfigureAwait(false);

                return WarpResult.Success;
            }
        }

        return WarpResult.Failed;
    }

    public async Task<byte[]> GetCurrentWeather(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            var offset = await Connection.PointerAll(weatherPointer, token).ConfigureAwait(false);
            var weather = await Connection.ReadBytesAbsoluteAsync(offset, 4, token).ConfigureAwait(false);
            return weather;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task SetCurrentWeather(byte[] weather, CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            var wm = await Connection.PointerAll(weatherManagerPointer, token).ConfigureAwait(false);
            if (wm == 0)
                return;

            var zoneTableBytes = await Connection.ReadBytesAbsoluteAsync(wm + 0x40, 8, token).ConfigureAwait(false);
            var zoneTable = BitConverter.ToUInt64(zoneTableBytes, 0);
            if (zoneTable != 0)
            {
                var tableInfo = await Connection.ReadBytesAbsoluteAsync(zoneTable + 0x48, 0x24, token).ConfigureAwait(false);
                var entriesBegin = BitConverter.ToUInt64(tableInfo, 0x00);
                var entriesEnd = BitConverter.ToUInt64(tableInfo, 0x08);
                var activeIndex = BitConverter.ToInt32(tableInfo, 0x20);

                if (entriesBegin != 0 && entriesEnd > entriesBegin)
                {
                    var count = (entriesEnd - entriesBegin) / 0x20;
                    if (count > 0)
                    {
                        var entry0Bytes = await Connection.ReadBytesAbsoluteAsync(entriesBegin, 8, token).ConfigureAwait(false);
                        var entry0Ptr = BitConverter.ToUInt64(entry0Bytes, 0);
                        if (entry0Ptr != 0)
                            await Connection.WriteBytesAbsoluteAsync(weather, entry0Ptr + 0x28, token).ConfigureAwait(false);
                    }

                    if (activeIndex > 0 && (ulong)activeIndex < count)
                    {
                        var activeBytes = await Connection.ReadBytesAbsoluteAsync(entriesBegin + ((ulong)activeIndex * 0x20), 8, token).ConfigureAwait(false);
                        var activeEntryPtr = BitConverter.ToUInt64(activeBytes, 0);
                        if (activeEntryPtr != 0)
                            await Connection.WriteBytesAbsoluteAsync(weather, activeEntryPtr + 0x28, token).ConfigureAwait(false);
                    }
                }
            }

            await Connection.WriteBytesAbsoluteAsync(weather, wm + 0x78, token).ConfigureAwait(false);
            await Connection.WriteBytesAbsoluteAsync([0], wm + 0x1A0, token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<byte[]> GetCurrentTime(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            var offset = await Connection.PointerAll(timePointer, token).ConfigureAwait(false);
            var time = await Connection.ReadBytesAbsoluteAsync(offset, 4, token).ConfigureAwait(false);
            return time;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task SetCurrentTime(byte[] time, CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            var offset = await Connection.PointerAll(timePointer, token).ConfigureAwait(false);
            await Connection.WriteBytesAbsoluteAsync(time, offset, token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task SetRotation(int speed, CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            await Connection.SendAsync(SetStick(SwitchStick.RIGHT, (short)speed, 0, IsWifi), token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task OpenMenu(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            await Connection.SendAsync(Click(X, IsWifi), token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task MarkSpawn(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            await Connection.SendAsync(Click(PLUS, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(450, token).ConfigureAwait(false);
            await Connection.SendAsync(Click(LSTICK, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(350, token).ConfigureAwait(false);
            await Connection.SendAsync(Click(A, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(350, token).ConfigureAwait(false);
            await Connection.SendAsync(Click(PLUS, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(350, token).ConfigureAwait(false);
            await Connection.SendAsync(Hold(A, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(350, token).ConfigureAwait(false);
            await Connection.SendAsync(Release(A, IsWifi), token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task OnClose(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            await Connection.SendAsync(ResetStick(SwitchStick.LEFT, IsWifi), token).ConfigureAwait(false);
            await Connection.SendAsync(DetachController(IsWifi), token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task SaveGame(CancellationToken token)
    {
        await _connectionLock.WaitAsync(token);
        try
        {
            await Connection.SendAsync(Click(X, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(1_000, token).ConfigureAwait(false);
            await Connection.SendAsync(Click(R, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(1_000, token).ConfigureAwait(false);
            await Connection.SendAsync(Click(A, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(5_000, token).ConfigureAwait(false);
            await Connection.SendAsync(Click(B, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(800, token).ConfigureAwait(false);
            await Connection.SendAsync(Click(B, IsWifi), token).ConfigureAwait(false);
            await Task.Delay(800, token).ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _connectionLock.Dispose();
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }
}