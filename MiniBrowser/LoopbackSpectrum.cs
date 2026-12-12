using System;
using NAudio.Dsp;
using NAudio.Wave;

namespace MiniBrowser;

/// <summary>
/// 系统回环采集（WASAPI loopback）→ FFT → 6 段频谱。
///
/// 为什么需要它：像 QQ 音乐 ryqq_v2/player 这类页面，声音不走页面里的任何
/// audio/video/AudioContext，页面上拿不到 PCM，只能在系统输出端"旁听"。
/// 这样频谱和真实听到的音乐是对得上的。
/// </summary>
public sealed class LoopbackSpectrum : IDisposable
{
    private const int FftBits = 10;                 // 1024 点
    private const int FftSize = 1 << FftBits;       // 1024
    private const int BandCount = 6;

    private readonly object _gate = new();
    private readonly float[] _bands = new float[BandCount];
    private readonly float[] _samples = new float[FftSize];
    private int _fill;
    private DateTime _lastAt = DateTime.MinValue;

    private WasapiLoopbackCapture? _capture;
    private bool _failed;

    public bool IsRunning => _capture is not null;

    /// <summary>频谱是否新鲜（0.6 秒内更新过）。暂停音乐时回环就没有声音，这里会变 stale。</summary>
    public bool HasFreshData => (DateTime.UtcNow - _lastAt).TotalMilliseconds < 600;

    public void Start()
    {
        if (_capture is not null || _failed)
        {
            return;
        }

        try
        {
            _capture = new WasapiLoopbackCapture();
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += (_, _) => { };
            _capture.StartRecording();
        }
        catch
        {
            // 没有输出设备 / 被占用：退化为合成频谱
            _failed = true;
            try { _capture?.Dispose(); } catch { }
            _capture = null;
        }
    }

    public void Stop()
    {
        var cap = _capture;
        _capture = null;
        if (cap is null)
        {
            return;
        }

        try { cap.StopRecording(); } catch { }
        try { cap.Dispose(); } catch { }
        lock (_gate)
        {
            Array.Clear(_bands);
            _fill = 0;
            _lastAt = DateTime.MinValue;
        }
    }

    public bool TryRead(float[] dst)
    {
        if (!HasFreshData)
        {
            return false;
        }

        lock (_gate)
        {
            for (int i = 0; i < dst.Length && i < BandCount; i++)
            {
                dst[i] = _bands[i];
            }
        }

        return true;
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        var fmt = _capture?.WaveFormat;
        if (fmt is null || fmt.BitsPerSample != 32)
        {
            return;
        }

        int ch = Math.Max(1, fmt.Channels);
        int frames = e.BytesRecorded / 4 / ch;
        var src = e.Buffer;

        lock (_gate)
        {
            for (int f = 0; f < frames; f++)
            {
                float sum = 0;
                for (int c = 0; c < ch; c++)
                {
                    int off = (f * ch + c) * 4;
                    sum += BitConverter.ToSingle(src, off);
                }

                _samples[_fill++] = sum / ch;
                if (_fill >= FftSize)
                {
                    Analyse();
                    _fill = 0;
                }
            }
        }
    }

    /// <summary>对当前 1024 点做 FFT，压成 6 个对数频段（调用方已持锁）。</summary>
    private void Analyse()
    {
        var complex = new Complex[FftSize];
        for (int i = 0; i < FftSize; i++)
        {
            // Hann 窗，减少泄漏
            double w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FftSize - 1));
            complex[i].X = (float)(_samples[i] * w);
            complex[i].Y = 0;
        }

        FastFourierTransform.FFT(true, FftBits, complex);

        // 对数分段：低频窄、高频宽
        var band = new float[BandCount];
        int half = FftSize / 2;
        double lo = Math.Log(1), hi = Math.Log(half);
        for (int b = 0; b < BandCount; b++)
        {
            int from = (int)Math.Exp(lo + (hi - lo) * b / BandCount);
            int to = (int)Math.Exp(lo + (hi - lo) * (b + 1) / BandCount);
            from = Math.Max(1, from);
            to = Math.Min(half - 1, Math.Max(from, to));

            float mx = 0;
            for (int k = from; k <= to; k++)
            {
                float mag = (float)Math.Sqrt(complex[k].X * complex[k].X + complex[k].Y * complex[k].Y);
                if (mag > mx) mx = mag;
            }

            // 压缩动态范围：对数刻度 + 归一化，肉眼看起来才像"跳动的频谱"
            double db = 20 * Math.Log10(mx + 1e-9);
            double norm = (db + 70) / 70;            // -70dB..0dB → 0..1
            band[b] = (float)Math.Clamp(norm, 0, 1);
        }

        for (int b = 0; b < BandCount; b++)
        {
            // 上升快、下落慢，看起来更"跟手"
            _bands[b] = band[b] > _bands[b]
                ? _bands[b] + (band[b] - _bands[b]) * 0.75f
                : _bands[b] + (band[b] - _bands[b]) * 0.35f;
        }

        _lastAt = DateTime.UtcNow;
    }

    public void Dispose()
    {
        Stop();
    }
}
