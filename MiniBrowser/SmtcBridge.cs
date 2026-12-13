using System;
using System.Threading;
using Windows.Media.Control;

namespace MiniBrowser;

/// <summary>
/// 系统媒体会话（SMTC）读取器。
///
/// 为什么需要它：像 QQ音乐 `y.qq.com/n/ryqq_v2/player` 这种页面，
/// 实测 DOM 里 audio=0 / video=0 / iframe=0 / shadowRoot=0 / mediaSession 为空，
/// 声音由站点自己的播放通道输出、控制条是 Windows 的媒体浮层 —— 页面里根本没有可抓的状态。
/// 这时唯一可靠的来源就是系统媒体会话。
/// </summary>
internal static class SmtcBridge
{
    public static volatile string Title = "";
    public static volatile string Artist = "";
    public static volatile bool Playing;
    public static volatile bool Has;

    public static double Pos;
    public static double Dur;
    private static long _posTick;

    private static Timer? _timer;
    private static int _busy;
    private static int _logTick;

    public static void Start()
    {
        if (_timer != null)
        {
            return;
        }

        // 1 秒一轮；首次延迟 800ms 让播放器先起来
        _timer = new Timer(_ => Poll(), null, 800, 1000);
    }

    public static void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        Has = false;
        Playing = false;
        Title = "";
        Artist = "";
    }

    /// <summary>按时间戳外推当前位置（SMTC 的 Position 只在状态变化时刷新）。</summary>
    public static double CurrentPos()
    {
        if (!Playing)
        {
            return Pos;
        }

        var dt = (Environment.TickCount64 - _posTick) / 1000.0;
        var p = Pos + Math.Clamp(dt, 0, 5);
        return Dur > 0 ? Math.Min(p, Dur) : p;
    }

    private static void Poll()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            var mgr = GlobalSystemMediaTransportControlsSessionManager
                .RequestAsync().AsTask().GetAwaiter().GetResult();

            var session = mgr?.GetCurrentSession();
            if (session == null)
            {
                Has = false;
                Playing = false;
                return;
            }

            var props = session.TryGetMediaPropertiesAsync().AsTask().GetAwaiter().GetResult();
            var info = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            var title = props?.Title ?? "";
            if (string.IsNullOrWhiteSpace(title))
            {
                Has = false;
                return;
            }

            Title = title.Trim();
            Artist = (props?.Artist ?? "").Trim();
            Playing = info?.PlaybackStatus
                      == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            Pos = timeline?.Position.TotalSeconds ?? 0;
            Dur = timeline?.EndTime.TotalSeconds ?? 0;
            _posTick = Environment.TickCount64;
            Has = true;
        }
        catch
        {
            Has = false;
            Playing = false;
        }
        finally
        {
            if (++_logTick % 5 == 1)
            {
                try
                {
                    var dir = System.IO.Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "awaStar");
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(dir, "smtc.log"),
                        $"{DateTime.Now:HH:mm:ss} has={Has} playing={Playing} title={Title} artist={Artist}\n");
                }
                catch
                {
                    // 日志失败不影响主流程
                }
            }

            Interlocked.Exchange(ref _busy, 0);
        }
    }
}
