using System.Numerics;

namespace DesktopBox.Services;

internal sealed class SpectrumBands
{
    public const int Count = 6;
    public const int SampleRate = 44100;
    private const int WindowSize = 2048;
    private static readonly int[] Edges = [43, 150, 350, 850, 2100, 5200, 12000];
    private static readonly double[] Window = Enumerable.Range(0, WindowSize)
        .Select(i => .5 - .5 * Math.Cos(2 * Math.PI * i / (WindowSize - 1))).ToArray();
    private readonly double[] _samples = new double[WindowSize];
    private readonly Complex[] _work = new Complex[WindowSize];
    private int _write;

    public void Add(short[]? pcm, int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            _samples[_write] = pcm is null ? 0 : (pcm[2 * i] + pcm[2 * i + 1]) / 65536.0;
            _write = (_write + 1) % WindowSize;
        }
    }

    public void Fill(double[] levels)
    {
        for (int i = 0, reversed = 0; i < WindowSize; i++)
        {
            _work[reversed] = _samples[(_write + i) % WindowSize] * Window[i];
            var step = WindowSize >> 1;
            for (; step > 0 && (reversed & step) != 0; step >>= 1)
                reversed ^= step;
            reversed ^= step;
        }

        for (var width = 2; width <= WindowSize; width *= 2)
        {
            var half = width / 2;
            var rotation = Complex.FromPolarCoordinates(1, -2 * Math.PI / width);
            for (var block = 0; block < WindowSize; block += width)
            {
                var phase = Complex.One;
                for (var i = block; i < block + half; i++)
                {
                    var low = _work[i];
                    var high = phase * _work[i + half];
                    _work[i] = low + high;
                    _work[i + half] = low - high;
                    phase *= rotation;
                }
            }
        }

        for (var band = 0; band < Count; band++)
        {
            var start = (int)Math.Ceiling(Edges[band] * WindowSize / (double)SampleRate);
            var end = (int)Math.Ceiling(Edges[band + 1] * WindowSize / (double)SampleRate);
            double energy = 0;
            for (var bin = start; bin < end; bin++)
            {
                var value = _work[bin];
                energy += value.Real * value.Real + value.Imaginary * value.Imaginary;
            }
            var amplitude = Math.Sqrt(energy) / (WindowSize * .30);
            levels[band] = Math.Clamp((20 * Math.Log10(Math.Max(amplitude, 1e-6)) + 59) / 51, 0, 1);
        }
    }
}
