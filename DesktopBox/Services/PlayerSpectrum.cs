using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopBox.Services;

internal sealed class PlayerSpectrum
{
    private readonly object _levelsLock = new();
    private readonly double[] _levels = new double[SpectrumBands.Count];
    private bool _receivedAudio;
    private volatile bool _stopping;
    private volatile bool _finished;

    public uint ProcessId { get; }
    public bool Finished => _finished;

    public PlayerSpectrum(uint pid)
    {
        ProcessId = pid;
        var thread = new Thread(Run) { IsBackground = true, Name = "DeskWidgets audio spectrum" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Stop() => _stopping = true;

    public bool TryRead(Span<double> destination)
    {
        lock (_levelsLock)
        {
            if (!_receivedAudio || _finished)
                return false;
            _levels.AsSpan().CopyTo(destination);
            return true;
        }
    }

    private void Run()
    {
        IAudioClient? audio = null;
        IAudioCapture? capture = null;
        try
        {
            audio = Activate(ProcessId);
            if (audio is null || _stopping)
                return;
            using var ready = new AutoResetEvent(false);
            var format = new WaveFormat
            {
                Tag = 1, Channels = 2, SamplesPerSecond = SpectrumBands.SampleRate,
                BytesPerSecond = SpectrumBands.SampleRate * 4, BlockAlignment = 4, BitsPerSample = 16
            };
            // Shared render loopback, event notification and automatic PCM format conversion.
            Marshal.ThrowExceptionForHR(audio.Initialize(0, 0x80060000, 0, 0, ref format, IntPtr.Zero));
            Marshal.ThrowExceptionForHR(audio.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
            var iid = typeof(IAudioCapture).GUID;
            Marshal.ThrowExceptionForHR(audio.GetService(ref iid, out capture));
            Marshal.ThrowExceptionForHR(audio.Start());
            try { ReadPackets(capture, ready); }
            finally { audio.Stop(); }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or TimeoutException or EntryPointNotFoundException) { }
        finally
        {
            if (capture is not null) Marshal.ReleaseComObject(capture);
            if (audio is not null) Marshal.ReleaseComObject(audio);
            _finished = true;
        }
    }

    private void ReadPackets(IAudioCapture capture, AutoResetEvent ready)
    {
        var bands = new SpectrumBands();
        var analysis = new double[SpectrumBands.Count];
        var pcm = new short[4096];
        var clock = Stopwatch.StartNew();
        var lastAnalysis = TimeSpan.Zero;
        var lastPacket = TimeSpan.Zero;
        var hadPacket = false;
        var silent = true;

        while (!_stopping)
        {
            ready.WaitOne(35);
            while (!_stopping && capture.GetNextPacketSize(out var pending) == 0 && pending > 0)
            {
                Marshal.ThrowExceptionForHR(capture.GetBuffer(out var data, out var frames, out var flags, out _, out _));
                if (frames == 0)
                    break;
                try
                {
                    if ((flags & 2) != 0 || data == IntPtr.Zero)
                        bands.Add(null, frames);
                    else
                    {
                        if (pcm.Length < frames * 2)
                            pcm = new short[frames * 2];
                        Marshal.Copy(data, pcm, 0, frames * 2);
                        bands.Add(pcm, frames);
                    }
                    lastPacket = clock.Elapsed;
                    hadPacket = true;
                }
                finally { capture.ReleaseBuffer(frames); }
            }
            Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out _));

            var now = clock.Elapsed;
            if (now - lastAnalysis < TimeSpan.FromMilliseconds(29))
                continue;
            lastAnalysis = now;
            if (hadPacket)
                bands.Fill(analysis);
            else if (silent || now - lastPacket < TimeSpan.FromMilliseconds(90))
                continue;
            else
                Array.Clear(analysis);

            lock (_levelsLock)
            {
                _receivedAudio |= analysis.Any(value => value > 0);
                analysis.CopyTo(_levels, 0);
            }
            silent = !hadPacket;
            hadPacket = false;
        }
    }

    private static IAudioClient? Activate(uint pid)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
            return null;

        var payload = Marshal.AllocHGlobal(12);
        var variant = Marshal.AllocHGlobal(Marshal.SizeOf<BlobVariant>());
        IActivationOperation? operation = null;
        try
        {
            Marshal.WriteInt32(payload, 0, 1);
            Marshal.WriteInt32(payload, 4, (int)pid);
            Marshal.WriteInt32(payload, 8, 0); // Include the selected process and its children.
            Marshal.StructureToPtr(new BlobVariant { Type = 65, Size = 12, Data = payload }, variant, false);
            var callback = new Completion();
            var iid = typeof(IAudioClient).GUID;
            Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, variant,
                callback, out operation));
            return callback.Result.Task.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        }
        finally
        {
            if (operation is not null) Marshal.ReleaseComObject(operation);
            Marshal.FreeHGlobal(variant);
            Marshal.FreeHGlobal(payload);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlobVariant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public uint Size;
        public IntPtr Data;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort Tag, Channels;
        public int SamplesPerSecond, BytesPerSecond;
        public ushort BlockAlignment, BitsPerSample, ExtraSize;
    }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Completion : IActivationCompletion, IAgileObject
    {
        public readonly TaskCompletionSource<IAudioClient?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ActivateCompleted(IActivationOperation operation)
        {
            var status = operation.GetActivateResult(out var activationResult, out var client);
            Result.TrySetResult(status >= 0 && activationResult >= 0 ? client as IAudioClient : null);
            return 0;
        }
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivationCompletion
    {
        [PreserveSig] int ActivateCompleted(IActivationOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivationOperation
    {
        [PreserveSig] int GetActivateResult(out int status, [MarshalAs(UnmanagedType.IUnknown)] out object client);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long period, ref WaveFormat format, IntPtr sessionId);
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
        [PreserveSig] int GetService(ref Guid iid, out IAudioCapture capture);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCapture
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out uint flags, out ulong position, out ulong counter);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ActivateAudioInterfaceAsync(string device, ref Guid iid, IntPtr parameters,
        IActivationCompletion completion, out IActivationOperation operation);
}
