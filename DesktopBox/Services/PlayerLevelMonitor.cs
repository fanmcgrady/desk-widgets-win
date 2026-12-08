using System.Diagnostics;

namespace DesktopBox.Services;

internal sealed class PlayerLevelMonitor
{
    private readonly double[] _levels = new double[SpectrumBands.Count];
    private readonly object _gate = new();
    private volatile bool _stopping;

    public PlayerLevelMonitor(string source)
    {
        var thread = new Thread(() => Sample(source)) { IsBackground = true, Name = "DeskWidgets audio sessions" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public void Stop() => _stopping = true;

    public void Read(Span<double> levels)
    {
        lock (_gate)
            _levels.AsSpan().CopyTo(levels);
    }

    private void Sample(string source)
    {
        var clock = Stopwatch.StartNew();
        var refreshAt = TimeSpan.Zero;
        PlayerAudioPeak? meter = null;
        PlayerSpectrum? spectrum = null;
        Span<double> levels = stackalloc double[SpectrumBands.Count];
        try
        {
            while (!_stopping)
            {
                var refresh = clock.Elapsed >= refreshAt;
                if (refresh)
                {
                    refreshAt = clock.Elapsed.Add(TimeSpan.FromSeconds(5));
                    meter?.Dispose();
                    meter = PlayerAudioPeak.Open(source);
                }
                uint pid = 0;
                var peak = meter?.Read(out pid) ?? 0;
                if (refresh && (spectrum?.ProcessId != pid || spectrum?.Finished == true))
                {
                    spectrum?.Stop();
                    spectrum = pid == 0 ? null : new PlayerSpectrum(pid);
                }
                if (spectrum?.TryRead(levels) != true)
                    levels.Fill(Math.Pow(Math.Clamp(peak, 0, 1), .8));
                lock (_gate)
                    levels.CopyTo(_levels);

                Thread.Sleep(33);
            }
        }
        catch (System.Runtime.InteropServices.COMException) { }
        finally
        {
            spectrum?.Stop();
            meter?.Dispose();
        }
    }
}
