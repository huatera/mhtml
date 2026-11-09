using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MhtmlShellHelper;

// 网络共享凭据管理。
// 背景：预览宿主 prevhost 是 Low IL，访问需要认证的 SMB 共享时若还没有会话，
// File.Exists 会直接失败。这里用 WNetAddConnection2 主动建连（实测 Medium/Low IL 均可用）。
// 密码用 DPAPI(CurrentUser) 加密后存 %LocalAppData%\MhtmlViewer\network.json。
internal static class NetworkShare
{
    static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MhtmlViewer", "network.json");

    sealed class Entry
    {
        public string host { get; set; } = "";
        public string user { get; set; } = "";
        public string password { get; set; } = "";   // DPAPI base64
    }

    sealed class Root
    {
        public List<Entry> hosts { get; set; } = new();
    }

    // ---------- DPAPI ----------
    [StructLayout(LayoutKind.Sequential)]
    struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr hMem);

    static string Protect(string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        IntPtr p = Marshal.AllocHGlobal(Math.Max(1, data.Length));
        try
        {
            Marshal.Copy(data, 0, p, data.Length);
            var inBlob = new DATA_BLOB { cbData = data.Length, pbData = p };
            if (!CryptProtectData(ref inBlob, "mhtmlviewer-net", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("CryptProtectData failed err=" + Marshal.GetLastWin32Error());
            try
            {
                var enc = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, enc, 0, outBlob.cbData);
                return Convert.ToBase64String(enc);
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    static string Unprotect(string b64)
    {
        var enc = Convert.FromBase64String(b64);
        IntPtr p = Marshal.AllocHGlobal(Math.Max(1, enc.Length));
        try
        {
            Marshal.Copy(enc, 0, p, enc.Length);
            var inBlob = new DATA_BLOB { cbData = enc.Length, pbData = p };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("CryptUnprotectData failed err=" + Marshal.GetLastWin32Error());
            try
            {
                var plain = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
                return Encoding.UTF8.GetString(plain);
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    // ---------- 配置读写 ----------
    static Root Load()
    {
        try
        {
            if (!File.Exists(ConfigPath)) return new Root();
            return JsonSerializer.Deserialize<Root>(File.ReadAllText(ConfigPath)) ?? new Root();
        }
        catch (Exception ex) { Program.ChildLog("[net] load config EX: " + ex.Message); return new Root(); }
    }

    static void Save(Root r)
    {
        var dir = Path.GetDirectoryName(ConfigPath)!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(r, new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void SetCredential(string host, string user, string password)
    {
        var r = Load();
        r.hosts.RemoveAll(e => string.Equals(e.host, host, StringComparison.OrdinalIgnoreCase));
        r.hosts.Add(new Entry { host = host, user = user, password = Protect(password) });
        Save(r);
        Program.ChildLog($"[net] saved credential for {host} (user={user})");
    }

    public static string DumpCredentials()
    {
        var r = Load();
        if (r.hosts.Count == 0) return "(no stored network credentials)";
        var sb = new StringBuilder();
        foreach (var e in r.hosts) sb.AppendLine($"{e.host}  user={e.user}  (password stored)");
        return sb.ToString();
    }

    // ---------- 连接 ----------
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NETRESOURCE
    {
        public int dwScope, dwType, dwDisplayType, dwUsage;
        public string? lpLocalName, lpRemoteName, lpComment, lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    static extern int WNetAddConnection2(ref NETRESOURCE nr, string? password, string? user, int flags);

    // 从 UNC 路径提取 \\host\share
    public static string? GetShareRoot(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var p = path;
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p.Substring(8);
        else if (p.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase)) return null;
        if (!p.StartsWith(@"\\", StringComparison.Ordinal)) return null;

        var body = p.Substring(2);
        int s1 = body.IndexOf('\\');
        if (s1 <= 0) return null;
        var host = body.Substring(0, s1);
        var rest = body.Substring(s1 + 1);
        int s2 = rest.IndexOf('\\');
        var share = s2 < 0 ? rest : rest.Substring(0, s2);
        if (share.Length == 0) return null;
        return @"\\" + host + @"\" + share;
    }

    // 尝试用已保存的凭据建立连接。返回 true 表示尝试过且成功。
    public static bool TryConnect(string path)
    {
        try
        {
            var root = GetShareRoot(path);
            if (root == null) return false;
            var host = root.Substring(2).Split('\\')[0];

            var cfg = Load();
            var e = cfg.hosts.Find(x => string.Equals(x.host, host, StringComparison.OrdinalIgnoreCase));
            if (e == null) { Program.ChildLog($"[net] no credential for host {host}"); return false; }

            string pwd;
            try { pwd = Unprotect(e.password); }
            catch (Exception ex) { Program.ChildLog("[net] decrypt EX: " + ex.Message); return false; }

            var nr = new NETRESOURCE { dwType = 1, lpRemoteName = root };
            int rc = WNetAddConnection2(ref nr, pwd, e.user, 0);
            // 0 = OK, 1219 = ERROR_SESSION_CREDENTIAL_CONFLICT（已有不同凭据的会话）
            Program.ChildLog($"[net] WNetAddConnection2 {root} user={e.user} rc={rc}");
            return rc == 0 || rc == 1219;
        }
        catch (Exception ex)
        {
            Program.ChildLog("[net] TryConnect EX: " + ex.Message);
            return false;
        }
    }
}
