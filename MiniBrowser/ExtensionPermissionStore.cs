using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace MiniBrowser;

internal sealed class ExtensionPermissionState
{
    public bool UserScripts { get; set; }
    public bool InPrivate { get; set; }
    public bool FileUrl { get; set; }
}

/// <summary>
/// 扩展的“允许用户脚本/InPrivate/文件 URL”开关在 WebView2 里没有公开 API。
/// 这些开关实际存放在 Chromium 的 Secure Preferences 里，并且受 HMAC 保护。
/// 这里负责：读取实际状态、记录待生效修改（重启后应用）、在 WebView2 启动前
/// 把修改写入 Secure Preferences 并重签对应的 HMAC。
/// </summary>
internal static class ExtensionPermissionStore
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    private sealed class PendingFile
    {
        public Dictionary<string, ExtensionPermissionState> Items { get; set; } = new();
    }

    private static string PendingPath => AppPaths.File("extension-permissions-pending.json");
    private static string LogPath => AppPaths.File("extension-permissions.log");
    private static string SecurePreferencesPath =>
        Path.Combine(AppPaths.WebView2Data, "EBWebView", "Default", "Secure Preferences");
    private static string PreferencesPath =>
        Path.Combine(AppPaths.WebView2Data, "EBWebView", "Default", "Preferences");

    private static void Log(string message)
    {
        try
        {
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}\r\n");
        }
        catch
        {
        }
    }

    private static PendingFile LoadPending()
    {
        try
        {
            if (!File.Exists(PendingPath)) return new PendingFile();
            var loaded = JsonSerializer.Deserialize<PendingFile>(File.ReadAllText(PendingPath));
            if (loaded is null) return new PendingFile();
            loaded.Items ??= new();
            return loaded;
        }
        catch (Exception ex)
        {
            Log($"读取待生效权限失败: {ex.Message}");
            return new PendingFile();
        }
    }

    private static void SavePending(PendingFile pending)
    {
        if (pending.Items.Count == 0)
        {
            try { if (File.Exists(PendingPath)) File.Delete(PendingPath); } catch { }
            return;
        }

        var tmp = PendingPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(pending, JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, PendingPath, true);
    }

    public static bool HasPending(string runtimeId)
    {
        if (string.IsNullOrWhiteSpace(runtimeId)) return false;
        lock (Sync)
        {
            return LoadPending().Items.ContainsKey(runtimeId);
        }
    }

    public static ExtensionPermissionState GetEffective(string runtimeId)
    {
        if (string.IsNullOrWhiteSpace(runtimeId)) return new ExtensionPermissionState();
        lock (Sync)
        {
            var pending = LoadPending();
            if (pending.Items.TryGetValue(runtimeId, out var state) && state is not null)
            {
                return new ExtensionPermissionState
                {
                    UserScripts = state.UserScripts,
                    InPrivate = state.InPrivate,
                    FileUrl = state.FileUrl,
                };
            }
            return ReadActual(runtimeId);
        }
    }

    public static bool SetPending(string runtimeId, string key, bool value)
    {
        if (string.IsNullOrWhiteSpace(runtimeId) || string.IsNullOrWhiteSpace(key)) return false;

        lock (Sync)
        {
            try
            {
                var pending = LoadPending();
                var state = pending.Items.TryGetValue(runtimeId, out var existing) && existing is not null
                    ? existing
                    : ReadActual(runtimeId);

                switch (key)
                {
                    case "userScripts": state.UserScripts = value; break;
                    case "inPrivate": state.InPrivate = value; break;
                    case "fileUrl": state.FileUrl = value; break;
                    default: return false;
                }

                var actual = ReadActual(runtimeId);
                if (state.UserScripts == actual.UserScripts &&
                    state.InPrivate == actual.InPrivate &&
                    state.FileUrl == actual.FileUrl)
                {
                    pending.Items.Remove(runtimeId);
                }
                else
                {
                    pending.Items[runtimeId] = state;
                }

                SavePending(pending);
                Log($"待生效权限已保存: {runtimeId} {key}={value}");
                return true;
            }
            catch (Exception ex)
            {
                Log($"保存待生效权限失败: {ex.Message}");
                return false;
            }
        }
    }

    private static ExtensionPermissionState ReadActual(string runtimeId)
    {
        var result = new ExtensionPermissionState();
        try
        {
            if (string.IsNullOrWhiteSpace(runtimeId) || !File.Exists(SecurePreferencesPath)) return result;
            var root = JsonNode.Parse(ReadAllTextWithRetry(SecurePreferencesPath)) as JsonObject;
            if (root?["extensions"]?["settings"]?[runtimeId] is not JsonObject ext) return result;

            result.UserScripts = ReadBool(ext["user_scripts_enabled"]);
            result.InPrivate = ReadBool(ext["incognito"]);
            result.FileUrl = ReadBool(ext["newAllowFileAccess"]);
        }
        catch (Exception ex)
        {
            Log($"读取 Secure Preferences 失败: {ex.Message}");
        }
        return result;
    }

    private static bool ReadBool(JsonNode? node)
    {
        try { return node is JsonValue v && v.TryGetValue<bool>(out var b) && b; }
        catch { return false; }
    }

    public static async Task ApplyPendingAtStartupAsync(string[] args)
    {
        try
        {
            int waitPid = 0;
            var idx = Array.FindIndex(args, a => string.Equals(a, "--wait-pid", StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && idx + 1 < args.Length) int.TryParse(args[idx + 1], out waitPid);

            if (waitPid > 0 && waitPid != Environment.ProcessId)
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(15))
                {
                    try
                    {
                        using var proc = Process.GetProcessById(waitPid);
                        if (proc.HasExited) break;
                    }
                    catch (ArgumentException)
                    {
                        break;
                    }
                    catch
                    {
                    }
                    await Task.Delay(100);
                }
                // 宿主进程退出后，msedgewebview2 子进程可能还会短暂持有用户数据目录。
                // 等它释放 lockfile 后再改 Secure Preferences，否则旧浏览器进程退出刷盘时
                // 会把刚写入的权限覆盖掉。
                var lockFile = Path.Combine(AppPaths.WebView2Data, "EBWebView", "lockfile");
                var lockWait = Stopwatch.StartNew();
                while (lockWait.Elapsed < TimeSpan.FromSeconds(8) && File.Exists(lockFile))
                {
                    try
                    {
                        using var probe = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                        break;
                    }
                    catch (IOException)
                    {
                        await Task.Delay(120);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        await Task.Delay(120);
                    }
                }
                await Task.Delay(120);
            }

            ApplyPending();
            ApplyNotificationSettingsAtStartup();
        }
        catch (Exception ex)
        {
            Log($"启动应用待生效权限失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 扩展通知在 Chromium 里对应 Preferences 的
    /// message_center.disabled_extension_ids 列表（列出禁止发送通知的扩展 ID）。
    /// WebView2 没有修改这个偏好的 API，因此在 WebView2 启动前
    /// 按 awaStar 自己的 extensions.json 同步一次。未识别的 ID 保留。
    /// </summary>
    public static void ApplyNotificationSettingsAtStartup()
    {
        lock (Sync)
        {
            try
            {
                if (!File.Exists(PreferencesPath) || !File.Exists(ExtensionStore.FilePath)) return;
                if (ExtensionStore.LoadFailed)
                {
                    Log("扩展清单读取失败，跳过同步通知偏好");
                    return;
                }

                var records = ExtensionStore.State.Items
                    .Where(r => !string.IsNullOrWhiteSpace(r.RuntimeId))
                    .ToList();
                var managed = new HashSet<string>(
                    records.Select(r => r.RuntimeId),
                    StringComparer.OrdinalIgnoreCase);

                var root = JsonNode.Parse(ReadAllTextWithRetry(PreferencesPath)) as JsonObject;
                if (root is null) return;
                if (root["message_center"] is not JsonObject messageCenter)
                {
                    messageCenter = new JsonObject();
                    root["message_center"] = messageCenter;
                }

                var current = new List<string>();
                if (messageCenter["disabled_extension_ids"] is JsonArray disabledArray)
                {
                    foreach (var node in disabledArray)
                    {
                        if (node is JsonValue value && value.TryGetValue<string>(out var id) &&
                            !string.IsNullOrWhiteSpace(id))
                        {
                            current.Add(id);
                        }
                    }
                }

                // 保留不是 awaStar 管理的扩展 ID，再由 NotificationsEnabled 决定受管 ID。
                var desired = current.Where(id => !managed.Contains(id)).ToList();
                foreach (var record in records)
                {
                    if (!record.NotificationsEnabled &&
                        !desired.Contains(record.RuntimeId, StringComparer.OrdinalIgnoreCase))
                    {
                        desired.Add(record.RuntimeId);
                    }
                }

                var same = current.Count == desired.Count &&
                           current.SequenceEqual(desired, StringComparer.OrdinalIgnoreCase);
                if (same) return;

                var newArray = new JsonArray();
                foreach (var id in desired) newArray.Add(id);
                messageCenter["disabled_extension_ids"] = newArray;

                try
                {
                    File.Copy(PreferencesPath, AppPaths.File("preferences.extnotifications.bak"), true);
                }
                catch
                {
                }

                var tmp = PreferencesPath + ".awaStar.tmp";
                File.WriteAllText(tmp, root.ToJsonString(JsonOpts), new UTF8Encoding(false));
                File.Copy(tmp, PreferencesPath, true);
                try { File.Delete(tmp); } catch { }
                Log($"扩展通知偏好已同步：禁止发送通知 [{string.Join(", ", desired)}]");
            }
            catch (Exception ex)
            {
                Log($"同步扩展通知偏好失败: {ex.Message}");
            }
        }
    }

    /// <summary>当前通知开关和 Chromium 实际偏好是否不一致（重启后才生效）。</summary>
    public static bool IsNotificationPrefPending(string runtimeId, bool notificationsEnabled)
    {
        if (string.IsNullOrWhiteSpace(runtimeId) || !File.Exists(PreferencesPath)) return false;
        try
        {
            if (JsonNode.Parse(ReadAllTextWithRetry(PreferencesPath)) is not JsonObject root) return false;
            var disabled = root["message_center"]?["disabled_extension_ids"] as JsonArray;
            var isDisabled = false;
            if (disabled is not null)
            {
                foreach (var node in disabled)
                {
                    if (node is JsonValue value && value.TryGetValue<string>(out var id) &&
                        string.Equals(id, runtimeId, StringComparison.OrdinalIgnoreCase))
                    {
                        isDisabled = true;
                        break;
                    }
                }
            }
            return notificationsEnabled ? isDisabled : !isDisabled;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyPending()
    {
        lock (Sync)
        {
            if (!File.Exists(PendingPath)) return;
            PendingFile pending;
            try
            {
                pending = JsonSerializer.Deserialize<PendingFile>(File.ReadAllText(PendingPath)) ?? new PendingFile();
                pending.Items ??= new();
            }
            catch (Exception ex)
            {
                Log($"解析待生效权限失败，保留文件: {ex.Message}");
                return;
            }

            if (pending.Items.Count == 0)
            {
                try { File.Delete(PendingPath); } catch { }
                return;
            }

            try
            {
                if (!File.Exists(SecurePreferencesPath))
                {
                    Log("未找到 Secure Preferences，保留待生效权限");
                    return;
                }

                var text = ReadAllTextWithRetry(SecurePreferencesPath);
                if (JsonNode.Parse(text) is not JsonObject root)
                {
                    Log("Secure Preferences 根节点不是对象，保留待生效权限");
                    return;
                }

                if (root["extensions"]?["settings"] is not JsonObject settings)
                {
                    Log("Secure Preferences 缺少 extensions.settings，保留待生效权限");
                    return;
                }

                if (root["protection"] is not JsonObject protection)
                {
                    protection = new JsonObject();
                    root["protection"] = protection;
                }
                if (protection["macs"] is not JsonObject macs)
                {
                    macs = new JsonObject();
                    protection["macs"] = macs;
                }
                if (macs["extensions"] is not JsonObject extMacs)
                {
                    extMacs = new JsonObject();
                    macs["extensions"] = extMacs;
                }
                if (extMacs["settings"] is not JsonObject settingMacs)
                {
                    settingMacs = new JsonObject();
                    extMacs["settings"] = settingMacs;
                }
                int applied = 0;
                foreach (var (id, want) in pending.Items)
                {
                    if (settings[id] is not JsonObject ext)
                    {
                        Log($"跳过不存在的扩展: {id}");
                        continue;
                    }

                    SetBool(ext, "user_scripts_enabled", want.UserScripts);
                    SetBool(ext, "incognito", want.InPrivate);
                    SetBool(ext, "newAllowFileAccess", want.FileUrl);

                    var extMac = ComputePrefMac("extensions.settings." + id, ext);
                    settingMacs[id] = extMac;
                    applied++;
                    Log($"已写入扩展权限: {id} userScripts={want.UserScripts} inPrivate={want.InPrivate} fileUrl={want.FileUrl}");
                }

                if (applied > 0)
                {
                    // 整个 settings 字典是 split tracked pref；只要其它扩展的
                    // settings_encrypted_hash 还在，校验就会把缺少密文的扩展判为
                    // 被篡改（即使 HMAC 正确）。删掉整个加密字典，让 Chromium
                    // 走 legacy HMAC 校验并在可用时重新生成 encrypted hash。
                    extMacs.Remove("settings_encrypted_hash");
                    protection["super_mac"] = ComputePrefMac("", macs);
                    // 改动后无法为 super_mac 生成对应的加密 hash；移除它让 Chromium 走 legacy HMAC fallback。
                    protection.Remove("super_encrypted_hash");

                    try
                    {
                        var backup = AppPaths.File("secure-preferences.extpermissions.bak");
                        File.Copy(SecurePreferencesPath, backup, true);
                    }
                    catch
                    {
                    }

                    var tmp = SecurePreferencesPath + ".awaStar.tmp";
                    File.WriteAllText(tmp, root.ToJsonString(JsonOpts), new UTF8Encoding(false));
                    File.Copy(tmp, SecurePreferencesPath, true);
                    try { File.Delete(tmp); } catch { }
                    Log($"扩展权限已写入 Secure Preferences（{applied} 项）");
                }

                try { File.Delete(PendingPath); } catch { }
            }
            catch (Exception ex)
            {
                Log($"应用待生效权限失败，保留 pending 文件: {ex.Message}");
            }
        }
    }

    private static void SetBool(JsonObject obj, string key, bool value)
    {
        obj[key] = value;
    }

    private static string ReadAllTextWithRetry(string path)
    {
        Exception? last = null;
        for (int i = 0; i < 4; i++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException ex) { last = ex; Thread.Sleep(100); }
            catch (UnauthorizedAccessException ex) { last = ex; Thread.Sleep(100); }
        }
        throw last ?? new IOException("读取文件失败: " + path);
    }

    private static string ComputePrefMac(string path, JsonNode? value)
    {
        var deviceId = CurrentDeviceId();
        var message = deviceId + path + CanonicalJson(value);
        using var hmac = new HMACSHA256(Array.Empty<byte>());
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(message)));
    }

    private static string CurrentDeviceId()
    {
        try
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value ?? "";
            var idx = sid.LastIndexOf('-');
            return idx > 0 ? sid[..idx] : sid;
        }
        catch
        {
            return "";
        }
    }

    private static string CanonicalJson(JsonNode? node)
    {
        var sb = new StringBuilder();
        WriteCanonical(sb, node);
        return sb.ToString();
    }

    private static bool IsEmptyContainer(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach (var kv in obj)
                if (!IsEmptyContainer(kv.Value)) return false;
            return true;
        }
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
                if (!IsEmptyContainer(item)) return false;
            return true;
        }
        return false;
    }

    private static void WriteCanonical(StringBuilder sb, JsonNode? node)
    {
        if (node is null)
        {
            sb.Append("null");
            return;
        }

        if (node is JsonObject obj)
        {
            sb.Append('{');
            bool first = true;
            foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (IsEmptyContainer(kv.Value)) continue;
                if (!first) sb.Append(',');
                WriteJsonString(sb, kv.Key);
                sb.Append(':');
                WriteCanonical(sb, kv.Value);
                first = false;
            }
            sb.Append('}');
            return;
        }

        if (node is JsonArray arr)
        {
            sb.Append('[');
            bool first = true;
            foreach (var item in arr)
            {
                if (IsEmptyContainer(item)) continue;
                if (!first) sb.Append(',');
                WriteCanonical(sb, item);
                first = false;
            }
            sb.Append(']');
            return;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var str))
        {
            WriteJsonString(sb, str);
            return;
        }

        sb.Append(node.ToJsonString());
    }

    // 与 Chromium base::WriteJson 的默认字符串转义保持一致：
    // 仅额外把 '<' 转成 \u003C（'>'、'&' 和其他非 ASCII 字符原样输出）。
    private static void WriteJsonString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '<': sb.Append("\\u003C"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("X4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }
}
