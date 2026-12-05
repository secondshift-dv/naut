using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO.Pipes;

namespace Neuterradise.App.Ui;

internal sealed class VideoPlaybackClock
{
    private readonly object _gate = new();
    private readonly Stopwatch _clock = new();
    private bool _started;
    private bool _paused;
    private TimeSpan? _audioPosition;
    private TimeSpan _audioSampleAt;
    private bool _audioEnded;
    private static readonly TimeSpan SampleTolerance = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan DemuxStallTolerance = TimeSpan.FromMilliseconds(250);

    public bool IsPaused { get { lock (_gate) return !_started || _paused; } }
    public bool Paused { get { lock (_gate) return _paused; } }
    public TimeSpan Elapsed { get { lock (_gate) return ElapsedLocked(); } }
    public TimeSpan? AudioPosition { get { lock (_gate) return _audioPosition; } }

    private TimeSpan ElapsedLocked()
    {
        if (_audioPosition is not { } audio) return _clock.Elapsed;
        var sinceSample = _clock.Elapsed - _audioSampleAt;
        if (_audioEnded) return audio + sinceSample;
        // Sample the device clock rather than accumulating independent video and audio timers.
        // A bounded grace period lets the shared demuxer make progress when its PCM pipe starves.
        var extrapolation = sinceSample <= SampleTolerance ? sinceSample
            : sinceSample <= DemuxStallTolerance ? SampleTolerance
            : SampleTolerance + sinceSample - DemuxStallTolerance;
        return audio + extrapolation;
    }

    public void ObserveAudioPosition(TimeSpan position, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            if (!_started || position <= (_audioPosition ?? TimeSpan.Zero)) return;
            _audioPosition = position;
            _audioSampleAt = _clock.Elapsed;
        }
    }

    public void CompleteAudio(CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            _audioSampleAt = _clock.Elapsed;
            _audioEnded = true;
        }
    }

    public void Begin(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _started = true;
            if (!_paused) _clock.Start();
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_gate)
        {
            _paused = paused;
            if (paused) _clock.Stop();
            else if (_started) _clock.Start();
        }
    }

    public TimeSpan Suspend()
    {
        lock (_gate)
        {
            var elapsed = ElapsedLocked();
            _started = false;
            _clock.Reset();
            _audioPosition = null;
            _audioSampleAt = TimeSpan.Zero;
            _audioEnded = false;
            return elapsed;
        }
    }

    public async Task<bool> WaitForFrameAsync(long frameIndex, int fps, CancellationToken ct)
    {
        var target = TimeSpan.FromSeconds(frameIndex / (double)fps);
        var lateFrameTolerance = TimeSpan.FromSeconds(2d / fps);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var delay = target - Elapsed;
            if (!IsPaused && delay <= TimeSpan.Zero) return delay >= -lateFrameTolerance;
            await Task.Delay(IsPaused ? 15 : Math.Clamp((int)delay.TotalMilliseconds, 1, 15), ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Bounded PCM output for the explicit original-video viewer. FFmpeg writes the audio and video from the same demux session.</summary>
internal sealed class WaveOutPcm : IDisposable
{
    private const int BlockSize = 15360;
    private const int BufferCount = 4;
    private const int DoneFlag = 1;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();
    private static readonly int FlagsOffset = Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags)).ToInt32();

    private readonly Block[] _blocks;
    private IntPtr _device;
    private bool _paused = true;
    private uint _positionType;
    private uint _lastPosition;
    private ulong _positionWrap;

    private sealed class Block
    {
        public readonly IntPtr Data = Marshal.AllocHGlobal(BlockSize);
        public readonly IntPtr Header = Marshal.AllocHGlobal((int)HeaderSize);
        public bool Prepared;
        public bool Queued;
        public void Free() { Marshal.FreeHGlobal(Header); Marshal.FreeHGlobal(Data); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag, Channels;
        public uint SamplesPerSec, AvgBytesPerSec;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength, BytesRecorded;
        public UIntPtr User;
        public uint Flags, Loops;
        public IntPtr Next;
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct MultimediaTime
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Position;
    }

    [DllImport("winmm.dll")] private static extern uint waveOutGetPosition(IntPtr handle, ref MultimediaTime time, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr handle, uint deviceId, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutPause(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint waveOutRestart(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr handle);

    private static void Check(uint result)
    {
        if (result != 0) throw new InvalidOperationException($"Windows PCM playback failed ({result}).");
    }

    private WaveOutPcm()
    {
        var format = new WaveFormat { FormatTag = 1, Channels = 2, SamplesPerSec = 48000, AvgBytesPerSec = 192000, BlockAlign = 4, BitsPerSample = 16 };
        Check(waveOutOpen(out _device, uint.MaxValue, ref format, IntPtr.Zero, IntPtr.Zero, 0));
        var blocks = new List<Block>();
        try
        {
            Check(waveOutPause(_device));
            for (var index = 0; index < BufferCount; index++) blocks.Add(new Block());
            _blocks = blocks.ToArray();
        }
        catch
        {
            foreach (var block in blocks) block.Free();
            _ = waveOutClose(_device);
            _device = IntPtr.Zero;
            throw;
        }
    }

    private void SyncClock(VideoPlaybackClock clock, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pause = clock.IsPaused;
        if (_paused != pause)
        {
            Check(pause ? waveOutPause(_device) : waveOutRestart(_device));
            _paused = pause;
        }

        var time = new MultimediaTime { Type = 2 }; // TIME_SAMPLES
        Check(waveOutGetPosition(_device, ref time, (uint)Marshal.SizeOf<MultimediaTime>()));
        if (time.Type != _positionType)
        {
            _positionType = time.Type;
            _positionWrap = 0;
            _lastPosition = 0;
        }
        if (time.Position < _lastPosition && _lastPosition - time.Position > int.MaxValue)
            _positionWrap += 1UL << 32;
        _lastPosition = time.Position;
        var units = _positionWrap + time.Position;
        var position = time.Type switch
        {
            1 => TimeSpan.FromMilliseconds(units), // TIME_MS
            2 => TimeSpan.FromSeconds(units / 48000d), // TIME_SAMPLES
            4 => TimeSpan.FromSeconds(units / 192000d), // TIME_BYTES
            _ => throw new InvalidOperationException("Unsupported Windows PCM position format."),
        };
        clock.ObserveAudioPosition(position, ct);
    }

    private async Task WaitAsync(Block block, VideoPlaybackClock clock, CancellationToken ct)
    {
        while (block.Queued && (Marshal.ReadInt32(block.Header, FlagsOffset) & DoneFlag) == 0)
        {
            ct.ThrowIfCancellationRequested();
            SyncClock(clock, ct);
            await Task.Delay(10, ct).ConfigureAwait(false);
        }
        if (block.Prepared)
        {
            Check(waveOutUnprepareHeader(_device, block.Header, HeaderSize));
            block.Prepared = block.Queued = false;
        }
    }

    public static async Task PlayAsync(NamedPipeServerStream pipe, VideoPlaybackClock clock, CancellationToken ct)
    {
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(20));
            await pipe.WaitForConnectionAsync(connect.Token).ConfigureAwait(false);
        }
        using var output = new WaveOutPcm();
        var bytes = new byte[BlockSize];
        var index = 0;
        while (true)
        {
            var block = output._blocks[index++ % BufferCount];
            await output.WaitAsync(block, clock, ct).ConfigureAwait(false);
            output.SyncClock(clock, ct);
            var length = 0;
            while (length < bytes.Length)
            {
                var readTask = pipe.ReadAsync(bytes.AsMemory(length), ct).AsTask();
                while (!readTask.IsCompleted)
                {
                    output.SyncClock(clock, ct);
                    await Task.WhenAny(readTask, Task.Delay(10, ct)).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                var count = await readTask.ConfigureAwait(false);
                if (count == 0) break;
                length += count;
            }
            if (length == 0) break;
            if ((length & 3) != 0) throw new InvalidDataException("PCM output ended mid-sample.");
            Marshal.Copy(bytes, 0, block.Data, length);
            Marshal.StructureToPtr(new WaveHeader { Data = block.Data, BufferLength = (uint)length }, block.Header, false);
            Check(waveOutPrepareHeader(output._device, block.Header, HeaderSize));
            block.Prepared = true;
            Check(waveOutWrite(output._device, block.Header, HeaderSize));
            block.Queued = true;
            if (length < bytes.Length) break;
        }
        foreach (var block in output._blocks) await output.WaitAsync(block, clock, ct).ConfigureAwait(false);
        output.SyncClock(clock, ct);
        clock.CompleteAudio(ct);
    }

    public void Dispose()
    {
        if (_device == IntPtr.Zero) return;
        var reset = waveOutReset(_device);
        foreach (var block in _blocks)
        {
            if (block.Prepared && waveOutUnprepareHeader(_device, block.Header, HeaderSize) != 0)
            {
                // Never release memory a driver still owns.
                Trace.TraceWarning("Could not release a Windows PCM buffer (reset={0}).", reset);
                continue;
            }
            block.Free();
        }
        _ = waveOutClose(_device);
        _device = IntPtr.Zero;
    }
}
