#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static WindowsAudioRouter;

/// <summary>Owns a Windows capture endpoint and PCM ring on a worker without calling Unity APIs.</summary>
internal sealed class WindowsMicrophoneCapture : MicrophoneCapture
{
    private const int CaptureFlow = 1;
    private const int ActiveDevice = 1;
    private const int ComContextAll = 23;
    private const uint AutoConvertPcm = 0x80000000;
    private const uint DefaultResamplerQuality = 0x08000000;
    private const uint SilentPacket = 0x2;
    private const long DriverBufferDuration = 2000000; // 200 ms in 100 ns units

    // Closing a device can take time. Do not open a replacement until the old handle is released.
    private static readonly SemaphoreSlim StreamLease = new SemaphoreSlim(1, 1);
    private readonly object ringLock = new object();
    private readonly string deviceName;
    private short[] ring;
    private long writtenFrames;
    private volatile bool stopRequested;
    private volatile bool finished;
    private volatile string error;

    internal static bool DriverInUse => StreamLease.CurrentCount == 0;

    internal WindowsMicrophoneCapture(string deviceName, int bufferSeconds, int sampleRate)
    {
        this.deviceName = deviceName;
        SampleRate = sampleRate;
        Frames = checked(bufferSeconds * sampleRate);
        var worker = new Thread(Run) { IsBackground = true, Name = "Windows microphone capture" };
        worker.Start();
    }

    internal override int Frames { get; }
    internal override int Channels => 1;
    internal override int SampleRate { get; }
    internal override int Position => (int)(Interlocked.Read(ref writtenFrames) % Frames);
    internal override bool IsRecording => !stopRequested && !finished;
    internal override string Error => error;

    public override void Dispose() => stopRequested = true;

    internal override bool Read(float[] samples, int startFrame)
    {
        if (!Monitor.TryEnter(ringLock)) return false;
        try
        {
            if (ring == null) return false;
            int frame = startFrame;
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = ring[frame] / 32768f;
                if (++frame == Frames) frame = 0;
            }
            return true;
        }
        finally { Monitor.Exit(ringLock); }
    }

    internal override Task<byte[]> EncodeTurnAsync(int startFrame, int frameCount)
    {
        long cursor = Interlocked.Read(ref writtenFrames);
        int endPosition = (startFrame + frameCount) % Frames;
        int advanceSinceTurn = ((int)(cursor % Frames) - endPosition + Frames) % Frames;
        long firstFrame = cursor - advanceSinceTurn - frameCount;
        return Task.Run(() =>
        {
            var samples = new short[frameCount];
            int first = Math.Min(frameCount, Frames - startFrame);
            lock (ringLock)
            {
                if (writtenFrames - firstFrame > Frames)
                    throw new InvalidOperationException("Microphone samples were overwritten before they could be copied.");
                Array.Copy(ring, startFrame, samples, 0, first);
                Array.Copy(ring, 0, samples, first, frameCount - first);
            }
            return SavWav.EncodeMonoPcm16(samples, SampleRate);
        });
    }

    private void Run()
    {
        bool ownsStream = false;
        try
        {
            while (!stopRequested && !(ownsStream = StreamLease.Wait(25))) { }
            if (stopRequested) return;

            Check(CoInitializeEx(IntPtr.Zero, 0), "Initialize microphone COM thread");
            try { Capture(); }
            finally { CoUninitialize(); }
        }
        catch (Exception ex)
        {
            error = $"{ex.Message} (0x{ex.HResult:X8})";
        }
        finally
        {
            if (ownsStream) StreamLease.Release();
            finished = true;
        }
    }

    private void Capture()
    {
        IMMDevice endpoint = null;
        IAudioClient client = null;
        IAudioCaptureClient packets = null;
        bool started = false;
        try
        {
            endpoint = FindEndpoint(deviceName);
            if (stopRequested) return;
            Guid clientId = typeof(IAudioClient).GUID;
            Check(endpoint.Activate(ref clientId, ComContextAll, IntPtr.Zero, out IntPtr clientPointer), "Activate microphone");
            client = GetInterface<IAudioClient>(clientPointer);

            var format = new WaveFormat
            {
                FormatTag = 1, // PCM
                Channels = 1,
                SamplesPerSecond = (uint)SampleRate,
                AverageBytesPerSecond = (uint)SampleRate * sizeof(short),
                BlockAlign = sizeof(short),
                BitsPerSample = 16
            };
            Check(client.Initialize(0, AutoConvertPcm | DefaultResamplerQuality, DriverBufferDuration, 0,
                ref format, IntPtr.Zero), "Configure microphone");
            if (stopRequested) return;
            Guid captureId = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(ref captureId, out IntPtr packetPointer), "Get microphone capture service");
            packets = GetInterface<IAudioCaptureClient>(packetPointer);

            lock (ringLock) ring = new short[Frames];
            if (stopRequested) return;
            Check(client.Start(), "Start microphone");
            started = true;

            while (!stopRequested)
            {
                Check(packets.GetNextPacketSize(out uint pendingFrames), "Check microphone packets");
                while (pendingFrames > 0 && !stopRequested)
                {
                    Check(packets.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _), "Read microphone packet");
                    try { WritePacket(data, (int)frames, (flags & SilentPacket) != 0); }
                    finally { Check(packets.ReleaseBuffer(frames), "Release microphone packet"); }
                    Check(packets.GetNextPacketSize(out pendingFrames), "Check microphone packets");
                }
                if (!stopRequested) Thread.Sleep(10);
            }
        }
        finally
        {
            try { if (started) client.Stop(); }
            finally
            {
                Release(packets);
                Release(client);
                Release(endpoint);
            }
        }
    }

    private void WritePacket(IntPtr data, int frames, bool silent)
    {
        if (frames == 0) return;
        if (frames > Frames) throw new InvalidOperationException("Microphone packet exceeds the capture buffer.");
        lock (ringLock)
        {
            int start = (int)(writtenFrames % Frames);
            int first = Math.Min(frames, Frames - start);
            int remaining = frames - first;
            if (silent)
            {
                Array.Clear(ring, start, first);
                if (remaining > 0) Array.Clear(ring, 0, remaining);
            }
            else
            {
                Marshal.Copy(data, ring, start, first);
                if (remaining > 0) Marshal.Copy(IntPtr.Add(data, first * sizeof(short)), ring, 0, remaining);
            }
            Interlocked.Add(ref writtenFrames, frames);
        }
    }

    private static IMMDevice FindEndpoint(string requestedName)
    {
        IMMDeviceEnumerator enumerator = null;
        IMMDeviceCollection devices = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            Check(enumerator.EnumAudioEndpoints(CaptureFlow, ActiveDevice, out devices), "List Windows microphones");
            Check(devices.GetCount(out uint count), "Count Windows microphones");
            for (uint i = 0; i < count; i++)
            {
                IMMDevice candidate = null;
                try
                {
                    if (devices.Item(i, out candidate) < 0 || candidate == null) continue;
                    if (!string.Equals(Name(candidate), requestedName, StringComparison.OrdinalIgnoreCase)) continue;
                    var match = candidate;
                    candidate = null;
                    return match;
                }
                catch (COMException) { /* A device can be unplugged while enumerating. */ }
                finally { Release(candidate); }
            }
            throw new InvalidOperationException($"Windows could not find the selected microphone '{requestedName}'.");
        }
        finally
        {
            Release(devices);
            Release(enumerator);
        }
    }

    private static T GetInterface<T>(IntPtr pointer) where T : class
    {
        try { return (T)Marshal.GetObjectForIUnknown(pointer); }
        finally { Marshal.Release(pointer); }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        internal ushort FormatTag;
        internal ushort Channels;
        internal uint SamplesPerSecond;
        internal uint AverageBytesPerSecond;
        internal ushort BlockAlign;
        internal ushort BitsPerSample;
        internal ushort ExtraSize;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long period, ref WaveFormat format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int mode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid id, out IntPtr service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong counterPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
#endif
