using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopBox.Services;

internal sealed class PlayerAudioPeak : IDisposable
{
    private readonly List<(uint Pid, IMeter Meter)> _meters = [];

    public static PlayerAudioPeak Open(string source)
    {
        var result = new PlayerAudioPeak();
        IDeviceEnumerator? enumerator = null;
        IDeviceCollection? devices = null;
        try
        {
            enumerator = (IDeviceEnumerator)new DeviceEnumerator();
            // eRender, DEVICE_STATE_ACTIVE.
            if (enumerator.EnumAudioEndpoints(0, 1, out devices) < 0 || devices.GetCount(out var count) < 0)
                return result;

            var matches = new Dictionary<uint, bool>();
            for (uint i = 0; i < count; i++)
            {
                if (devices.Item(i, out var device) < 0)
                    continue;
                try { result.AddDeviceSessions(device, source, matches); }
                finally { Release(device); }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { }
        finally
        {
            Release(devices);
            Release(enumerator);
        }

        return result;
    }

    private void AddDeviceSessions(IDevice device, string source, Dictionary<uint, bool> matches)
    {
        ISessionManager? manager = null;
        ISessionEnumerator? sessions = null;
        try
        {
            var iid = typeof(ISessionManager).GUID;
            if (device.Activate(ref iid, 1, IntPtr.Zero, out manager) < 0 ||
                manager.GetSessionEnumerator(out sessions) < 0 || sessions.GetCount(out var count) < 0)
                return;

            for (var i = 0; i < count; i++)
            {
                if (sessions.GetSession(i, out var session) < 0)
                    continue;
                var kept = false;
                try
                {
                    if (session is not ISessionControl control || control.GetProcessId(out var pid) != 0 || pid == 0)
                        continue;
                    if (!matches.TryGetValue(pid, out var match))
                        matches[pid] = match = MatchesPlayer(pid, source);
                    if (!match || session is not IMeter meter)
                        continue;
                    _meters.Add((pid, meter));
                    kept = true;
                }
                finally
                {
                    if (!kept)
                        Release(session);
                }
            }
        }
        finally
        {
            Release(sessions);
            Release(manager);
        }
    }

    private static bool MatchesPlayer(uint pid, string source)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            var executable = string.Equals(source, "汽水音乐", StringComparison.OrdinalIgnoreCase)
                ? "SodaMusic" : Path.GetFileNameWithoutExtension(source);
            if (string.Equals(process.ProcessName, executable, StringComparison.OrdinalIgnoreCase))
                return true;

            var appId = new StringBuilder(512);
            var size = (uint)appId.Capacity;
            return GetApplicationUserModelId(process.SafeHandle, ref size, appId) == 0 &&
                string.Equals(source, appId.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public float Read()
        => Read(out _);

    public float Read(out uint processId)
    {
        processId = 0;
        float peak = 0;
        foreach (var (pid, meter) in _meters)
            if (meter.GetPeakValue(out var value) >= 0)
            {
                if (processId == 0 || value > peak)
                    processId = pid;
                peak = Math.Max(peak, value);
            }
        return peak;
    }

    public void Dispose()
    {
        foreach (var (_, meter) in _meters)
            Release(meter);
        _meters.Clear();
    }

    private static void Release(object? value)
    {
        if (value is not null)
            Marshal.ReleaseComObject(value);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        ref uint length, StringBuilder applicationUserModelId);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        [PreserveSig] int Activate(ref Guid interfaceId, uint classContext, IntPtr activationParameters, out ISessionManager manager);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionManager
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionId, uint flags, out IntPtr session);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionId, uint flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out ISessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISessionControl
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid group);
        [PreserveSig] int SetGroupingParam(ref Guid group, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr notifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr notifications);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMeter
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}
