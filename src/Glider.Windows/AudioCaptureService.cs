using System.Runtime.InteropServices;
using Glider.Core;

namespace Glider.Windows;

/// <summary>
/// Native Win32 winmm audio capture at Protocol v1 exact format:
/// 24,000 Hz, mono, signed 16-bit PCM little-endian in 40 ms (1,920-byte) buffers.
/// Uses CALLBACK_EVENT + a dedicated pump thread (no callbacks inside waveInProc).
/// </summary>
public sealed class AudioCaptureService : IAudioCaptureService
{
    public const int SampleRate = 24_000;
    public const short Channels = 1;
    public const short BitsPerSample = 16;
    private const int ChunkBytes = 1920; // 40 ms @ 24 kHz mono PCM16 (960 samples * 2 bytes)
    private const int BufferCount = 3;
    private const uint WaveMapper = 0xFFFF_FFFF;
    private const uint CallbackEvent = 0x0005_0000;
    private const uint WhdrDone = 0x0000_0001;

    private readonly object _gate = new();
    private AutoResetEvent? _event;
    private CancellationTokenSource? _cts;
    private Thread? _pumpThread;
    private nint _hWaveIn;
    private GCHandle[]? _pinnedBuffers;
    private byte[][]? _buffers;
    private GCHandle[]? _pinnedHeaders;
    private nint[]? _headerPtrs;
    private List<string> _priorityNames = [];
    private double _smoothedRms;
    private volatile bool _recording;

    public bool IsRecording => _recording;
    public string? ActiveDeviceName { get; private set; }
    public event Action<byte[], double>? ChunkCaptured;
    public event Action<string>? CaptureFailed;

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public nint lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public nuint dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public nint lpNext;
        public nuint reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WAVEINCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint waveInGetDevCapsW(uint uDeviceID, out WAVEINCAPSW pwic, uint cbwic);

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(
        out nint phwi,
        uint uDeviceID,
        ref WAVEFORMATEX pwfx,
        nint dwCallback,
        nint dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(nint hwi, nint pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(nint hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInStop(nint hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(nint hwi);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(nint hwi);

    public static double ComputeNormalizedRms(ReadOnlySpan<byte> pcm16Le)
    {
        var sampleCount = pcm16Le.Length / 2;
        if (sampleCount == 0) return 0;

        double sumSq = 0;
        for (var i = 0; i < sampleCount; i++)
        {
            var lo = pcm16Le[i * 2];
            var hi = (sbyte)pcm16Le[i * 2 + 1];
            short sample = (short)((hi << 8) | lo);
            var norm = sample / 32768.0;
            sumSq += norm * norm;
        }

        var rms = Math.Sqrt(sumSq / sampleCount);
        // Scale conversational speech (~0.02..0.20 RMS) onto 0..1 UI ring dynamic range.
        return Math.Clamp(rms * 5.5, 0.0, 1.0);
    }

    public IReadOnlyList<AudioInputDevice> GetInputDevices()
    {
        var list = new List<AudioInputDevice>();
        var count = waveInGetNumDevs();
        var cb = (uint)Marshal.SizeOf<WAVEINCAPSW>();
        for (uint i = 0; i < count; i++)
        {
            if (waveInGetDevCapsW(i, out var caps, cb) == 0 && !string.IsNullOrWhiteSpace(caps.szPname))
            {
                list.Add(new AudioInputDevice((int)i, caps.szPname.Trim()));
            }
        }
        return list;
    }

    public void SetPreferredDevices(IReadOnlyList<string> priorityNames)
    {
        lock (_gate)
        {
            _priorityNames = priorityNames.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        }
    }

    public static int SelectPreferredDeviceId(IReadOnlyList<AudioInputDevice> devices, IReadOnlyList<string> priorityNames)
    {
        if (devices.Count == 0) return -1;
        foreach (var pref in priorityNames)
        {
            if (string.Equals(pref, PreferencesService.AutoDetectEntry, StringComparison.OrdinalIgnoreCase))
            {
                return -1; // Use Windows default mapper at this priority tier.
            }
            var exact = devices.FirstOrDefault(d => string.Equals(d.Name, pref, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact.DeviceId;
            var partial = devices.FirstOrDefault(d => d.Name.Contains(pref, StringComparison.OrdinalIgnoreCase) || pref.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
            if (partial is not null) return partial.DeviceId;
        }
        return -1;
    }

    public bool TryStart(out string? errorReason)
    {
        lock (_gate)
        {
            if (_recording)
            {
                errorReason = null;
                return true;
            }

            var devices = GetInputDevices();
            if (devices.Count == 0)
            {
                errorReason = "No microphone detected on this PC.";
                return false;
            }

            var chosenId = SelectPreferredDeviceId(devices, _priorityNames);
            var openId = chosenId >= 0 ? (uint)chosenId : WaveMapper;
            ActiveDeviceName = chosenId >= 0
                ? devices.FirstOrDefault(d => d.DeviceId == chosenId)?.Name
                : devices[0].Name;

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = (ushort)Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = (ushort)BitsPerSample,
                nBlockAlign = (ushort)(Channels * (BitsPerSample / 8)),
                nAvgBytesPerSec = (uint)(SampleRate * Channels * (BitsPerSample / 8)),
                cbSize = 0
            };

            var evt = new AutoResetEvent(false);
            var mm = waveInOpen(out var hwi, openId, ref fmt, evt.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent);
            if ((mm != 0 || hwi == 0) && openId != WaveMapper)
            {
                // Fallback automatically to Windows default mapper if preferred headset disconnected mid-flight.
                mm = waveInOpen(out hwi, WaveMapper, ref fmt, evt.SafeWaitHandle.DangerousGetHandle(), 0, CallbackEvent);
                ActiveDeviceName = devices[0].Name;
            }
            if (mm != 0 || hwi == 0)
            {
                evt.Dispose();
                errorReason = $"Unable to open microphone (winmm error {mm}).";
                return false;
            }

            try
            {
                var bufs = new byte[BufferCount][];
                var pinBufs = new GCHandle[BufferCount];
                var hdrPtrs = new nint[BufferCount];
                var pinHdrs = new GCHandle[BufferCount];
                var hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();

                for (var i = 0; i < BufferCount; i++)
                {
                    bufs[i] = new byte[ChunkBytes];
                    pinBufs[i] = GCHandle.Alloc(bufs[i], GCHandleType.Pinned);
                    var hdr = new WAVEHDR
                    {
                        lpData = pinBufs[i].AddrOfPinnedObject(),
                        dwBufferLength = ChunkBytes
                    };
                    hdrPtrs[i] = Marshal.AllocHGlobal((int)hdrSize);
                    Marshal.StructureToPtr(hdr, hdrPtrs[i], false);
                    var prep = waveInPrepareHeader(hwi, hdrPtrs[i], hdrSize);
                    var add = prep == 0 ? waveInAddBuffer(hwi, hdrPtrs[i], hdrSize) : prep;
                    if (add != 0)
                    {
                        throw new InvalidOperationException($"Audio buffer queue failed (winmm error {add}).");
                    }
                }

                var startRes = waveInStart(hwi);
                if (startRes != 0)
                {
                    throw new InvalidOperationException($"Audio capture start failed (winmm error {startRes}).");
                }

                _event = evt;
                _hWaveIn = hwi;
                _buffers = bufs;
                _pinnedBuffers = pinBufs;
                _headerPtrs = hdrPtrs;
                _pinnedHeaders = pinHdrs;
                _smoothedRms = 0;
                _cts = new CancellationTokenSource();
                _recording = true;
                var token = _cts.Token;
                _pumpThread = new Thread(() => PumpAudioLoop(token)) { IsBackground = true, Name = "GliderAudioIn" };
                _pumpThread.Start();

                errorReason = null;
                return true;
            }
            catch (Exception ex)
            {
                CleanupDevice(hwi, evt);
                errorReason = ex.Message;
                return false;
            }
        }
    }

    private void PumpAudioLoop(CancellationToken ct)
    {
        var hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
        try
        {
            while (!ct.IsCancellationRequested && _recording)
            {
                var evt = _event;
                if (evt is null) break;
                evt.WaitOne(80);
                if (ct.IsCancellationRequested || !_recording) break;

                nint hwi;
                nint[]? hdrPtrs;
                byte[][]? bufs;
                lock (_gate)
                {
                    if (!_recording || _hWaveIn == 0 || _headerPtrs is null || _buffers is null) break;
                    hwi = _hWaveIn;
                    hdrPtrs = _headerPtrs;
                    bufs = _buffers;
                }

                for (var i = 0; i < hdrPtrs.Length; i++)
                {
                    var hdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtrs[i]);
                    if ((hdr.dwFlags & WhdrDone) == 0) continue;

                    var recorded = (int)Math.Min(hdr.dwBytesRecorded, bufs[i].Length);
                    if (recorded >= 2)
                    {
                        recorded -= recorded % 2;
                        var chunk = new byte[recorded];
                        Buffer.BlockCopy(bufs[i], 0, chunk, 0, recorded);
                        var rawRms = ComputeNormalizedRms(chunk);
                        _smoothedRms = _smoothedRms * 0.55 + rawRms * 0.45;
                        ChunkCaptured?.Invoke(chunk, _smoothedRms);
                    }

                    // Re-queue header while still recording.
                    if (_recording && !ct.IsCancellationRequested)
                    {
                        var mm = waveInAddBuffer(hwi, hdrPtrs[i], hdrSize);
                        if (mm != 0)
                        {
                            CaptureFailed?.Invoke($"Microphone disconnected or stopped (error {mm}).");
                            return;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (_recording) CaptureFailed?.Invoke(ex.Message);
        }
    }

    public void Stop()
    {
        Thread? joinThread = null;
        lock (_gate)
        {
            if (!_recording && _hWaveIn == 0) return;
            _recording = false;
            _cts?.Cancel();
            try { _event?.Set(); } catch { }
            joinThread = _pumpThread;
            _pumpThread = null;
        }

        if (joinThread is not null && joinThread != Thread.CurrentThread)
        {
            joinThread.Join(500);
        }

        lock (_gate)
        {
            CleanupDevice(_hWaveIn, _event);
            _hWaveIn = 0;
            _event = null;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void CleanupDevice(nint hwi, AutoResetEvent? evt)
    {
        if (hwi != 0)
        {
            try { _ = waveInStop(hwi); } catch { }
            try { _ = waveInReset(hwi); } catch { }

            if (_headerPtrs is not null)
            {
                var hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                foreach (var ptr in _headerPtrs)
                {
                    if (ptr != 0)
                    {
                        try { _ = waveInUnprepareHeader(hwi, ptr, hdrSize); } catch { }
                        Marshal.FreeHGlobal(ptr);
                    }
                }
                _headerPtrs = null;
            }

            try { _ = waveInClose(hwi); } catch { }
        }

        if (_pinnedHeaders is not null)
        {
            foreach (var h in _pinnedHeaders) if (h.IsAllocated) h.Free();
            _pinnedHeaders = null;
        }

        if (_pinnedBuffers is not null)
        {
            foreach (var h in _pinnedBuffers) if (h.IsAllocated) h.Free();
            _pinnedBuffers = null;
        }
        _buffers = null;

        try { evt?.Dispose(); } catch { }
    }

    public void Dispose() => Stop();
}
