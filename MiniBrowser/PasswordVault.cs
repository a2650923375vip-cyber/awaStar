using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MiniBrowser;

/// <summary>本应用自己存的密码（路线3：可增删改，写在自己的库里）。</summary>
internal sealed class LocalPasswordEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Origin { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.Now;
}

/// <summary>内核密码库（Login Data）里的一条，只读。</summary>
internal sealed class KernelPasswordEntry
{
    public string Id { get; set; } = "";
    public string Origin { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string Error { get; set; } = "";
}

/// <summary>
/// 密码库。两套来源：
///  1) 自己的库：整份 JSON 用 DPAPI(CurrentUser) 加密后落盘，可增删改；
///  2) 内核库：WebView2 profile 里的 Login Data(SQLite)，只读解出来给用户看，可删除。
/// 明文只在内存里按需解，落盘一律密文。
/// </summary>
internal static class PasswordVault
{
    private static readonly string Dir = AppPaths.Root;

    private static readonly string VaultPath = Path.Combine(Dir, "passwords.dat");

    // 这串是 DPAPI 的附加熵，不是界面文字：改了会让已存的密码解不开，保持原样
    private const string Entropy = "MiniBrowser.PasswordVault.v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static List<LocalPasswordEntry>? _cache;

    // ───────────────────────── 自己的库 ─────────────────────────

    private static List<LocalPasswordEntry> Load()
    {
        if (_cache is not null) return _cache;

        try
        {
            if (!File.Exists(VaultPath))
            {
                _cache = new List<LocalPasswordEntry>();
                return _cache;
            }

            var cipher = File.ReadAllBytes(VaultPath);
            var plain = ProtectedData.Unprotect(cipher, Encoding.UTF8.GetBytes(Entropy), DataProtectionScope.CurrentUser);
            var json = Encoding.UTF8.GetString(plain);
            _cache = JsonSerializer.Deserialize<List<LocalPasswordEntry>>(json, JsonOptions)
                     ?? new List<LocalPasswordEntry>();
        }
        catch
        {
            // 解不开（换了 Windows 账号 / 文件损坏）就从空库开始，原文件留一份方便排查
            try
            {
                if (File.Exists(VaultPath))
                    File.Move(VaultPath, VaultPath + ".bad", overwrite: true);
            }
            catch
            {
                // 忽略
            }

            _cache = new List<LocalPasswordEntry>();
        }

        return _cache;
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(Load(), JsonOptions);
            var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(json),
                Encoding.UTF8.GetBytes(Entropy), DataProtectionScope.CurrentUser);

            var tmp = VaultPath + ".tmp";
            File.WriteAllBytes(tmp, cipher);

            if (File.Exists(VaultPath))
                File.Replace(tmp, VaultPath, null);
            else
                File.Move(tmp, VaultPath);
        }
        catch
        {
            // 写盘失败不该把浏览器搞崩
        }
    }

    public static List<LocalPasswordEntry> LocalEntries() => Load();

    public static int LocalCount() => Load().Count;

    public static LocalPasswordEntry? FindLocal(string id)
        => Load().FirstOrDefault(p => p.Id == id);

    public static LocalPasswordEntry Upsert(string? id, string origin, string username, string password)
    {
        var list = Load();
        var entry = id is null ? null : list.FirstOrDefault(p => p.Id == id);

        if (entry is null)
        {
            entry = new LocalPasswordEntry
            {
                Origin = NormalizeOrigin(origin),
                Username = username,
                Password = password,
                Updated = DateTimeOffset.Now,
            };
            list.Insert(0, entry);
        }
        else
        {
            entry.Origin = NormalizeOrigin(origin);
            entry.Username = username;
            entry.Password = password;
            entry.Updated = DateTimeOffset.Now;
        }

        Save();
        return entry;
    }

    public static void DeleteLocal(string id)
    {
        Load().RemoveAll(p => p.Id == id);
        Save();
    }

    public static void ClearLocal()
    {
        Load().Clear();
        Save();
    }

    /// <summary>同一站点是否已有账号（内置自动填充用）。</summary>
    public static List<LocalPasswordEntry> ForOrigin(string? url)
    {
        var origin = NormalizeOrigin(url ?? "");
        if (origin.Length == 0) return new List<LocalPasswordEntry>();

        return Load()
            .Where(p => string.Equals(p.Origin, origin, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Updated)
            .ToList();
    }

    /// <summary>https://a.b/c?d → https://a.b（端口保留）。</summary>
    public static string NormalizeOrigin(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme is not ("http" or "https")) return "";
        return uri.IsDefaultPort
            ? $"{uri.Scheme}://{uri.Host}"
            : $"{uri.Scheme}://{uri.Host}:{uri.Port}";
    }

    // ───────────────────────── 内核库（只读） ─────────────────────────

    private static string ProfileRoot => Path.Combine(Dir, "WebView2Data", "EBWebView");

    private static string LoginDataPath => Path.Combine(ProfileRoot, "Default", "Login Data");

    public static string KernelVaultPath => LoginDataPath;

    /// <summary>把内核库读成列表。失败时返回空列表并带 error 文案（不让 UI 崩）。</summary>
    public static List<KernelPasswordEntry> ReadKernelEntries()
    {
        var result = new List<KernelPasswordEntry>();

        if (!File.Exists(LoginDataPath))
            return result;

        string? tmp = null;
        try
        {
            // 浏览器在跑时文件被占用 → 复制一份只读打开（WAL/journal 一起带上）
            tmp = Path.Combine(Path.GetTempPath(), "mb_logins_" + Guid.NewGuid().ToString("N") + ".db");
            using (var src = new FileStream(LoginDataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
            }

            byte[]? aesKey = TryGetAesKey();

            var conn = new SqliteConnectionStringBuilder
            {
                DataSource = tmp,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString();

            using var connection = new SqliteConnection(conn);
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = "select origin_url, username_value, password_value from logins order by date_last_used desc";

            using var reader = cmd.ExecuteReader();
            var index = 0;
            while (reader.Read())
            {
                var origin = reader.IsDBNull(0) ? "" : reader.GetString(0);
                var user = reader.IsDBNull(1) ? "" : reader.GetString(1);
                var blob = reader.IsDBNull(2) ? Array.Empty<byte>() : (byte[])reader.GetValue(2);

                var entry = new KernelPasswordEntry
                {
                    Id = "k" + index++,
                    Origin = origin,
                    Username = user,
                };

                var (plain, error) = DecryptChromiumPassword(blob, aesKey);
                entry.Password = plain;
                entry.Error = error;
                result.Add(entry);
            }
        }
        catch (Exception ex)
        {
            result.Add(new KernelPasswordEntry { Id = "kerr", Origin = "", Username = "", Error = ex.Message });
        }
        finally
        {
            try
            {
                if (tmp is not null && File.Exists(tmp)) File.Delete(tmp);
            }
            catch
            {
                // 忽略
            }
        }

        return result;
    }

    /// <summary>Local State 里的 os_crypt.encrypted_key → DPAPI 解出 32 字节 AES 密钥。</summary>
    private static byte[]? TryGetAesKey()
    {
        try
        {
            var statePath = Path.Combine(ProfileRoot, "Local State");
            if (!File.Exists(statePath)) return null;

            using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
            if (!doc.RootElement.TryGetProperty("os_crypt", out var osCrypt)) return null;
            if (!osCrypt.TryGetProperty("encrypted_key", out var keyEl)) return null;

            var b64 = keyEl.GetString();
            if (string.IsNullOrWhiteSpace(b64)) return null;

            var raw = Convert.FromBase64String(b64);
            if (raw.Length <= 5) return null;

            // 前 5 字节是 ASCII "DPAPI"
            var blob = raw.Skip(5).ToArray();
            return ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Chromium 的 password_value：
    ///   v10/v11 前缀 → AES-256-GCM（3 字节前缀 + 12 字节 nonce + 密文 + 16 字节 tag）
    ///   否则 → 老版本直接 DPAPI
    /// </summary>
    private static (string plain, string error) DecryptChromiumPassword(byte[] blob, byte[]? aesKey)
    {
        if (blob.Length == 0) return ("", "");

        try
        {
            var prefix = blob.Length >= 3 ? Encoding.ASCII.GetString(blob, 0, 3) : "";

            if (prefix is "v10" or "v11")
            {
                if (aesKey is null) return ("", "拿不到 Local State 里的密钥");

                var nonce = blob.Skip(3).Take(12).ToArray();
                var tag = blob.Skip(blob.Length - 16).Take(16).ToArray();
                var cipher = blob.Skip(15).Take(blob.Length - 15 - 16).ToArray();

                var plain = new byte[cipher.Length];
                using var gcm = new AesGcm(aesKey, 16);
                gcm.Decrypt(nonce, cipher, tag, plain);
                return (Encoding.UTF8.GetString(plain), "");
            }

            var legacy = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
            return (Encoding.UTF8.GetString(legacy), "");
        }
        catch (Exception ex)
        {
            return ("", ex.GetType().Name);
        }
    }

    // ───────────────────────── 导出 ─────────────────────────

    /// <summary>导出 CSV（Edge/Chrome 的列名一致），只导自己的库。</summary>
    public static string ExportLocalCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("name,url,username,password");
        foreach (var p in Load())
        {
            sb.Append(Csv(p.Origin)).Append(',')
              .Append(Csv(p.Origin)).Append(',')
              .Append(Csv(p.Username)).Append(',')
              .Append(Csv(p.Password)).AppendLine();
        }

        return sb.ToString();
    }

    private static string Csv(string? s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n')
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;
    }
}
