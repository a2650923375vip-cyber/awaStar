using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MiniBrowser;

/// <summary>一个被持久化的标签：只存"地址 + 标题"，不存页面内容。</summary>
public sealed class SessionTab
{
    public string Url { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
}

/// <summary>整个会话快照。</summary>
public sealed class SessionState
{
    public List<SessionTab> Tabs { get; set; } = new();

    /// <summary>关闭时选中的标签下标。</summary>
    public int ActiveIndex { get; set; }

    /// <summary>
    /// true = 这份快照是"正常退出"时写的，下次启动直接忽略并干净启动。
    /// false = 进程是在运行中被杀的（崩溃、任务管理器、断电），下次启动值得问一句。
    /// </summary>
    public bool CleanExit { get; set; }
}

/// <summary>
/// 会话落盘。文件位置：%LOCALAPPDATA%\MiniBrowser\session.json。
/// 写入用临时文件 + 替换，避免进程中途被杀导致文件截断。
/// 读写失败一律吞掉：会话恢复失败只影响体验，绝不能让浏览器启动不了。
/// </summary>
internal static class SessionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public static string DirectoryPath { get; } = AppPaths.Root;

    public static string FilePath { get; } = Path.Combine(DirectoryPath, "session.json");

    public static SessionState? Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;

            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            var state = JsonSerializer.Deserialize<SessionState>(json, JsonOptions);
            if (state?.Tabs is null)
                return null;

            state.Tabs.RemoveAll(t => string.IsNullOrWhiteSpace(t.Url));
            return state;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(IReadOnlyList<SessionTab> tabs, int activeIndex, bool cleanExit)
    {
        try
        {
            System.IO.Directory.CreateDirectory(DirectoryPath);

            var state = new SessionState
            {
                Tabs = new List<SessionTab>(tabs),
                ActiveIndex = activeIndex,
                CleanExit = cleanExit,
            };

            var json = JsonSerializer.Serialize(state, JsonOptions);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch
        {
            // 磁盘只读、被占用、路径异常都不该影响浏览
        }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
        }
        catch
        {
            // 忽略
        }
    }
}
