using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace MiniBrowser;

/// <summary>一条已登记的扩展。</summary>
internal sealed class ExtensionRecord
{
    /// <summary>商店里的扩展 ID（也是缓存目录名）。</summary>
    public string StoreId { get; set; } = "";

    /// <summary>内核实际派生出来的 ID（CRX 签名公钥决定，可能和商店 ID 不同）。</summary>
    public string RuntimeId { get; set; } = "";

    public string Name { get; set; } = "";
    public string Version { get; set; } = "";

    /// <summary>edge / chrome / folder。</summary>
    public string Source { get; set; } = "";

    /// <summary>磁盘上的解压目录（ExtCache 或本机浏览器目录）。</summary>
    public string Folder { get; set; } = "";

    public bool Enabled { get; set; } = true;

    /// <summary>是否允许该扩展发送 Windows 通知（awaStar 自己的通知拦截开关）。</summary>
    public bool NotificationsEnabled { get; set; } = true;

    /// <summary>是否固定在工具栏面板顶部（Edge 的图钉语义）。</summary>
    public bool IsPinned { get; set; }

    /// <summary>是否是通过"按名称搜索"兜底装上的（名字可能和商店页不一致）。</summary>
    public bool NameMatched { get; set; }
}

internal sealed class ExtensionState
{
    public List<ExtensionRecord> Items { get; set; } = [];
}

/// <summary>
/// 扩展清单：awaStar 自己管一份，与 Edge / Chrome 各自的扩展列表完全独立。
/// 存 %LOCALAPPDATA%\awaStar\extensions.json。
/// </summary>
internal static class ExtensionStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    private static ExtensionState? _state;
    private static bool _loadFailed;

    public static string FilePath => AppPaths.File("extensions.json");

    public static ExtensionState State
    {
        get
        {
            if (_state is not null)
                return _state;

            try
            {
                if (File.Exists(FilePath))
                {
                    _state = JsonSerializer.Deserialize<ExtensionState>(File.ReadAllText(FilePath)) ?? new();
                    _state.Items ??= [];
                }
            }
            catch (Exception ex)
            {
                // 文件坏了就当空清单，别让浏览器起不来；但记住这次失败，
                // 免得后面 Save() 用空清单把用户原来的数据覆盖掉
                _loadFailed = true;
                _loadError = ex.Message;
            }

            return _state ??= new ExtensionState();
        }
    }

    private static string _loadError = "";

    /// <summary>上次加载是否失败（失败时 Save 会拒绝用空清单覆盖磁盘文件）。</summary>
    public static bool LoadFailed => _loadFailed;

    public static string LoadError => _loadError;

    public static void Save()
    {
        // 读失败过、现在内存里是空清单 → 不要拿它去覆盖可能还完好的文件
        if (_loadFailed && State.Items.Count == 0)
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(State, Options));
        }
        catch
        {
            // 写不了就只在内存里生效
        }
    }

    public static ExtensionRecord? Find(string runtimeOrStoreId)
        => State.Items.FirstOrDefault(i =>
            string.Equals(i.RuntimeId, runtimeOrStoreId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(i.StoreId, runtimeOrStoreId, StringComparison.OrdinalIgnoreCase));

    public static void Upsert(ExtensionRecord record)
    {
        var existing = Find(record.RuntimeId) ?? Find(record.StoreId);
        if (existing is null)
        {
            State.Items.Add(record);
        }
        else
        {
            existing.StoreId = record.StoreId;
            existing.RuntimeId = record.RuntimeId;
            existing.Name = record.Name;
            existing.Version = record.Version;
            existing.Source = record.Source;
            existing.Folder = record.Folder;
            existing.Enabled = record.Enabled;
        }

        Save();
    }

    public static void Remove(string id)
    {
        var target = Find(id);
        if (target is null)
            return;

        State.Items.Remove(target);
        Save();
    }
}
