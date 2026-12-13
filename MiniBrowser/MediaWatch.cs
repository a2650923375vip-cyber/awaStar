namespace MiniBrowser;

/// <summary>
/// 网页媒体探针：判断"是不是在放音乐"，并把标题/艺人/频谱推给灵动岛。
///
/// 规则：
/// - &lt;audio&gt; 一定算音乐；
/// - &lt;video&gt; 默认算视频（不弹岛），除非它被藏起来或小到看不清（音乐站常用手法：
///   用一个 1×1 的 video 播音频），这时也算音乐；
/// - 优先用 navigator.mediaSession.metadata 拿歌名/艺人（音乐站都会写）；
/// - 频谱用 captureStream() 接 AnalyserNode，取不到（跨域被静音）就报 real:false，
///   由宿主那边画"装饰性"频谱，看起来仍然在动。
/// </summary>
public static class MediaWatch
{
    public const string Script = """
    (function () {
      if (window.__awaMediaProbe) return;
      window.__awaMediaProbe = 1;

      var post = function (payload) {
        try {
          payload.cmd = 'media';
          window.chrome.webview.postMessage(payload);
        } catch (e) { /* 内置页或注入失败时忽略 */ }
      };

      var ctx = null, src = null, analyser = null, buf = null;
      var cur = null;              // 当前认定为音乐的元素
      var watched = new WeakSet();
      var seen = new Set();        // 抓到的元素（可能没插进 DOM，比如 new Audio()）
      var zeroRun = 0, realSpec = false;
      var lastSig = '';
      var pollTimer = null;

      function metaOf(el) {
        var m = (navigator.mediaSession && navigator.mediaSession.metadata) || null;
        var title = (m && m.title) || el.getAttribute('title') || pickText(TITLE_SEL) || document.title || '正在播放';
        var artist = (m && m.artist) || pickText(ARTIST_SEL) || '';
        var album = (m && m.album) || '';
        return {
          title: String(title).slice(0, 80),
          artist: String(artist || album).slice(0, 80)
        };
      }

      // 不是所有站点都写 mediaSession（QQ音乐就不写），退一步读页面上的歌名/歌手节点
      var TITLE_SEL = [
        '.song_name', '.player_music__title', '.player__song-name', '[class*=songname]',
        '[class*=song_name]', '[class*=songName]', '[class*=music-title]', '.ytp-title-link'
      ];
      var ARTIST_SEL = [
        '.singer_name', '.player_music__singer', '[class*=singername]',
        '[class*=singer_name]', '[class*=singerName]', '[class*=artist]'
      ];

      function pickText(sels) {
        for (var i = 0; i < sels.length; i++) {
          try {
            var e = document.querySelector(sels[i]);
            if (!e) continue;
            // 歌名容器里往往混着"播放/添加到歌单/分享"这些按钮文字，切掉尾巴
            var t = String(e.textContent || '')
              .split(/播放|添加到|分享|下载|收藏|评论|更多|\n|\t/)[0]
              .replace(/\s+/g, ' ')
              .trim();
            if (t && t.length <= 60) return t;
          } catch (err) { }
        }
        return '';
      }

      function looksLikeMusic(el) {
        if (!el || !el.tagName) return false;
        if (el.tagName === 'AUDIO') return true;
        if (el.tagName !== 'VIDEO') return false;
        // 视频：只要"能看见"，就当视频，不弹岛
        var r = el.getBoundingClientRect();
        var st = null;
        try { st = getComputedStyle(el); } catch (e) { }
        var hidden = st && (st.display === 'none' || st.visibility === 'hidden' || st.opacity === '0');
        var tiny = (r.width <= 64 || r.height <= 64);
        if (!hidden && !tiny) return false;
        // 藏起来的 video 也可能是"后台播放的音乐"，看有没有歌名
        var m = navigator.mediaSession && navigator.mediaSession.metadata;
        return !!(m && (m.title || m.artist));
      }

      function teardownAnalyser() {
        try { if (src) src.disconnect(); } catch (e) { }
        try { if (ctx) ctx.close(); } catch (e) { }
        src = null; ctx = null; analyser = null; buf = null; zeroRun = 0; realSpec = false;
      }

      function setupAnalyser(el) {
        teardownAnalyser();
        try {
          if (!el.captureStream) return;
          var stream = el.captureStream();
          if (!stream || !stream.getAudioTracks || stream.getAudioTracks().length === 0) return;
          var AC = window.AudioContext || window.webkitAudioContext;
          if (!AC) return;
          ctx = new AC();
          src = ctx.createMediaStreamSource(stream);
          analyser = ctx.createAnalyser();
          analyser.fftSize = 128;
          analyser.smoothingTimeConstant = 0.75;
          src.connect(analyser);
          buf = new Uint8Array(analyser.frequencyBinCount);
        } catch (e) {
          teardownAnalyser();
        }
      }

      function levels(n) {
        if (!analyser) return null;
        try {
          analyser.getByteFrequencyData(buf);
        } catch (e) { return null; }
        // 频率轴按"对数"取样：低音密、高音疏，看起来才像音乐频谱，
        // 而不是一整条只有第一根在跳。
        var bins = buf.length;
        var out = [], sum = 0;
        var lo = Math.log(1), hi = Math.log(bins);
        for (var i = 0; i < n; i++) {
          var a = Math.exp(lo + (hi - lo) * (i / n));
          var b = Math.exp(lo + (hi - lo) * ((i + 1) / n));
          var from = Math.max(0, Math.floor(a));
          var to = Math.min(bins - 1, Math.max(from, Math.ceil(b) - 1));
          var mx = 0;
          for (var j = from; j <= to; j++) {
            var v = buf[j] || 0;
            if (v > mx) mx = v;
          }
          out.push(mx);
          sum += mx;
        }
        if (sum === 0) { zeroRun++; } else { zeroRun = 0; }
        realSpec = zeroRun < 12;      // 连续约 1 秒全 0：判定拿不到真实频谱
        return realSpec ? out : null;
      }

      function stop(reason) {
        cur = null;
        teardownAnalyser();
        if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
        post({ playing: false, isMusic: false, reason: reason || '' });
      }

      function start(el) {
        if (cur === el && pollTimer) return;
        cur = el;
        setupAnalyser(el);
        if (pollTimer) clearInterval(pollTimer);
        pollTimer = setInterval(tick, 120);
        tick(true);
      }

      function tick(force) {
        if (!cur) return;
        if (cur.paused || cur.ended) { stop('paused'); return; }
        var md = metaOf(cur);
        var bars = levels(6);
        // 位置也要上报（进度条要靠它），所以 1 秒一次的节流不能太粗
        var pos = isFinite(cur.currentTime) ? Math.round(cur.currentTime * 10) / 10 : 0;
        var dur = isFinite(cur.duration) && cur.duration > 0 ? Math.round(cur.duration * 10) / 10 : 0;
        var sig = md.title + '|' + md.artist + '|' + (bars ? '1' : '0') + '|' + Math.floor(pos);
        if (!force && sig === lastSig && !bars) return;
        lastSig = sig;
        post({
          playing: true,
          isMusic: true,
          title: md.title,
          artist: md.artist,
          real: !!bars,
          bars: bars || null,
          pos: pos,
          dur: dur
        });
      }

      function consider(el) {
        if (!el || el.paused || el.ended) return;
        if (!looksLikeMusic(el)) return;
        start(el);
      }

      function attach(el) {
        if (!el || watched.has(el)) return;
        watched.add(el);
        seen.add(el);
        var onPlay = function () { consider(el); };
        var onStop = function () { if (cur === el) stop(el.ended ? 'ended' : 'paused'); };
        el.addEventListener('play', onPlay, true);
        el.addEventListener('playing', onPlay, true);
        el.addEventListener('pause', onStop, true);
        el.addEventListener('ended', onStop, true);
        if (!el.paused) consider(el);
      }

      // 关键：QQ音乐 / 网易云这类播放器用的是 `new Audio()`，元素**从不插进 DOM**，
      // querySelectorAll 永远抓不到。所以在 document-created 时就劫持 play()，
      // 谁调起来都能抓住。
      try {
        var proto = HTMLMediaElement.prototype;
        if (!proto.__awaPlayPatched) {
          proto.__awaPlayPatched = true;
          var origPlay = proto.play;
          proto.play = function () {
            try { attach(this); } catch (e) { }
            var r = origPlay.apply(this, arguments);
            var self = this;
            try {
              if (r && r.then) { r.then(function () { consider(self); }, function () { }); }
              else { setTimeout(function () { consider(self); }, 0); }
            } catch (e) { }
            return r;
          };
        }
      } catch (e) { }

      // 还有两种"没有 play() 调用"的情况：
      //   1) new Audio(...) + autoplay 属性；
      //   2) document.createElement('audio') 之后直接设 src 播放。
      // 所以连"创建"也接一下，创建即登记。
      try {
        var OrigAudio = window.Audio;
        if (OrigAudio && !OrigAudio.__awaWrapped) {
          var WrappedAudio = function () {
            var el = new (Function.prototype.bind.apply(OrigAudio, [null].concat([].slice.call(arguments))))();
            try { attach(el); } catch (e) { }
            return el;
          };
          WrappedAudio.__awaWrapped = true;
          window.Audio = WrappedAudio;
        }
      } catch (e) { }

      try {
        var origCreate = document.createElement;
        if (!origCreate.__awaWrapped) {
          var createWrapped = function (tag) {
            var el = origCreate.apply(document, arguments);
            try {
              var t = String(tag || '').toLowerCase();
              if (t === 'audio' || t === 'video') attach(el);
            } catch (e) { }
            return el;
          };
          createWrapped.__awaWrapped = true;
          document.createElement = createWrapped;
        }
      } catch (e) { }

      // 兜底：有些站把元素藏起来、事件又被吞掉，靠 1 秒轮询对一次状态
      setInterval(function () {
        try {
          seen.forEach(function (el) {
            if (!el || el.tagName === undefined) return;
            if (!el.paused && !el.ended) {
              if (!cur) consider(el);
            } else if (cur === el) {
              stop(el.ended ? 'ended' : 'paused');
            }
          });
        } catch (e) { }
      }, 1000);

      function scan() {
        try {
          var list = document.querySelectorAll('audio,video');
          for (var i = 0; i < list.length; i++) attach(list[i]);
        } catch (e) { }
      }

      // 站点动态插进来的 <audio>/<video> 也要能抓到
      try {
        var mo = new MutationObserver(function () { scan(); });
        mo.observe(document.documentElement || document, { childList: true, subtree: true });
      } catch (e) { }

      // mediaSession 变化（切歌）时刷新标题
      try {
        if (navigator.mediaSession) {
          var orig = navigator.mediaSession.setMetadata;
          if (orig) {
            navigator.mediaSession.setMetadata = function (m) {
              var r = orig.call(navigator.mediaSession, m);
              setTimeout(function () { tick(true); }, 60);
              return r;
            };
          }
        }
      } catch (e) { }

      document.addEventListener('DOMContentLoaded', scan, true);
      window.addEventListener('load', scan, true);
      scan();
      setInterval(scan, 2000);
    })();
    """;
}
