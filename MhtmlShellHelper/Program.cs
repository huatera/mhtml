using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MhtmlShellHelper;

internal static class Program
{
    // 类级别静态方法，供 Main 和其他静态方法（如 TryForwardToExistingInstance）共用
    // WebView2 运行时选择：
    //  - 自包含安装：exe 旁 WebView2 文件夹里是完整固定版运行时 → 直接用（不依赖系统运行时）；
    //  - 否则返回 null → 使用系统 Evergreen 运行时。
    // 调试：MHTML_FORCE_FIXED_WV2=1 或 --fixed-wv2 强制固定版（不完整时回落 Evergreen）。
    internal static string? wv2RuntimePath;

    internal static string? GetWv2RuntimePath()
    {
        if (wv2RuntimePath != null) return wv2RuntimePath;

        bool forceFixed = false;
        {
            var env = Environment.GetEnvironmentVariable("MHTML_FORCE_FIXED_WV2");
            forceFixed = env == "1";
            if (!forceFixed)
            {
                foreach (var a in Environment.GetCommandLineArgs())
                {
                    if (string.Equals(a, "--fixed-wv2", StringComparison.OrdinalIgnoreCase)) { forceFixed = true; break; }
                }
            }
        }

        var local = Path.Combine(AppContext.BaseDirectory, "WebView2");
        string? pick = null;
        if (File.Exists(Path.Combine(local, "msedge.dll")))
            pick = local;
        else if (Directory.Exists(local))
        {
            try
            {
                foreach (var d in Directory.GetDirectories(local, "Microsoft.WebView2.FixedVersionRuntime.*"))
                {
                    if (File.Exists(Path.Combine(d, "msedge.dll"))) { pick = d; break; }
                }
            }
            catch { }
        }
        if (pick != null && File.Exists(Path.Combine(pick, "msedgewebview2.exe")))
        {
            wv2RuntimePath = pick;
            ChildLog("using fixed runtime: " + pick);
            return pick;
        }

        if (forceFixed)
            ChildLog("fixed runtime requested but incomplete at " + local + "; falling back to Evergreen");
        return null;   // 默认：系统 Evergreen 运行时
    }

    // --- 本机共享 UNC -> 本地路径（精确映射）---
    // 预览窗格跑在 prevhost.exe (Low IL)，而 Low IL 进程无法访问 SMB 网络共享。
    // 当资源管理器通过网络位置浏览本机共享时，传给预览处理器的是 \\HOST\Share\... 形式，
    // 此时直接 File.Exists 会失败。
    // 这里用 NetShareEnum 拿"共享名 -> 本地目录"的权威映射（不是猜盘符），
    // 且只对本机共享生效；远程机器一律不动。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHARE_INFO_2
    {
        public IntPtr shi2_netname;
        public uint shi2_type;
        public IntPtr shi2_remark;
        public uint shi2_permissions;
        public uint shi2_max_uses;
        public uint shi2_current_uses;
        public IntPtr shi2_path;
        public IntPtr shi2_passwd;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    static extern int NetShareEnum(string? servername, int level, out IntPtr bufptr,
        int prefmaxlen, out int entriesread, out int totalentries, ref int resumeHandle);

    [DllImport("netapi32.dll")]
    static extern int NetApiBufferFree(IntPtr buf);

    // 返回映射后的本地路径；无法映射返回 null（不改写原路径）
    internal static string? TryMapLocalUnc(string unc)
    {
        if (string.IsNullOrEmpty(unc)) return null;
        if (!unc.StartsWith(@"\\", StringComparison.Ordinal)) return null;

        var body = unc.Substring(2);
        int s1 = body.IndexOf('\\');
        if (s1 <= 0) return null;
        var host = body.Substring(0, s1);
        var rest = body.Substring(s1 + 1);

        // 只处理本机
        var me = Environment.MachineName;
        if (!string.Equals(host, me, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(host, ".", StringComparison.Ordinal))
            return null;

        int s2 = rest.IndexOf('\\');
        var shareName = s2 < 0 ? rest : rest.Substring(0, s2);
        var subPath = s2 < 0 ? "" : rest.Substring(s2 + 1);
        if (shareName.Length == 0) return null;

        IntPtr buf = IntPtr.Zero;
        int read = 0, total = 0, resume = 0;
        try
        {
            int rc = NetShareEnum(null, 2, out buf, -1, out read, out total, ref resume);
            if (rc != 0 && rc != 234)   // 234 = ERROR_MORE_DATA
            {
                ChildLog($"[uncmap] NetShareEnum rc={rc}");
                return null;
            }

            int size = Marshal.SizeOf<SHARE_INFO_2>();
            for (int i = 0; i < read; i++)
            {
                var item = Marshal.PtrToStructure<SHARE_INFO_2>(IntPtr.Add(buf, i * size));
                var name = item.shi2_netname == IntPtr.Zero ? null : Marshal.PtrToStringUni(item.shi2_netname);
                if (string.IsNullOrEmpty(name)) continue;
                if (!string.Equals(name, shareName, StringComparison.OrdinalIgnoreCase)) continue;

                var local = item.shi2_path == IntPtr.Zero ? null : Marshal.PtrToStringUni(item.shi2_path);
                if (string.IsNullOrEmpty(local)) return null;

                var mapped = string.IsNullOrEmpty(subPath) ? local : Path.Combine(local, subPath);
                ChildLog($"[uncmap] {unc}  ->  {mapped}");
                return mapped;
            }
            ChildLog($"[uncmap] share '{shareName}' not found among {read} local shares");
            return null;
        }
        catch (Exception ex)
        {
            ChildLog($"[uncmap] EX {ex.GetType().Name}: {ex.Message}");
            return null;
        }
        finally
        {
            if (buf != IntPtr.Zero) { try { NetApiBufferFree(buf); } catch { } }
        }
    }

    // 统一存在性检查。
    // 1) 原路径直接试；2) 超长路径用 \\?\ 前缀试；
    // 3) 远程共享：用已保存凭据 WNetAddConnection2 建连后重试；
    // 4) 本机 UNC：用 NetShareEnum 精确映射成本地路径再试。
    internal static bool FileExists(string path, string tag)
    {
        if (string.IsNullOrEmpty(path)) { ChildLog($"[{tag}] empty path"); return false; }
        try { if (File.Exists(path)) return true; }
        catch (Exception ex) { ChildLog($"[{tag}] File.Exists EX: {ex.Message}"); }

        try
        {
            var ext = path.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + path.Substring(2)
                : @"\\?\" + path;
            if (File.Exists(ext)) { ChildLog($"[{tag}] FOUND via extended prefix"); return true; }
        }
        catch { }

        // 远程共享：需要认证时主动建连（Low IL 预览也能用）
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) && NetworkShare.TryConnect(path))
            {
                if (File.Exists(path)) { ChildLog($"[{tag}] FOUND after WNetAddConnection2"); return true; }
            }
        }
        catch { }

        // 本机共享 UNC：映射后重试
        try
        {
            var mapped = TryMapLocalUnc(path);
            if (mapped != null && File.Exists(mapped))
            {
                ChildLog($"[{tag}] FOUND via local share map");
                return true;
            }
        }
        catch { }

        ChildLog($"[{tag}] NOT FOUND len={path.Length} path={path}");
        return false;
    }

    // 解析实际要渲染的路径：能直接访问用原路径，否则用共享映射后的本地路径
    internal static string ResolveReadablePath(string path)
    {
        try { if (File.Exists(path)) return path; } catch { }
        try
        {
            var mapped = TryMapLocalUnc(path);
            if (mapped != null && File.Exists(mapped)) return mapped;
        }
        catch { }
        return path;
    }

    internal static void ChildLog(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] PID={Environment.ProcessId} {msg}" + Environment.NewLine;
        // 预览宿主是 Low IL，写不了 %TEMP%；按可写性依次尝试
        foreach (var dir in new[]
        {
            System.IO.Path.GetTempPath(),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "MhtmlPreviewShim"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MhtmlViewer"),
        })
        {
            try
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(System.IO.Path.Combine(dir, "mhtml-child.log"), line);
                return;
            }
            catch { }
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        ChildLog($"Main args=[{string.Join(" | ", args)}]");

        ApplicationConfiguration.Initialize();

        if (args.Length >= 1 && args[0] == "--set-cred")
        {
            // 用法: --set-cred <host> <user> <password>
            if (args.Length < 4)
            {
                MessageBox.Show("用法: MhtmlShellHelper.exe --set-cred <主机名或UNC> <用户名> <密码>",
                    "MHTML Viewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try
            {
                var host = args[1].TrimStart('\\');
                int sl = host.IndexOf('\\');
                if (sl > 0) host = host.Substring(0, sl);
                NetworkShare.SetCredential(host, args[2], args[3]);
                MessageBox.Show($"已保存 {host} 的凭据（密码用 DPAPI 加密，仅当前用户可解密）",
                    "MHTML Viewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("保存失败: " + ex.Message, "MHTML Viewer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return;
        }

        if (args.Length >= 1 && args[0] == "--list-cred")
        {
            MessageBox.Show(NetworkShare.DumpCredentials(), "已保存的网络凭据",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (args.Length >= 1 && args[0] == "--selftest")
        {
            ChildLog("entering selftest mode");
            var tmp = System.IO.Path.GetTempPath();
            var failFlag = System.IO.Path.Combine(tmp, "mhtml-selftest-failed.flag");
            var logFile = System.IO.Path.Combine(tmp, "mhtml-selftest.log");
            try { File.Delete(failFlag); } catch { }
            try
            {
                // 用独立的用户数据目录避免与正常运行冲突（可用第2个参数指定）
                var udf = args.Length >= 2
                    ? args[1]
                    : System.IO.Path.Combine(tmp, "MhtmlSelfTestUDF");
                Directory.CreateDirectory(udf);
                ChildLog("selftest udf=" + udf + " runtime=" + (GetWv2RuntimePath() ?? "<evergreen>"));
                var env = CoreWebView2Environment.CreateAsync(GetWv2RuntimePath(), udf, null)
                    .GetAwaiter().GetResult();
                ChildLog("selftest OK: WebView2 env created");
                try { File.WriteAllText(logFile, "OK " + DateTime.Now.ToString("O")); } catch { }
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                ChildLog("selftest FAILED: " + ex);
                try { File.WriteAllText(logFile, "FAIL " + DateTime.Now.ToString("O") + Environment.NewLine + ex.ToString()); } catch { }
                try { File.WriteAllText(failFlag, "1"); } catch { }
                Environment.Exit(1);
            }
            return;
        }

        if (args.Length >= 1 && args[0] == "--thumb-server")
        {
            ChildLog("entering thumb-server mode");
            try { ThumbnailServer.Run(); }
            catch (Exception ex) { ChildLog("thumb-server EX: " + ex); }
            return;
        }

        if (args.Length >= 4 && args[0] == "--thumbnail")
        {
            int cx = 256;
            int.TryParse(args[1], out cx);
            string inFile = args[2];
            string outFile = args[3];
            string method = args.Length >= 5 ? args[4] : "direct";
            try
            {
                ThumbnailGenerator.Run(inFile, outFile, cx, method);
            }
            catch (Exception ex)
            {
                ChildLog("thumbnail EX: " + ex);
            }
            return;
        }

        if (args.Length >= 3 && args[0] == "--preview")
        {
            CleanupStaleUdfDirs();
            IntPtr parentHwnd = IntPtr.Zero;
            try
            {
                var hs = args[1];
                if (hs.StartsWith("0x") || hs.StartsWith("0X"))
                {
                    hs = hs.Substring(2);
                    parentHwnd = new IntPtr(unchecked((long)ulong.Parse(hs, System.Globalization.NumberStyles.HexNumber)));
                }
                else
                {
                    parentHwnd = new IntPtr(unchecked((long)ulong.Parse(hs)));
                }
            }
            catch
            {
                parentHwnd = IntPtr.Zero;
            }
            int rl = 0, rt = 0, rr = 0, rb = 0;
            string file;
            if (args.Length >= 7 &&
                int.TryParse(args[2], out rl) &&
                int.TryParse(args[3], out rt) &&
                int.TryParse(args[4], out rr) &&
                int.TryParse(args[5], out rb))
            {
                file = args[6];
            }
            else
            {
                file = args[2];
            }
            ChildLog($"parsed parent=0x{parentHwnd.ToInt64():X} rect=({rl},{rt},{rr},{rb}) file={file}");
            // 预览宿主是 Low IL 进程，无法访问 SMB 共享；
            // 若是本机共享 UNC，先映射成本地路径再交给预览上下文。
            var previewFile = Program.ResolveReadablePath(file);
            if (!string.Equals(previewFile, file, StringComparison.Ordinal))
                ChildLog($"preview path mapped: {file} -> {previewFile}");
            Application.Run(new NativePreviewContext(parentHwnd, previewFile, rl, rt, rr, rb));
            return;
        }

        // === 单实例检测：只对 viewer 兜底分支生效 ===
        // 前面的 --selftest / --thumb-server / --thumbnail / --preview 都已 return，不受影响
        var mutexName = GetMutexName();
        var pipeName = GetPipeName();
        var startupMutex = new Mutex(true, mutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // 有别的 viewer 在跑，尝试把文件路径转发过去
            ChildLog("another instance detected, trying to forward via pipe");
            if (TryForwardToExistingInstance(pipeName, args))
            {
                ChildLog("forward OK, exiting");
                startupMutex.Dispose();
                return;
            }
            // fallback：转发失败（对方可能卡死），自己启动新窗口
            ChildLog("forward FAILED, falling back to standalone startup");
        }

        // 我是主实例（或 fallback 独立启动），主 Mutex 保持到进程结束
        Application.Run(new MainForm(args));
        GC.KeepAlive(startupMutex);
    }

    // Helper processes are sometimes killed (installer / shell / taskkill) instead of
    // exiting on their own, which leaves their per-process WebView2 data folder behind.
    // Sweep folders whose owning process is gone, at helper start-up.
    internal static void CleanupStaleUdfDirs()
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                    "AppData", "LocalLow", "MhtmlPreviewShim");
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                int dash = name.LastIndexOf('-');
                if (dash < 0 || dash == name.Length - 1) continue;
                if (!int.TryParse(name.Substring(dash + 1), out int pid)) continue;
                if (pid == Environment.ProcessId) continue;
                bool alive;
                try { using var p = System.Diagnostics.Process.GetProcessById(pid); alive = !p.HasExited; }
                catch { alive = false; }
                if (alive) continue;
                try { Directory.Delete(dir, true); } catch { }
            }
        }
        catch { }
    }

    // per-user 单实例：Mutex 名带用户 SID，避免多用户干扰
    static string GetMutexName()
    {
        try { return "Local\\MhtmlViewerSingleInstance_" + WindowsIdentity.GetCurrent().User?.Value; }
        catch { return "Local\\MhtmlViewerSingleInstance_default"; }
    }

    static string GetPipeName()
    {
        try { return "MhtmlViewer_" + WindowsIdentity.GetCurrent().User?.Value; }
        catch { return "MhtmlViewer_default"; }
    }

    // 作为 pipe client：把命令行参数转发给已有实例
    // 返回 true 表示对方收到并 ACK 了，可以安全退出
    static bool TryForwardToExistingInstance(string pipeName, string[] args)
    {
        // 只转发第一个存在的文件路径；没有就发一个"激活窗口"消息
        string? path = null;
        foreach (var a in args)
        {
            if (Program.FileExists(a, "forward-probe")) { path = a; break; }
        }
        var payload = path != null
            ? JsonSerializer.Serialize(new { command = "open", path })
            : JsonSerializer.Serialize(new { command = "activate" });

        // 最多重试 6 次，每次等 500ms，总共 3 秒（Thundering Herd 防护）
        for (int i = 0; i < 6; i++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
                client.Connect(500);
                var bytes = Encoding.UTF8.GetBytes(payload + "\n");
                client.Write(bytes, 0, bytes.Length);
                client.Flush();
                // 读一行 ACK，最多等 1 秒
                var reader = new StreamReader(client, Encoding.UTF8);
                var line = reader.ReadLine();
                return line != null && line.StartsWith("OK");
            }
            catch (TimeoutException) { Thread.Sleep(200); }
            catch (Exception ex) { ChildLog("forward attempt " + i + " EX: " + ex.Message); Thread.Sleep(200); }
        }
        return false;
    }
}

public class PreviewForm : Form
{
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

    [DllImport("user32.dll", SetLastError = true)]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern void OutputDebugString(string lpOutputString);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    const int GWL_STYLE = -16;
    const int WS_CHILD = 0x40000000;
    const int WS_VISIBLE = 0x10000000;
    const int WS_POPUP = unchecked((int)0x80000000);
    const int WS_CAPTION = 0x00C00000;
    const int WS_THICKFRAME = 0x00040000;
    const int WS_EX_APPWINDOW = 0x00040000;
    const int SWP_NOZORDER = 0x0004;
    const int SWP_NOACTIVATE = 0x0010;
    const int SWP_FRAMECHANGED = 0x0020;

    readonly WebView2 wv = new();
    readonly Label statusLabel = new();
    readonly IntPtr parentHwnd;
    readonly string filePath;
    readonly int initL, initT, initR, initB;
    System.Windows.Forms.Timer? syncTimer;

    void SetStatus(string s)
    {
        try
        {
            if (statusLabel == null) return;
            if (statusLabel.InvokeRequired)
                statusLabel.BeginInvoke((Action)(() => statusLabel.Text = s));
            else
                statusLabel.Text = s;
        }
        catch { }
    }

    public PreviewForm(IntPtr parent, string file, int l = 0, int t = 0, int r = 0, int b = 0)
    {
        parentHwnd = parent;
        filePath = file;
        initL = l; initT = t; initR = r; initB = b;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = System.Drawing.Color.White;
        int iw = (r > l) ? (r - l) : 400;
        int ih = (b > t) ? (b - t) : 300;
        Width = iw; Height = ih;
        Text = $"PREVIEW parent=0x{parent.ToInt64():X} rect=({l},{t},{r},{b}) file={System.IO.Path.GetFileName(file)}";

        statusLabel = new Label
        {
            Dock = DockStyle.Top,
            Height = 22,
            BackColor = System.Drawing.Color.FromArgb(30, 30, 30),
            ForeColor = System.Drawing.Color.LimeGreen,
            Font = new System.Drawing.Font("Consolas", 9),
            Text = "PreviewForm ctor",
            TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
            Padding = new Padding(4, 0, 4, 0)
        };

        wv.Dock = DockStyle.Fill;
        wv.DefaultBackgroundColor = System.Drawing.Color.White;
        // Add statusLabel FIRST so Dock=Top reserves the top strip,
        // then wv Dock=Fill takes remaining area below
        Controls.Add(wv);
        Controls.Add(statusLabel);
        statusLabel.BringToFront();

        HandleCreated += (_, _) =>
        {
            string diag = $"parent=0x{parentHwnd.ToInt64():X} my=0x{Handle.ToInt64():X} rect=({initL},{initT},{initR},{initB})";
            try
            {
                if (parentHwnd != IntPtr.Zero)
                {
                    int style = GetWindowLong(Handle, GWL_STYLE);
                    style = (style & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME)) | WS_CHILD | WS_VISIBLE;
                    SetWindowLong(Handle, GWL_STYLE, style);

                    var oldParent = SetParent(Handle, parentHwnd);
                    var err = Marshal.GetLastWin32Error();

                    style = GetWindowLong(Handle, GWL_STYLE);
                    style = (style & ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME)) | WS_CHILD | WS_VISIBLE;
                    SetWindowLong(Handle, GWL_STYLE, style);

                    bool gotRect = GetClientRect(parentHwnd, out var pr);
                    if (gotRect) diag += $" pRect=({pr.Left},{pr.Top},{pr.Right},{pr.Bottom})";
                    else diag += $" pRect_ERR={Marshal.GetLastWin32Error()}";

                    int w = gotRect ? Math.Max(1, pr.Right - pr.Left) : Math.Max(1, initR - initL);
                    int h = gotRect ? Math.Max(1, pr.Bottom - pr.Top) : Math.Max(1, initB - initT);
                    SetWindowPos(Handle, IntPtr.Zero, 0, 0, w, h, SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                    MoveWindow(Handle, 0, 0, w, h, true);

                    var afterStyle = GetWindowLong(Handle, GWL_STYLE);
                    var afterParent = SetParent(Handle, parentHwnd);
                    SetParent(Handle, parentHwnd);
                    diag += $" SP_old=0x{oldParent.ToInt64():X} SP_err={err} afterParentOld=0x{afterParent.ToInt64():X} style=0x{afterStyle:X}";
                }
                else
                {
                    diag += " SKIP_ZERO";
                }
            }
            catch (Exception ex)
            {
                diag += $" EX={ex.GetType().Name}:{ex.Message}";
            }
            // Encode diag into window title — visible via Get-Process even from external tools
            Text = "MHTMLPREVIEW|" + diag;
            OutputDebugString("MHTMLPREVIEW " + diag);
        };

        Load += async (_, _) =>
        {
            SetStatus("Load: creating env...");
            try
            {
                // Use LocalAppData (each Low IL process has its own writable) with unique subdir per PID
                var udf = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MhtmlPreviewShim",
                    "WV2-" + Environment.ProcessId);
                Directory.CreateDirectory(udf);
                SetStatus($"UDF={udf}");
                var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
                var envTask = CoreWebView2Environment.CreateAsync(Program.GetWv2RuntimePath(), udf);
                var completed = await Task.WhenAny(envTask, Task.Delay(-1, cts.Token));
                if (completed != envTask) { SetStatus("CreateAsync TIMEOUT 10s"); return; }
                var env = await envTask;
                SetStatus("env OK, ensuring core...");
                await wv.EnsureCoreWebView2Async(env);
                SetStatus("core ready, binding events...");

                wv.CoreWebView2.NavigationStarting += (s, e) =>
                    SetStatus($"NavStart: {e.Uri.Substring(0, Math.Min(80, e.Uri.Length))}");
                wv.CoreWebView2.NavigationCompleted += (s, e) =>
                    SetStatus($"NavDone success={e.IsSuccess} err={e.WebErrorStatus} httpCode={e.HttpStatusCode}");
                wv.CoreWebView2.ProcessFailed += (s, e) =>
                    SetStatus($"ProcessFailed: {e.ProcessFailedKind} reason={e.Reason}");

                if (Program.FileExists(filePath, "preview"))
                {
                    var uri = new Uri(filePath).AbsoluteUri;
                    SetStatus($"Navigate: {uri.Substring(0, Math.Min(80, uri.Length))}");
                    wv.CoreWebView2.Navigate(uri);
                }
                else
                {
                    SetStatus($"FILE NOT FOUND: {filePath}");
                    wv.NavigateToString("<html><body style='font-family:sans-serif;padding:20px'>File not found:<br>" +
                        System.Net.WebUtility.HtmlEncode(filePath) + "</body></html>");
                }
            }
            catch (Exception ex)
            {
                SetStatus($"EX {ex.GetType().Name}: {ex.Message}");
            }

            syncTimer = new System.Windows.Forms.Timer { Interval = 250 };
            syncTimer.Tick += (_, _) => FitToParent();
            syncTimer.Start();
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if (parentHwnd != IntPtr.Zero)
            {
                // A WS_CHILD window must be created with a parent HWND.
                // If we only add WS_CHILD and call SetParent later, WinForms can create
                // a hidden 16x16 parking-style window instead of the real preview surface.
                cp.Parent = parentHwnd;
                cp.Style &= ~(WS_POPUP | WS_CAPTION | WS_THICKFRAME);
                cp.Style |= WS_CHILD | WS_VISIBLE;
                cp.ExStyle &= ~WS_EX_APPWINDOW;
            }
            return cp;
        }
    }
    void FitToParent()
    {
        int w = 0, h = 0;
        if (parentHwnd != IntPtr.Zero && GetClientRect(parentHwnd, out var r))
        {
            w = r.Right - r.Left;
            h = r.Bottom - r.Top;
        }
        if (w <= 0 || h <= 0)
        {
            // fallback to rect passed on command line
            w = (initR > initL) ? (initR - initL) : 0;
            h = (initB > initT) ? (initB - initT) : 0;
        }
        if (w <= 0 || h <= 0) return;
        MoveWindow(Handle, 0, 0, w, h, true);
    }
}

public sealed class NativePreviewContext : ApplicationContext
{
    readonly NativePreviewHost host;
    readonly System.Windows.Forms.Timer timer = new();
    readonly IntPtr parentHwnd;
    int parentGoneTicks;

    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr hWnd);

    public NativePreviewContext(IntPtr parentHwnd, string filePath, int l, int t, int r, int b)
    {
        this.parentHwnd = parentHwnd;
        host = new NativePreviewHost(parentHwnd, filePath, l, t, r, b);
        host.Closed += (_, _) => ExitThread();

        try
        {
            host.Create();
        }
        catch (Exception ex)
        {
            host.SetStatus("NativePreviewContext EX: " + ex.GetType().Name + ": " + ex.Message);
        }

        // Defer InitWebViewAsync until AFTER Application.Run starts the message pump.
        // Without a running pump, CreateCoreWebView2ControllerAsync's await never resumes.
        var kickoff = new System.Windows.Forms.Timer { Interval = 1 };
        EventHandler? kickoffHandler = null;
        kickoffHandler = (s, e) =>
        {
            kickoff.Stop();
            kickoff.Tick -= kickoffHandler;
            kickoff.Dispose();
            _ = host.InitWebViewAsync();
        };
        kickoff.Tick += kickoffHandler;
        kickoff.Start();

        timer.Interval = 250;
        timer.Tick += (_, _) =>
        {
            try { host.SyncBounds(); }
            catch { }

            // Watchdog: the preview pane window can disappear without Shell ever
            // calling IPreviewHandler::Unload. Before this check the helper
            // process (and its whole WebView2 tree, ~150-300 MB) would then live
            // forever -- one leftover per file previewed.
            if (parentHwnd != IntPtr.Zero && !IsWindow(parentHwnd))
            {
                if (++parentGoneTicks >= 4)
                {
                    try { host.Dispose(); } catch { }
                    ExitThread();
                }
            }
            else
            {
                parentGoneTicks = 0;
            }
        };
        timer.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Stop();
            timer.Dispose();
            host.Dispose();
        }
        base.Dispose(disposing);
    }
}

public sealed class NativePreviewHost : IDisposable
{
    public event EventHandler? Closed;

    readonly IntPtr parentHwnd;
    readonly string filePath;
    readonly int initL, initT, initR, initB;

    IntPtr hwnd;
    CoreWebView2Controller? controller;
    CoreWebView2? webview;
    bool disposed;
    string udfPath = "";   // per-process WebView2 data folder, removed on exit

    const int WS_CHILD = 0x40000000;
    const int WS_VISIBLE = 0x10000000;
    const int WS_CLIPSIBLINGS = 0x04000000;
    const int WS_CLIPCHILDREN = 0x02000000;
    const int WS_BORDER = 0x00800000;
    const int SS_LEFT = 0x00000000;
    const int SW_SHOWNORMAL = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool SetWindowTextW(IntPtr hWnd, string lpString);

    [DllImport("user32.dll")]
    static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr hWnd);

    public NativePreviewHost(IntPtr parentHwnd, string filePath, int l, int t, int r, int b)
    {
        this.parentHwnd = parentHwnd;
        this.filePath = filePath;
        initL = l; initT = t; initR = r; initB = b;
    }

    public void Create()
    {
        var (w, h) = GetTargetSize();

        hwnd = CreateWindowExW(
            0,
            "STATIC",
            "NativePreviewHost creating...",
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS | SS_LEFT,
            0,
            0,
            Math.Max(1, w),
            Math.Max(1, h),
            parentHwnd,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (hwnd == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException("CreateWindowExW failed err=" + err);
        }

        ShowWindow(hwnd, SW_SHOWNORMAL);
        SetStatus($"NativeHost hwnd=0x{hwnd.ToInt64():X} parent=0x{parentHwnd.ToInt64():X} size={w}x{h}");
    }

    public async Task InitWebViewAsync()
    {
        try
        {
            if (hwnd == IntPtr.Zero)
            {
                SetStatus("InitWebViewAsync: hwnd is zero");
                return;
            }

            SetStatus("Creating WebView2 env...");
            // Low IL prevhost can't write to %LocalAppData%; use LocalLow instead,
            // then fall back to Temp\Low, then plain Temp.
            string udf = "";
            string[] candidates = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "MhtmlPreviewShim", "WV2-" + Environment.ProcessId),
                Path.Combine(Path.GetTempPath(), "Low", "MhtmlPreviewShim", "WV2-" + Environment.ProcessId),
                Path.Combine(Path.GetTempPath(), "MhtmlPreviewShim", "WV2-" + Environment.ProcessId),
                Path.Combine(@"C:\ProgramData\MhtmlShim", "WV2-" + Environment.ProcessId),
            };
            Exception? lastEx = null;
            foreach (var cand in candidates)
            {
                try
                {
                    Directory.CreateDirectory(cand);
                    // sanity write test
                    var probe = Path.Combine(cand, ".probe");
                    File.WriteAllText(probe, "x");
                    File.Delete(probe);
                    udf = cand;
                    break;
                }
                catch (Exception ex) { lastEx = ex; }
            }
            if (string.IsNullOrEmpty(udf))
            {
                SetStatus("UDF ALL FAILED: " + (lastEx?.Message ?? "unknown"));
                return;
            }
            udfPath = udf;
            SetStatus("UDF=" + udf);

            var env = await CoreWebView2Environment.CreateAsync(Program.GetWv2RuntimePath(), udf);
            SetStatus("Creating WebView2 controller...");
            controller = await env.CreateCoreWebView2ControllerAsync(hwnd);
            webview = controller.CoreWebView2;

            SyncBounds();
            controller.IsVisible = true;

            webview.NavigationStarting += (_, e) =>
                SetStatus("NavStart " + Trunc(e.Uri, 120));
            webview.NavigationCompleted += (_, e) =>
                SetStatus($"NavDone success={e.IsSuccess} err={e.WebErrorStatus} http={e.HttpStatusCode}");
            webview.ProcessFailed += (_, e) =>
                SetStatus($"ProcessFailed {e.ProcessFailedKind} {e.Reason}");

            if (Program.FileExists(filePath, "nativepreview"))
            {
                var uri = new Uri(filePath).AbsoluteUri;
                SetStatus("Navigate " + Trunc(uri, 120));
                webview.Navigate(uri);
            }
            else
            {
                SetStatus("FILE NOT FOUND: " + filePath);
                webview.NavigateToString("<html><body style='font-family:sans-serif;padding:20px'>File not found:<br>" +
                    System.Net.WebUtility.HtmlEncode(filePath) + "</body></html>");
            }
        }
        catch (Exception ex)
        {
            SetStatus("InitWebView EX " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    public void SyncBounds()
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;

        var (w, h) = GetTargetSize();
        w = Math.Max(1, w);
        h = Math.Max(1, h);

        MoveWindow(hwnd, 0, 0, w, h, true);

        if (controller != null)
        {
            controller.Bounds = new System.Drawing.Rectangle(0, 0, w, h);
            controller.IsVisible = true;
        }
    }

    (int w, int h) GetTargetSize()
    {
        int w = 0, h = 0;

        if (parentHwnd != IntPtr.Zero && GetClientRect(parentHwnd, out var pr))
        {
            w = pr.Right - pr.Left;
            h = pr.Bottom - pr.Top;
        }

        if (w <= 0 || h <= 0)
        {
            w = initR > initL ? initR - initL : 0;
            h = initB > initT ? initB - initT : 0;
        }

        if (w <= 0 || h <= 0)
        {
            w = 800;
            h = 600;
        }

        return (w, h);
    }

    public void SetStatus(string text)
    {
        try
        {
            if (hwnd != IntPtr.Zero)
                SetWindowTextW(hwnd, "MHTML_NATIVE|" + text);
        }
        catch { }
        try
        {
            string[] dirs = new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "MhtmlPreviewShim"),
                Path.Combine(Path.GetTempPath(), "Low"),
                Path.GetTempPath(),
                @"C:\ProgramData\MhtmlShim",
            };
            foreach (var d in dirs)
            {
                try
                {
                    Directory.CreateDirectory(d);
                    var bnds = controller != null ? controller.Bounds.ToString() : "<null>";
                    var line = $"[{DateTime.Now:HH:mm:ss.fff}] PID={Environment.ProcessId} hwnd=0x{hwnd.ToInt64():X} bounds={bnds} :: {text}\r\n";
                    File.AppendAllText(Path.Combine(d, "mhtml-native.log"), line);
                    break;
                }
                catch { }
            }
        }
        catch { }
    }

    static string Trunc(string s, int n) => s.Length <= n ? s : s.Substring(0, n);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        try { controller?.Close(); } catch { }
        controller = null;
        webview = null;

        if (hwnd != IntPtr.Zero)
        {
            try { DestroyWindow(hwnd); } catch { }
            hwnd = IntPtr.Zero;
        }

        // Delete the WebView2 data folder for this preview process. Without this
        // every previewed file left a ~5 MB WV2-<pid> folder behind forever.
        if (udfPath.Length > 0)
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    if (!Directory.Exists(udfPath)) break;
                    Directory.Delete(udfPath, recursive: true);
                    break;
                }
                catch
                {
                    // msedgewebview2 may still be shutting down; brief retry.
                    Thread.Sleep(250);
                }
            }
            udfPath = "";
        }

        Closed?.Invoke(this, EventArgs.Empty);
    }
}

public class ViewerTab
{
    public TabPage Page = null!;
    public WebView2 WebView = null!;
    public string? FilePath;
    public bool EditMode;
    // Inspector 状态（B1 兼容层：切 tab 时清空）
    public int SelectedNodeId = -1;
    public int SelectedBackendNodeId = -1;
    public string? SelectedOriginalOuterHtml;
    public string? SelectedInspectorId;
    public bool InspectorMode;
}

public class MainForm : Form, IMessageFilter
{
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr hWnd, string pszSubAppName, string pszSubIdList);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    WebView2 wv = new();
    readonly string[] startupArgs;
    string? currentFile;
    bool editMode;

    // 标签页支持（阶段 2 会真正启用；此时仅为占位）
    readonly TabControl tabs = new();
    readonly List<ViewerTab> tabList = new();

    // 单实例 pipe server（Step 3b）：接收其他进程转发过来的文件路径
    CancellationTokenSource? pipeCts;
    Task? pipeServerTask;

    ToolStripButton? editBtn;
    ToolStripButton? saveMhtmlBtn;
    ToolStripButton? saveHtmlBtn;
    ToolStripButton? boldBtn;
    ToolStripButton? italicBtn;
    ToolStripButton? underlineBtn;
    ToolStripButton? deleteBtn;
    ToolStripButton? inspectBtn;

    // MenuStrip + 左侧编辑工具栏（大厂习惯：菜单栏做完整功能入口，工具栏做常用快捷，编辑工具在左侧）
    MenuStrip? mainMenu;
    ToolStrip? leftEditBar;
    ToolStripMenuItem? miSaveMhtml;
    ToolStripMenuItem? miSaveHtml;
    ToolStripMenuItem? miToggleEdit;
    ToolStripMenuItem? miBold;
    ToolStripMenuItem? miItalic;
    ToolStripMenuItem? miUnderline;
    ToolStripMenuItem? miDelete;
    ToolStripMenuItem? miInspect;
    ToolStripMenuItem? miBlockNav;
    ToolStripMenuItem? miBlockNavSep;
    bool blockExternalNav = true; // 禁止跳转 Web，默认开
    ToolStripMenuItem? miDarkMode;
    bool darkMode = false; // 深色模式，默认关

    // 简易配置持久化：%LocalAppData%\MhtmlViewer\settings.json
    static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MhtmlViewer", "settings.json");

    void LoadSettings()
    {
        try
        {
            var p = SettingsPath;
            if (!File.Exists(p)) return;
            var json = File.ReadAllText(p);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("darkMode", out var dm)) darkMode = dm.GetBoolean();
            if (r.TryGetProperty("blockNav", out var bn)) blockExternalNav = bn.GetBoolean();
        }
        catch { }
    }

    void SaveSettings()
    {
        try
        {
            var p = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                darkMode,
                blockNav = blockExternalNav
            });
            File.WriteAllText(p, json);
        }
        catch { }
    }
Panel inspectorPanel = new();
TextBox propText = new();
Label propInfo = new();
Button propApply = new();
Button propHide = new();
Button propDelete = new();
string? selectedInspectorId;
bool inspectorMode;
    public MainForm(string[] args)
    {
        startupArgs = args;

        Text = "MHTML Viewer";
        Width = 1200;
        Height = 800;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = System.Drawing.Color.White;
        AllowDrop = true;

        // 窗口图标（标题栏 / 任务栏）。优先用嵌入资源，找不到就忽略。
        try
        {
            var ico = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (ico != null) Icon = ico;
        }
        catch { }

        mainMenu = BuildMenuStrip();
        leftEditBar = BuildLeftEditBar();
        BuildInspectorPanel();

        wv.Dock = DockStyle.Fill;
        wv.DefaultBackgroundColor = System.Drawing.Color.White;

        // 标签页容器
        tabs.Dock = DockStyle.Fill;
        tabs.Appearance = TabAppearance.Normal;
        tabs.SelectedIndexChanged += (_, _) => SwitchToCurrentTab();

        // 创建第 0 个 tab，把现有 wv 放进去（保持启动体验和以前一样）
        var firstPage = new TabPage("Home") { BackColor = System.Drawing.Color.White };
        firstPage.Controls.Add(wv);
        tabs.TabPages.Add(firstPage);
        tabList.Add(new ViewerTab { Page = firstPage, WebView = wv });

        // Dock 顺序（后加的靠内）：tabs Fill → inspectorPanel Right → leftEditBar Left → mainMenu Top（最后加，显示在最上）
        Controls.Add(tabs);
        Controls.Add(inspectorPanel);
        Controls.Add(leftEditBar);
        Controls.Add(mainMenu);
        MainMenuStrip = mainMenu;

        // 初始化只读模式：左侧栏和编辑相关菜单项全部禁用/隐藏
        SetEditButtons(false);

        // 加载设置并应用初始主题
        LoadSettings();
        ApplyTheme(darkMode);

        // 拖放必须每层都 wire（form / tabs / 每个 page / 每个 WebView2）
        // 否则 WebView2 铺满 tab 后 form 收不到事件，Explorer 会判定"不接受拖放"
        WireDragDrop(this);
        WireDragDrop(tabs);
        WireDragDrop(firstPage);

        Load += async (_, _) =>
        {
            // 窗口已显示，句柄确定存在，重设标题栏主题（确保生效）
            try { ApplyTitleBarTheme(darkMode); } catch { }
            try { await Init(); }
            catch (Exception ex) { Program.ChildLog("WebView2 init FAILED: " + ex); MessageBox.Show(this, "WebView2 init failed:\n" + ex.Message); }
        };

        // 启动 pipe server 接收其他实例转发的文件路径
        StartPipeServer();

        // IMessageFilter：在 WinForms 消息泵最早阶段拦宿主快捷键
        // 这比 WebView2 的 Chromium 消息循环更早，MHTML sandbox 也影响不到（不依赖任何 JS）
        Application.AddMessageFilter(this);
        FormClosed += (_, _) =>
        {
            try { Application.RemoveMessageFilter(this); } catch { }
            try { pipeCts?.Cancel(); } catch { }
        };
    }

    // WM_KEYDOWN / WM_SYSKEYDOWN 常量
    const int WM_KEYDOWN = 0x0100;
    const int WM_SYSKEYDOWN = 0x0104;

    // IMessageFilter：只拦白名单宿主快捷键，其他键完全放行给 WebView2/网页
    // 白名单：Ctrl+O/T/W/E/S、Ctrl+Tab、Ctrl+Shift+Tab、F12
    // 放行：Ctrl+A/C/V/X/Z/Y/F、普通输入、编辑区快捷键
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != WM_KEYDOWN && m.Msg != WM_SYSKEYDOWN) return false;

        // 只有本窗口是活动窗口时才拦（避免影响其他应用）
        var active = Form.ActiveForm;
        if (active != this && !ContainsFocus) return false;

        var keyCode = (Keys)m.WParam.ToInt32();
        var mods = Control.ModifierKeys;
        var keyData = keyCode | mods;

        string? key = keyData switch
        {
            (Keys.Control | Keys.O) => "ctrl+o",
            (Keys.Control | Keys.T) => "ctrl+t",
            (Keys.Control | Keys.W) => "ctrl+w",
            (Keys.Control | Keys.E) => "ctrl+e",
            (Keys.Control | Keys.S) => "ctrl+s",
            (Keys.Control | Keys.Tab) => "ctrl+tab",
            (Keys.Control | Keys.Shift | Keys.Tab) => "ctrl+shift+tab",
            Keys.F12 => "f12",
            _ => null,
        };

        if (key != null)
        {
            try { HandleHotkey(key); } catch { }
            return true; // 消费掉，不再传给 WebView2
        }
        return false; // 放行，让 WebView2/网页处理
    }

    // ProcessCmdKey 保留做兜底（普通 WinForms 场景仍有效）
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        string? key = keyData switch
        {
            (Keys.Control | Keys.O) => "ctrl+o",
            (Keys.Control | Keys.T) => "ctrl+t",
            (Keys.Control | Keys.W) => "ctrl+w",
            (Keys.Control | Keys.E) => "ctrl+e",
            (Keys.Control | Keys.S) => "ctrl+s",
            (Keys.Control | Keys.Tab) => "ctrl+tab",
            (Keys.Control | Keys.Shift | Keys.Tab) => "ctrl+shift+tab",
            Keys.F12 => "f12",
            _ => null,
        };
        if (key != null) { HandleHotkey(key); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // pipe server：后台循环 accept，收到 JSON 消息后 Invoke 到 UI 线程处理
    void StartPipeServer()
    {
        pipeCts = new CancellationTokenSource();
        var token = pipeCts.Token;
        var pipeName = "MhtmlViewer_" + (WindowsIdentity.GetCurrent().User?.Value ?? "default");
        pipeServerTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                    using var writer = new StreamWriter(server, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                    var line = await reader.ReadLineAsync();
                    if (line != null)
                    {
                        Program.ChildLog("pipe server got: " + line);
                        try { HandlePipeMessage(line); writer.WriteLine("OK"); }
                        catch (Exception ex) { writer.WriteLine("ERR " + ex.Message); }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Program.ChildLog("pipe server EX: " + ex.Message); await Task.Delay(200, token).ContinueWith(_ => { }); }
            }
        }, token);
    }

    void HandlePipeMessage(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var cmd = root.TryGetProperty("command", out var c) ? c.GetString() : null;
        if (cmd == "open" && root.TryGetProperty("path", out var p))
        {
            var path = p.GetString();
            if (!string.IsNullOrEmpty(path) && Program.FileExists(path, "pipe"))
            {
                BeginInvoke(new Action(() => { ActivateWindow(); OpenFile(path); }));
            }
        }
        else if (cmd == "activate")
        {
            BeginInvoke(new Action(ActivateWindow));
        }
    }

    // 把窗口拉到前台（还原 + 置顶 + 抢焦点）
    void ActivateWindow()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        TopMost = true; TopMost = false;  // 抖动一下让它到前
        Activate();
        BringToFront();
    }

    MenuStrip BuildMenuStrip()
    {
        var menu = new MenuStrip { Dock = DockStyle.Top };

        // File
        var miFile = new ToolStripMenuItem("&File");
        var miOpen = new ToolStripMenuItem("&Open...", null, (_, _) => OpenDialog()) { ShortcutKeyDisplayString = "Ctrl+O" };
        var miNewTab = new ToolStripMenuItem("&New Tab", null, async (_, _) => await OpenBlankTab()) { ShortcutKeyDisplayString = "Ctrl+T" };
        var miCloseTab = new ToolStripMenuItem("&Close Tab", null, (_, _) => CloseCurrentTab()) { ShortcutKeyDisplayString = "Ctrl+W" };
        miSaveMhtml = new ToolStripMenuItem("Save &MHTML", null, async (_, _) => await SaveMhtml()) { ShortcutKeyDisplayString = "Ctrl+S" };
        miSaveHtml = new ToolStripMenuItem("Save &HTML", null, async (_, _) => await SaveHtml());
        var miExit = new ToolStripMenuItem("E&xit", null, (_, _) => Close());
        miFile.DropDownItems.AddRange(new ToolStripItem[] {
            miOpen, miNewTab, miCloseTab, new ToolStripSeparator(),
            miSaveMhtml, miSaveHtml, new ToolStripSeparator(), miExit
        });

        // Edit
        var miEdit = new ToolStripMenuItem("&Edit");
        miToggleEdit = new ToolStripMenuItem("&Toggle Edit Mode", null, async (_, _) => await ToggleEdit()) { ShortcutKeyDisplayString = "Ctrl+E" };
        miBold = new ToolStripMenuItem("&Bold", null, async (_, _) => await ExecCommand("bold"));
        miItalic = new ToolStripMenuItem("&Italic", null, async (_, _) => await ExecCommand("italic"));
        miUnderline = new ToolStripMenuItem("&Underline", null, async (_, _) => await ExecCommand("underline"));
        miDelete = new ToolStripMenuItem("&Delete", null, async (_, _) => await RunJs("document.execCommand('delete', false, null);"));
        miEdit.DropDownItems.AddRange(new ToolStripItem[] {
            miToggleEdit, new ToolStripSeparator(),
            miBold, miItalic, miUnderline, miDelete
        });

        // View
        var miView = new ToolStripMenuItem("&View");
        var miHome = new ToolStripMenuItem("&Home", null, (_, _) => Home());
        var miNextTab = new ToolStripMenuItem("Next Tab", null, (_, _) => { if (tabs.TabCount > 1) tabs.SelectedIndex = (tabs.SelectedIndex + 1) % tabs.TabCount; }) { ShortcutKeyDisplayString = "Ctrl+Tab" };
        var miPrevTab = new ToolStripMenuItem("Previous Tab", null, (_, _) => { if (tabs.TabCount > 1) tabs.SelectedIndex = (tabs.SelectedIndex - 1 + tabs.TabCount) % tabs.TabCount; }) { ShortcutKeyDisplayString = "Ctrl+Shift+Tab" };
        miView.DropDownItems.AddRange(new ToolStripItem[] { miHome, new ToolStripSeparator(), miNextTab, miPrevTab });

        // Tools
        var miTools = new ToolStripMenuItem("&Tools");
        miInspect = new ToolStripMenuItem("&Inspect Element", null, async (_, _) => await ToggleInspector());
        var miDev = new ToolStripMenuItem("&DevTools", null, (_, _) => wv.CoreWebView2?.OpenDevToolsWindow()) { ShortcutKeyDisplayString = "F12" };
        miBlockNavSep = new ToolStripMenuItem("-");
        miBlockNav = new ToolStripMenuItem("禁止跳转 &Web")
        {
            CheckOnClick = true,
            Checked = blockExternalNav
        };
        miBlockNav.Click += (_, _) =>
        {
            blockExternalNav = miBlockNav.Checked;
            Program.ChildLog(blockExternalNav ? "已开启：禁止跳转 Web" : "已关闭：允许跳转 Web");
            SaveSettings();
        };

        miDarkMode = new ToolStripMenuItem("深色模式")
        {
            CheckOnClick = true,
            Checked = darkMode
        };
        miDarkMode.Click += (_, _) =>
        {
            darkMode = miDarkMode.Checked;
            ApplyTheme(darkMode);
            ApplyWebViewColorScheme();
            SaveSettings();
            Program.ChildLog(darkMode ? "深色模式：开" : "深色模式：关");
        };
        miTools.DropDownItems.AddRange(new ToolStripItem[] { miInspect, miDev, miBlockNavSep, miBlockNav, miDarkMode });

        menu.Items.AddRange(new ToolStripItem[] { miFile, miEdit, miView, miTools });
        return menu;
    }

    ToolStrip BuildLeftEditBar()
    {
        var bar = new ToolStrip
        {
            Dock = DockStyle.Left,
            GripStyle = ToolStripGripStyle.Hidden,
            RenderMode = ToolStripRenderMode.System,
            LayoutStyle = ToolStripLayoutStyle.VerticalStackWithOverflow,
            ImageScalingSize = new System.Drawing.Size(20, 20),
            AutoSize = false,
            Width = 32
        };

        boldBtn = new ToolStripButton("B") { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = "Bold" };
        boldBtn.Click += async (_, _) => await ExecCommand("bold");

        italicBtn = new ToolStripButton("I") { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = "Italic" };
        italicBtn.Click += async (_, _) => await ExecCommand("italic");

        underlineBtn = new ToolStripButton("U") { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = "Underline" };
        underlineBtn.Click += async (_, _) => await ExecCommand("underline");

        deleteBtn = new ToolStripButton("X") { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = "Delete selection" };
        deleteBtn.Click += async (_, _) => await RunJs("document.execCommand('delete', false, null);");

        inspectBtn = new ToolStripButton("◎") { DisplayStyle = ToolStripItemDisplayStyle.Text, ToolTipText = "Inspect Element" };
        inspectBtn.Click += async (_, _) => await ToggleInspector();

        bar.Items.Add(boldBtn);
        bar.Items.Add(italicBtn);
        bar.Items.Add(underlineBtn);
        bar.Items.Add(deleteBtn);
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(inspectBtn);

        bar.Visible = false; // 默认只读模式隐藏
        return bar;
    }

    void SetEditButtons(bool enabled)
    {
        // 左侧编辑工具栏：只读隐藏，编辑显示
        if (leftEditBar != null) leftEditBar.Visible = enabled;

        // 左侧栏里的按钮（防御性）
        if (boldBtn != null) boldBtn.Visible = enabled;
        if (italicBtn != null) italicBtn.Visible = enabled;
        if (underlineBtn != null) underlineBtn.Visible = enabled;
        if (deleteBtn != null) deleteBtn.Visible = enabled;
        if (inspectBtn != null) inspectBtn.Visible = enabled;

        // Save MHTML 顶部常显，但没文件时灰掉
        if (saveMhtmlBtn != null)
        {
            saveMhtmlBtn.Visible = true;
            saveMhtmlBtn.Enabled = currentFile != null;
        }
        // Save HTML 顶部永远不显示（移到 File 菜单了），保留字段是为了不破坏旧引用
        if (saveHtmlBtn != null)
        {
            saveHtmlBtn.Visible = false;
            saveHtmlBtn.Enabled = currentFile != null && enabled;
        }

        // File 菜单项：Save MHTML/HTML 是否可点
        if (miSaveMhtml != null) miSaveMhtml.Enabled = currentFile != null;
        if (miSaveHtml != null) miSaveHtml.Enabled = currentFile != null && enabled;

        // Edit 菜单里的格式项：只编辑模式可点
        if (miBold != null) miBold.Enabled = enabled;
        if (miItalic != null) miItalic.Enabled = enabled;
        if (miUnderline != null) miUnderline.Enabled = enabled;
        if (miDelete != null) miDelete.Enabled = enabled;

        // Tools > Inspect：只编辑模式可点
        if (miInspect != null) miInspect.Enabled = enabled;
    }

    // 所有 tab 共享的 WebView2 环境（内存/缓存/cookie 共享）
    CoreWebView2Environment? sharedEnv;

    async Task<CoreWebView2Environment> GetOrCreateEnvironment()
    {
        if (sharedEnv != null) return sharedEnv;
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MhtmlViewer",
            "wv2");
        Directory.CreateDirectory(dir);
        var opt = new CoreWebView2EnvironmentOptions(
            "--disable-background-networking --disable-component-update");
        sharedEnv = await CoreWebView2Environment.CreateAsync(Program.GetWv2RuntimePath(), dir, opt);
        return sharedEnv;
    }

    // 深色 / 浅色主题：统一设置宿主控件颜色
    void ApplyTheme(bool dark)
    {
        var bg      = dark ? System.Drawing.Color.FromArgb(32, 32, 32)  : System.Drawing.Color.White;
        var fg      = dark ? System.Drawing.Color.FromArgb(230, 230, 230) : System.Drawing.Color.Black;
        var panelBg = dark ? System.Drawing.Color.FromArgb(45, 45, 45)  : System.Drawing.Color.White;
        var barBg   = dark ? System.Drawing.Color.FromArgb(45, 45, 45)  : System.Drawing.SystemColors.Control;
        var barFg   = dark ? System.Drawing.Color.FromArgb(230, 230, 230) : System.Drawing.SystemColors.ControlText;

        BackColor = bg;
        ForeColor = fg;

        if (mainMenu != null)
        {
            mainMenu.BackColor = barBg; mainMenu.ForeColor = barFg;
            mainMenu.Renderer = dark ? new DarkToolStripRenderer() : new ToolStripProfessionalRenderer();
            foreach (ToolStripItem miTop in mainMenu.Items) ApplyMenuColors(miTop, barBg, barFg);
        }
        if (leftEditBar != null)
        {
            leftEditBar.BackColor = barBg; leftEditBar.ForeColor = barFg;
            leftEditBar.Renderer = dark ? new DarkToolStripRenderer() : new ToolStripProfessionalRenderer();
        }
        if (inspectorPanel != null){ inspectorPanel.BackColor = panelBg; inspectorPanel.ForeColor = fg; }
        if (tabs != null)          { tabs.BackColor = bg; }

        // TabPage + 内部控件（递归）
        if (tabs != null)
        {
            foreach (TabPage tp in tabs.TabPages)
            {
                tp.BackColor = bg;
                tp.ForeColor = fg;
                foreach (Control c in tp.Controls) StyleControl(c, bg, fg, panelBg);
            }
        }
        if (inspectorPanel != null)
            foreach (Control c in inspectorPanel.Controls) StyleControl(c, panelBg, fg, panelBg);

        // 当前如果在 Home 页，重新加载主页 HTML，让 prefers-color-scheme 立即生效
        try
        {
            if (tabs != null && tabs.SelectedIndex >= 0 && tabs.SelectedIndex < tabList.Count
                && tabList[tabs.SelectedIndex].FilePath == null)
            {
                tabList[tabs.SelectedIndex].WebView.CoreWebView2?.NavigateToString(HomeHtml);
            }
        }
        catch { }

        // 标签页 TabControl：关掉 uxtheme 视觉样式，标签头/边框才能接受深色 BackColor
        try
        {
            if (tabs != null && tabs.IsHandleCreated)
            {
                SetWindowTheme(tabs.Handle, dark ? "" : "explorer", "");
                tabs.BackColor = dark ? System.Drawing.Color.FromArgb(45, 45, 45) : System.Drawing.SystemColors.Control;
            }
        }
        catch { }

        // 窗口标题栏：Windows 10/11 深色标题栏
        try { ApplyTitleBarTheme(dark); } catch { }
    }

    // 窗口标题栏深色（DWMWA_USE_IMMERSIVE_DARK_MODE）
    // 注：Win10 对属性 20/19 支持不稳定，有的只改字色不改底色；Win11 才完整支持。
    void ApplyTitleBarTheme(bool dark)
    {
        try
        {
            if (!IsHandleCreated) return;
            int flag = dark ? 1 : 0;
            // 老版 Win10 用 19，新版用 20，两个都设（顺序：先 20 后 19）
            DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref flag, sizeof(int));
            DwmSetWindowAttribute(Handle, 19, ref flag, sizeof(int));
            // 触发一次非客户区重绘（某些 Win10 需要）
            int resizeFlag = 0x0020 | 0x0001 | 0x0002 | 0x0004; // SWP_FRAMECHANGED|NOSIZE|NOMOVE|NOZORDER
            SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, resizeFlag);
            // 同时显式重画非客户区
            RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0100 | 0x0400); // INVALIDATE|FRAME|ALLCHILDREN
        }
        catch { }
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, int uFlags);

    [DllImport("user32.dll")]
    static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, int flags);

    // 递归给控件上色（避开 WebView2 和左/右工具条，它们自己控制）
    // 关键：BackColor 和 ForeColor 必须成对设，否则会出现“黑底黑字”看不见
    void StyleControl(Control c, System.Drawing.Color bg, System.Drawing.Color fg, System.Drawing.Color panelBg)
    {
        if (c is WebView2 || c is ToolStrip || c is MenuStrip) return;

        if (c is TextBox tb)
        {
            tb.BackColor = bg;
            tb.ForeColor = fg;
        }
        else if (c is Button btn)
        {
            // 原生 Button 不吃 BackColor，改成扁平才能上色（否则会是系统浅灰）
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderColor = darkMode ? System.Drawing.Color.FromArgb(90, 90, 90) : System.Drawing.SystemColors.ControlDark;
            btn.BackColor = panelBg;
            btn.ForeColor = fg;
            btn.UseVisualStyleBackColor = false;
        }
        else if (c is Label lbl)
        {
            lbl.BackColor = panelBg;   // 跟随所在面板底色（比 Transparent 更可靠）
            lbl.ForeColor = fg;        // 覆盖硬编码的 DimGray / Gray，避免深底上深字看不清
        }
        else if (c is Panel pnl)
        {
            pnl.BackColor = panelBg;
            pnl.ForeColor = fg;
        }
        foreach (Control ch in c.Controls) StyleControl(ch, bg, fg, panelBg);
    }

    void ApplyMenuColors(ToolStripItem item, System.Drawing.Color bg, System.Drawing.Color fg)
    {
        item.BackColor = bg;
        item.ForeColor = fg;
        if (item is ToolStripMenuItem mi)
            foreach (ToolStripItem sub in mi.DropDownItems)
                ApplyMenuColors(sub, bg, fg);
    }

    // 把所有 tab 的 WebView2 告诉页面当前配色（尊重 prefers-color-scheme 的页面会跟着变）
    void ApplyWebViewColorScheme()
    {
        var scheme = darkMode
            ? CoreWebView2PreferredColorScheme.Dark
            : CoreWebView2PreferredColorScheme.Light;
        try
        {
            foreach (var t in tabList)
            {
                try { t.WebView.CoreWebView2.Profile.PreferredColorScheme = scheme; } catch { }
            }
        }
        catch { }
        // 所有 tab 的 WebView2 底色跟着变（内容区外的空白/加载瞬间不再是白色）
        var wvBg = darkMode ? System.Drawing.Color.FromArgb(32, 32, 32) : System.Drawing.Color.White;
        try { wv.DefaultBackgroundColor = wvBg; } catch { }
        try
        {
            foreach (var t in tabList)
            {
                try { t.WebView.DefaultBackgroundColor = wvBg; } catch { }
            }
        }
        catch { }
    }

    // 禁止跳转 Web：判断该 URI 是否需要拦截（外链 http/https → 拦）
    bool TryBlockExternal(string? uri)
    {
        if (!blockExternalNav) return false;
        if (string.IsNullOrWhiteSpace(uri)) return false;
        if (uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)) return false;
        if (uri.StartsWith("mhtml:", StringComparison.OrdinalIgnoreCase)) return false;
        // http / https / 其他外链 → 拦
        if (uri.StartsWith("http:", StringComparison.OrdinalIgnoreCase)) return true;
        if (uri.StartsWith("https:", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // 初始化一个 WebView2：绑事件 + 复用环境。新 tab 和第 0 个 tab 都走这里
    async Task InitWebView(WebView2 v)
    {
        // 注意：不要关 AllowExternalDrop，否则 HTML 里的拖放 API 也会失效
        // WebView2 内容区拖放由 WebView2 自己处理；form/tabs/menu/inspector 的拖放照常 work

        var env = await GetOrCreateEnvironment();
        await v.EnsureCoreWebView2Async(env);

        // 应用当前配色方案
        try
        {
            v.CoreWebView2.Profile.PreferredColorScheme = darkMode
                ? CoreWebView2PreferredColorScheme.Dark
                : CoreWebView2PreferredColorScheme.Light;
        }
        catch { }

        // 禁止跳转 Web：拦截外链导航，放行本地归档 / about / data
        v.CoreWebView2.NavigationStarting += (_, e) =>
        {
            if (TryBlockExternal(e.Uri))
            {
                e.Cancel = true;
                Program.ChildLog($"已阻止跳转: {e.Uri}");
            }
        };
        // 拦截 window.open / target=_blank 外链
        v.CoreWebView2.NewWindowRequested += (_, e) =>
        {
            if (TryBlockExternal(e.Uri))
            {
                e.Handled = true;
                Program.ChildLog($"已阻止跳转(新窗口): {e.Uri}");
            }
        };

        v.CoreWebView2.WebMessageReceived += (_, e) =>
        {
            var msg = e.TryGetWebMessageAsString();
            if (msg == "open")
            {
                OpenDialog();
                return;
            }
            HandleWebMessage(msg);
        };

        try
        {
            v.CoreWebView2
                .GetDevToolsProtocolEventReceiver("Overlay.inspectNodeRequested")
                .DevToolsProtocolEventReceived += OnInspectNodeRequested;
        }
        catch { }

        // 关键：让 WebView2 把 Ctrl+O/W/T 等浏览器快捷键抛回宿主，否则会被 Chromium 吞掉
        try
        {
            v.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
        }
        catch { }

        // 关键：WebView2 是独立 Chromium 进程，键盘消息不走 WinForms 消息泵，
        // IMessageFilter/ProcessCmdKey 都拦不到；MHTML frame 又被 sandbox 禁脚本，
        // 所以只能用 WebView2 官方的 AcceleratorKeyPressed 事件在宿主侧拦截。
        // WinForms 版 WebView2 控件没有公开暴露 CoreWebView2Controller，用反射拿。
        try
        {
            // WinForms 版 WebView2 控件内部字段名：_coreWebView2Controller（已通过反射验证）
            CoreWebView2Controller? controller = null;
            try
            {
                var field = v.GetType().GetField("_coreWebView2Controller",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic);
                controller = field?.GetValue(v) as CoreWebView2Controller;
            }
            catch { }
            if (controller == null) throw new InvalidOperationException("_coreWebView2Controller field not accessible");

            controller.AcceleratorKeyPressed += (_, e) =>
            {
                if (e.KeyEventKind != Microsoft.Web.WebView2.Core.CoreWebView2KeyEventKind.KeyDown &&
                    e.KeyEventKind != Microsoft.Web.WebView2.Core.CoreWebView2KeyEventKind.SystemKeyDown)
                    return;

                bool ctrl  = (Control.ModifierKeys & Keys.Control) == Keys.Control;
                bool shift = (Control.ModifierKeys & Keys.Shift)   == Keys.Shift;
                bool alt   = (Control.ModifierKeys & Keys.Alt)     == Keys.Alt;
                if (alt) return; // 我们不处理 Alt 组合，交给 WebView2

                var vk = (Keys)e.VirtualKey;

                string? key = null;
                if (vk == Keys.F12 && !ctrl && !shift) key = "f12";
                else if (ctrl && !shift)
                {
                    switch (vk)
                    {
                        case Keys.O: key = "ctrl+o"; break;
                        case Keys.T: key = "ctrl+t"; break;
                        case Keys.W: key = "ctrl+w"; break;
                        case Keys.E: key = "ctrl+e"; break;
                        case Keys.S: key = "ctrl+s"; break;
                        case Keys.Tab: key = "ctrl+tab"; break;
                    }
                }
                else if (ctrl && shift)
                {
                    if (vk == Keys.Tab) key = "ctrl+shift+tab";
                }

                if (key != null)
                {
                    e.Handled = true;
                    var k = key;
                    try { BeginInvoke(new Action(() => { try { HandleHotkey(k); } catch { } })); } catch { }
                }
                // 白名单外（Ctrl+A/C/V/X/Z/Y/F 等）不处理，e.Handled 保持 false，
                // 让 WebView2/网页正常处理选择/复制/粘贴/查找等
            };
        }
        catch { }
    }
    // 启动时调用：初始化第 0 个 tab 的 WebView2，然后处理命令行参数
    async Task Init()
    {
        await InitWebView(wv);
        // 不给 WebView2 wire 拖放，让它保留自己的 HTML 拖放能力

        if (startupArgs.Length > 0 && Program.FileExists(startupArgs[0], "startup"))
            OpenFile(startupArgs[0]);
        else
            Home();
    }

    // 给一个控件挂拖放：设置 AllowDrop 并绑定 DragEnter/DragDrop，全部转发到 OpenFile
    void WireDragDrop(Control c)
    {
        c.AllowDrop = true;
        c.DragEnter += (_, e) =>
        {
            if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
                e.Effect = DragDropEffects.Copy;
        };
        c.DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                OpenFile(files[0]);
        };
    }

    // 切换到当前选中 tab 时，把 wv/currentFile/editMode 指向该 tab 的状态
    // B1 兼容层：Inspector 状态跟着 tab 走，切 tab 时清空面板显示
    void SwitchToCurrentTab()
    {
        if (tabs.SelectedIndex < 0 || tabs.SelectedIndex >= tabList.Count) return;
        var t = tabList[tabs.SelectedIndex];
        wv = t.WebView;
        currentFile = t.FilePath;
        editMode = t.EditMode;
        // Inspector 全局状态清空，用户切回来重新点 Inspect 即可
        selectedNodeId = -1;
        selectedBackendNodeId = -1;
        selectedInspectorId = null;
        selectedOriginalOuterHtml = null;
        inspectorMode = false;
        if (inspectBtn != null) { inspectBtn.Checked = false; inspectBtn.Text = "Inspect"; }
        if (propText != null) propText.Text = "";
        if (propInfo != null) propInfo.Text = "(none)";
        SetInspectorPanelEnabled(false);
        // 标题 + 编辑按钮跟随 tab
        Text = "MHTML Viewer" + (currentFile == null ? "" : " - " + Path.GetFileName(currentFile)) + (editMode ? " [Edit]" : "");
        if (editBtn != null) { editBtn.Checked = editMode; editBtn.Text = editMode ? "Editing" : "Edit"; }
        SetEditButtons(editMode);
        if (saveMhtmlBtn != null) saveMhtmlBtn.Enabled = currentFile != null;
        if (saveHtmlBtn != null) saveHtmlBtn.Enabled = currentFile != null;
        // Inspector 面板/按钮跟随当前 tab 的 editMode 显隐
        inspectorPanel.Visible = editMode;
        if (inspectBtn != null) inspectBtn.Visible = editMode;
    }

    // 创建一个新 tab：new TabPage + new WebView2 + 初始化 + 加入 tabList + 切到新 tab
    async Task<ViewerTab> CreateNewTab(string title)
    {
        var page = new TabPage(title) { BackColor = System.Drawing.Color.White };
        var v = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = System.Drawing.Color.White };
        page.Controls.Add(v);
        tabs.TabPages.Add(page);
        var tab = new ViewerTab { Page = page, WebView = v };
        tabList.Add(tab);
        // 新 tab 的 page 也要能接受拖放（page 空白区域）；WebView2 保留自己的 HTML 拖放
        WireDragDrop(page);
        await InitWebView(v);
        tabs.SelectedTab = page; // 触发 SwitchToCurrentTab
        return tab;
    }

    // 注入到每个 WebView2 的键盘桥：只拦宿主专属快捷键，其他键全放行
    // 用 capture 阶段监听，先于页面 handler；用 e.code 避免键盘布局差异
    // 白名单外的键完全不 preventDefault、不 postMessage，让网页 Ctrl+A/C/V/X/Z/Y/F 正常工作
    const string HotkeyBridgeJs = @"
(function(){
  if (window.__mhtmlHotkeyBridgeInstalled) return;
  window.__mhtmlHotkeyBridgeInstalled = true;
  document.addEventListener('keydown', function(e){
    var ctrl = e.ctrlKey && !e.altKey && !e.metaKey;
    var key = null;
    if (ctrl && !e.shiftKey) {
      if (e.code === 'KeyO') key = 'ctrl+o';
      else if (e.code === 'KeyT') key = 'ctrl+t';
      else if (e.code === 'KeyW') key = 'ctrl+w';
      else if (e.code === 'KeyE') key = 'ctrl+e';
      else if (e.code === 'KeyS') key = 'ctrl+s';
      else if (e.code === 'Tab') key = 'ctrl+tab';
    } else if (ctrl && e.shiftKey && e.code === 'Tab') {
      key = 'ctrl+shift+tab';
    } else if (!e.ctrlKey && !e.shiftKey && !e.altKey && !e.metaKey && e.code === 'F12') {
      key = 'f12';
    }
    if (key) {
      e.preventDefault();
      e.stopPropagation();
      try { window.chrome.webview.postMessage(JSON.stringify({type:'hotkey', key:key})); } catch(_){}
    }
  }, true);
})();
";

    // 统一的宿主快捷键分派：ProcessCmdKey 和 JS bridge 都走这里，消除三处重复逻辑
    void HandleHotkey(string key)
    {
        switch (key)
        {
            case "ctrl+o": OpenDialog(); break;
            case "ctrl+t": _ = OpenBlankTab(); break;
            case "ctrl+w": CloseCurrentTab(); break;
            case "ctrl+e": _ = ToggleEdit(); break;
            case "ctrl+s": _ = SaveMhtml(); break;
            case "ctrl+tab":
                if (tabs.TabCount > 1)
                    tabs.SelectedIndex = (tabs.SelectedIndex + 1) % tabs.TabCount;
                break;
            case "ctrl+shift+tab":
                if (tabs.TabCount > 1)
                    tabs.SelectedIndex = (tabs.SelectedIndex - 1 + tabs.TabCount) % tabs.TabCount;
                break;
            case "f12":
                wv.CoreWebView2?.OpenDevToolsWindow();
                break;
        }
    }

    // Ctrl+W 关闭当前 tab；只剩最后一个时不关窗口，改成回到 Home
    void CloseCurrentTab()
    {
        int idx = tabs.SelectedIndex;
        if (idx < 0 || idx >= tabList.Count) return;
        if (tabList.Count == 1)
        {
            // 最后一个 tab：不关窗口，重置成 Home
            var t = tabList[0];
            t.FilePath = null;
            t.EditMode = false;
            t.Page.Text = "Home";
            SwitchToCurrentTab();
            Home();
            return;
        }
        var tab = tabList[idx];
        tabList.RemoveAt(idx);
        tabs.TabPages.RemoveAt(idx);
        try { tab.WebView.Dispose(); } catch { }
        // SelectedIndexChanged 会自动触发 SwitchToCurrentTab
    }

    // Ctrl+T 新建空白 tab（跳到 Home 页）
    async Task OpenBlankTab()
    {
        var tab = await CreateNewTab("Home");
        // Init 完成后 Navigate 到 Home 页
        HomeInTab(tab);
    }

    // 在指定 tab 里显示 Home 页（不动全局 currentFile/editMode）
    void HomeInTab(ViewerTab tab)
    {
        tab.FilePath = null;
        tab.EditMode = false;
        tab.Page.Text = "Home";
        tab.WebView.CoreWebView2?.NavigateToString(HomeHtml);
        if (tabs.SelectedTab == tab.Page)
        {
            currentFile = null;
            editMode = false;
            Text = "MHTML Viewer";
            SetEditButtons(false);
            if (saveMhtmlBtn != null) saveMhtmlBtn.Enabled = false;
            if (saveHtmlBtn != null) saveHtmlBtn.Enabled = false;
            // Home tab 回到只查看模式：隐藏 Inspector
            inspectorPanel.Visible = false;
            if (inspectBtn != null) inspectBtn.Visible = false;
        }
    }

    // Home 页 HTML
    const string HomeHtml = """
<!doctype html>
<html>
<head>
<meta charset="utf-8">
<style>
:root{--bg:#ffffff;--fg:#222222;--kbd-bg:#eeeeee;--kbd-bd:#bbbbbb;--btn-bg:#f3f3f3;--btn-bd:#adadad;--btn-fg:#000000}
@media (prefers-color-scheme: dark){
:root{--bg:#202020;--fg:#e6e6e6;--kbd-bg:#333333;--kbd-bd:#555555;--btn-bg:#3a3a3a;--btn-bd:#5a5a5a;--btn-fg:#f0f0f0}
}
html{background:var(--bg)}
html,body{margin:0;height:100%}
body{background:var(--bg);color:var(--fg);font-family:Segoe UI,Microsoft YaHei,sans-serif;padding:32px;box-sizing:border-box}
button{padding:10px 20px;font-size:14px;background:var(--btn-bg);color:var(--btn-fg);border:1px solid var(--btn-bd);border-radius:4px;cursor:pointer}
kbd{background:var(--kbd-bg);color:var(--fg);border:1px solid var(--kbd-bd);border-radius:3px;padding:2px 5px}
</style>
</head>
<body>
<h2>MHTML Viewer / Editor</h2>
<p>打开 .mht / .mhtml 文件。</p>
<button autofocus onclick="window.chrome.webview.postMessage('open')">Open File</button>
<p>也可以把文件拖进窗口。</p>
<p>快捷键：<kbd>Ctrl+O</kbd> 打开，<kbd>Ctrl+T</kbd> 新建标签页，<kbd>Ctrl+W</kbd> 关闭标签页，<kbd>Ctrl+E</kbd> 编辑模式，<kbd>Ctrl+S</kbd> 保存 MHTML，<kbd>F12</kbd> DevTools。</p>
</body>
</html>
""";

    void Home()
    {
        currentFile = null;
        editMode = false;
        SetEditButtons(false);
        if (tabs.SelectedIndex >= 0 && tabs.SelectedIndex < tabList.Count)
        {
            var t = tabList[tabs.SelectedIndex];
            t.FilePath = null;
            t.EditMode = false;
            t.Page.Text = "Home";
        }
        Text = "MHTML Viewer";
        // Home 回到只查看模式：隐藏 Inspector
        inspectorPanel.Visible = false;
        if (inspectBtn != null) inspectBtn.Visible = false;
        wv.CoreWebView2?.NavigateToString(HomeHtml);
    }

    void OpenDialog()
    {
        using var d = new OpenFileDialog
        {
            Filter = "MHTML (*.mht;*.mhtml)|*.mht;*.mhtml|All files (*.*)|*.*"
        };

        if (d.ShowDialog(this) == DialogResult.OK)
            OpenFile(d.FileName);
    }

    async void OpenFile(string path)
    {
        if (!Program.FileExists(path, "openfile")) return;

        // 找当前 tab；如果是"空的 Home tab"（没打开过文件），直接复用
        ViewerTab target;
        if (tabs.SelectedIndex >= 0 && tabs.SelectedIndex < tabList.Count
            && tabList[tabs.SelectedIndex].FilePath == null)
        {
            target = tabList[tabs.SelectedIndex];
        }
        else
        {
            // 否则新开一个 tab
            target = await CreateNewTab(Path.GetFileName(path));
        }

        if (target.WebView.CoreWebView2 == null) return;

        target.FilePath = path;
        target.EditMode = false;
        target.Page.Text = Path.GetFileName(path);

        // 如果就是当前 tab，同步全局 wv/currentFile/editMode
        if (tabList[tabs.SelectedIndex] == target)
        {
            wv = target.WebView;
            currentFile = path;
            editMode = false;
            Text = "MHTML Viewer - " + Path.GetFileName(path);
            if (editBtn != null) { editBtn.Checked = false; editBtn.Text = "Edit"; }
            SetEditButtons(false);
            if (saveMhtmlBtn != null) saveMhtmlBtn.Enabled = true;
            if (saveHtmlBtn != null) saveHtmlBtn.Enabled = true;
        }

        target.WebView.CoreWebView2.Navigate(new Uri(path).AbsoluteUri);
    }

    async Task ToggleEdit()
    {
        if (wv.CoreWebView2 == null) return;

        editMode = !editMode;

        var js = editMode
            ? """
              document.designMode='on';
              document.body && (document.body.contentEditable='true');
              """
            : """
              document.designMode='off';
              document.body && (document.body.contentEditable='false');
              """;

        await RunJs(js);

        if (editBtn != null)
        {
            editBtn.Checked = editMode;
            editBtn.Text = editMode ? "Editing" : "Edit";
        }

        SetEditButtons(editMode);
        if (saveMhtmlBtn != null) saveMhtmlBtn.Enabled = currentFile != null;
        if (saveHtmlBtn != null) saveHtmlBtn.Enabled = currentFile != null;

        // Inspector 面板/按钮跟随编辑模式显隐
        inspectorPanel.Visible = editMode;
        if (inspectBtn != null) inspectBtn.Visible = editMode;

        Text = "MHTML Viewer - " + (currentFile == null ? "Home" : Path.GetFileName(currentFile)) + (editMode ? " [Edit]" : "");
    }

    async Task ExecCommand(string cmd)
    {
        await RunJs($"document.execCommand('{cmd}', false, null);");
    }

    async Task RunJs(string js)
    {
        if (wv.CoreWebView2 == null) return;
        try { await wv.CoreWebView2.ExecuteScriptAsync(js); }
        catch (Exception ex) { MessageBox.Show(this, "脚本执行失败：\n" + ex.Message); }
    }

    async Task SaveMhtml()
    {
        if (wv.CoreWebView2 == null) return;

        using var d = new SaveFileDialog
        {
            Filter = "MHTML (*.mhtml)|*.mhtml|MHT (*.mht)|*.mht|All files (*.*)|*.*",
            FileName = currentFile == null
                ? "edited.mhtml"
                : Path.GetFileNameWithoutExtension(currentFile) + "_edited.mhtml"
        };

        if (d.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var json = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "Page.captureSnapshot",
                "{\"format\":\"mhtml\"}");

            using var doc = JsonDocument.Parse(json);
            var data = doc.RootElement.GetProperty("data").GetString() ?? "";

            await File.WriteAllTextAsync(d.FileName, data);
            MessageBox.Show(this, "已保存 MHTML：\n" + d.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存 MHTML 失败：\n" + ex.Message);
        }
    }

    async Task SaveHtml()
    {
        if (wv.CoreWebView2 == null) return;

        using var d = new SaveFileDialog
        {
            Filter = "HTML (*.html)|*.html|All files (*.*)|*.*",
            FileName = currentFile == null
                ? "edited.html"
                : Path.GetFileNameWithoutExtension(currentFile) + "_edited.html"
        };

        if (d.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            var json = await wv.CoreWebView2.ExecuteScriptAsync("document.documentElement.outerHTML");
            var html = JsonSerializer.Deserialize<string>(json) ?? "";
            await File.WriteAllTextAsync(d.FileName, "<!doctype html>\n" + html);
            MessageBox.Show(this, "已保存 HTML：\n" + d.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存 HTML 失败：\n" + ex.Message);
        }
    }

    void BuildInspectorPanel()
    {
        inspectorPanel = new Panel
        {
            Dock = DockStyle.Right,
            Width = 320,
            BackColor = System.Drawing.Color.FromArgb(245, 245, 245),
            Padding = new Padding(10),
            AutoScroll = true
        };

        int y = 10;

        void Label(string text)
        {
            var l = new Label { Text = text, Left = 10, Top = y, Width = 290, Height = 18 };
            inspectorPanel.Controls.Add(l);
            y += 21;
        }

        Label("Selected Element");
        propInfo = new Label
        {
            Text = "(none)",
            Left = 10,
            Top = y,
            Width = 290,
            Height = 40,
            Font = new System.Drawing.Font("Consolas", 9),
            ForeColor = System.Drawing.Color.DimGray
        };
        inspectorPanel.Controls.Add(propInfo);
        y += 48;

        Label("Text");
        propText = new TextBox
        {
            Left = 10,
            Top = y,
            Width = 290,
            Height = 130,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical
        };
        inspectorPanel.Controls.Add(propText);
        y += 140;

        propApply = new Button { Text = "Apply HTML", Left = 10, Top = y, Width = 90 };
        propApply.Click += async (_, _) => await ApplyInspectorText();
        inspectorPanel.Controls.Add(propApply);

        propHide = new Button { Text = "Hide", Left = 110, Top = y, Width = 90 };
        propHide.Click += async (_, _) => await RunJsOnSelected("el.style.display='none';");
        inspectorPanel.Controls.Add(propHide);

        propDelete = new Button { Text = "Delete", Left = 210, Top = y, Width = 90 };
        propDelete.Click += async (_, _) => await RunJsOnSelected("el.remove();");
        inspectorPanel.Controls.Add(propDelete);

        y += 38;
        var tip = new Label
        {
            Text = "Usage:\r\n1. Open MHTML\r\n2. Click Inspect\r\n3. Click page element\r\n4. Edit text / hide / delete\r\n5. Save HTML/MHTML",
            Left = 10,
            Top = y,
            Width = 290,
            Height = 120,
            ForeColor = System.Drawing.Color.Gray
        };
        inspectorPanel.Controls.Add(tip);

        SetInspectorPanelEnabled(false);

        // 默认只查看模式：Inspector 面板和按钮都隐藏，Ctrl+E 进入编辑模式后再显示
        inspectorPanel.Visible = false;
        if (inspectBtn != null) inspectBtn.Visible = false;
    }

    void SetInspectorPanelEnabled(bool enabled)
    {
        propText.Enabled = enabled;
        // 按钮不禁用（禁用态会强制用系统灰字，深底上看不清 = “黑底黑字”）。
        // 改为始终可点，用文字颜色暗示“可用/不可用”，颜色由主题统一控制。
        propApply.Enabled = true;
        propHide.Enabled = true;
        propDelete.Enabled = true;

        var btnFg = enabled
            ? (darkMode ? System.Drawing.Color.FromArgb(230, 230, 230) : System.Drawing.Color.Black)
            : (darkMode ? System.Drawing.Color.FromArgb(130, 130, 130) : System.Drawing.Color.DimGray);
        propApply.ForeColor = btnFg;
        propHide.ForeColor = btnFg;
        propDelete.ForeColor = btnFg;
        var btnBg = darkMode ? System.Drawing.Color.FromArgb(45, 45, 45) : System.Drawing.Color.White;
        propApply.BackColor = btnBg;
        propHide.BackColor = btnBg;
        propDelete.BackColor = btnBg;
    }

    void HandleWebMessage(string? msg)
    {
        if (string.IsNullOrWhiteSpace(msg) || !msg.TrimStart().StartsWith("{"))
            return;

        try
        {
            using var doc = JsonDocument.Parse(msg);
            var root = doc.RootElement;

            if (!root.TryGetProperty("type", out var type)) return;
            var typeStr = type.GetString();

            // JS 桥转发的宿主快捷键：白名单校验后分派
            if (typeStr == "hotkey")
            {
                if (!root.TryGetProperty("key", out var keyProp)) return;
                var key = keyProp.GetString();
                if (key == "ctrl+o" || key == "ctrl+t" || key == "ctrl+w" ||
                    key == "ctrl+e" || key == "ctrl+s" ||
                    key == "ctrl+tab" || key == "ctrl+shift+tab" || key == "f12")
                {
                    HandleHotkey(key);
                }
                return;
            }

            if (typeStr != "inspector-selected") return;

            selectedInspectorId = root.GetProperty("id").GetString();
            var tag = root.TryGetProperty("tag", out var tg) ? tg.GetString() ?? "" : "";
            var text = root.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";

            propInfo.Text = "<" + tag + ">  #" + selectedInspectorId;
            propText.Text = text;
            SetInspectorPanelEnabled(true);
        }
        catch { }
    }

    async Task ToggleInspector()
    {
        if (wv.CoreWebView2 == null) return;
        // 只查看模式下不允许开启 CDP Inspector
        if (!editMode) return;

        inspectorMode = !inspectorMode;

        try
        {
            if (inspectorMode)
            {
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.enable", "{}");
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("Overlay.enable", "{}");
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "Overlay.setInspectMode",
                    "{\"mode\":\"searchForNode\",\"highlightConfig\":{\"showInfo\":true,\"showRulers\":false,\"showExtensionLines\":false,\"contentColor\":{\"r\":100,\"g\":181,\"b\":246,\"a\":0.5},\"paddingColor\":{\"r\":100,\"g\":181,\"b\":246,\"a\":0.3},\"borderColor\":{\"r\":33,\"g\":150,\"b\":243,\"a\":0.9}}}");
            }
            else
            {
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "Overlay.setInspectMode",
                    "{\"mode\":\"none\",\"highlightConfig\":{}}");
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("Overlay.hideHighlight", "{}");
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "CDP Inspector 切换失败:\n" + ex.Message);
            inspectorMode = !inspectorMode;
            return;
        }

        if (inspectBtn != null)
        {
            inspectBtn.Checked = inspectorMode;
            inspectBtn.Text = inspectorMode ? "Inspecting (CDP)" : "Inspect";
        }
    }

    int selectedNodeId = -1;
    int selectedBackendNodeId = -1;
    string? selectedOriginalOuterHtml;

    async void OnInspectNodeRequested(object? sender, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
    {
        string stepInfo = "start";
        try
        {
            using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
            if (!doc.RootElement.TryGetProperty("backendNodeId", out var bnProp))
            {
                BeginInvoke(new Action(() => propInfo.Text = "no backendNodeId in event"));
                return;
            }
            var backendNodeId = bnProp.GetInt32();
            selectedBackendNodeId = backendNodeId;

            // 1) describeNode by backendNodeId (avoids pushNodesByBackendIdsToFrontend)
            stepInfo = "describeNode";
            string tag = "";
            string nodeName = "";
            try
            {
                var descResult = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "DOM.describeNode",
                    $"{{\"backendNodeId\":{backendNodeId},\"depth\":0}}");
                using var descDoc = JsonDocument.Parse(descResult);
                if (descDoc.RootElement.TryGetProperty("node", out var node))
                {
                    if (node.TryGetProperty("localName", out var ln)) tag = ln.GetString() ?? "";
                    if (node.TryGetProperty("nodeName", out var nn)) nodeName = nn.GetString() ?? "";
                }
            }
            catch { /* keep going, we still try outerHTML */ }

            // 2) getOuterHTML by backendNodeId
            stepInfo = "getOuterHTML";
            string outerHtml = "";
            try
            {
                var htmlResult = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "DOM.getOuterHTML",
                    $"{{\"backendNodeId\":{backendNodeId}}}");
                using var htmlDoc = JsonDocument.Parse(htmlResult);
                if (htmlDoc.RootElement.TryGetProperty("outerHTML", out var oh))
                    outerHtml = oh.GetString() ?? "";
            }
            catch (Exception exHtml)
            {
                outerHtml = "(getOuterHTML failed: " + exHtml.Message + ")";
            }

            // 3) try to resolve frontend nodeId for Apply/Hide/Delete; failure is non-fatal
            stepInfo = "pushNodesByBackendIdsToFrontend";
            int nodeId = -1;
            try
            {
                var resolveResult = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "DOM.pushNodesByBackendIdsToFrontend",
                    $"{{\"backendNodeIds\":[{backendNodeId}]}}");
                using var resolveDoc = JsonDocument.Parse(resolveResult);
                if (resolveDoc.RootElement.TryGetProperty("nodeIds", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    nodeId = arr[0].GetInt32();
            }
            catch { /* nodeId stays -1 */ }
            selectedNodeId = nodeId;

            // 4) highlight the selected node using backendNodeId
            stepInfo = "highlightNode";
            try
            {
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("Overlay.highlightNode",
                    $"{{\"highlightConfig\":{{\"showInfo\":true,\"contentColor\":{{\"r\":111,\"g\":168,\"b\":220,\"a\":0.66}},\"borderColor\":{{\"r\":255,\"g\":229,\"b\":153,\"a\":0.66}}}},\"backendNodeId\":{backendNodeId}}}");
            }
            catch { }

            // 5) exit inspect mode (like F12 does after picking one element)
            try
            {
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "Overlay.setInspectMode",
                    "{\"mode\":\"none\",\"highlightConfig\":{}}");
            }
            catch { }

            var shownTag = !string.IsNullOrEmpty(tag) ? tag : (!string.IsNullOrEmpty(nodeName) ? nodeName.ToLowerInvariant() : "node");
            var htmlForPanel = outerHtml;
            BeginInvoke(new Action(() =>
            {
                propInfo.Text = $"<{shownTag}> backend={backendNodeId} nodeId={(nodeId >= 0 ? nodeId.ToString() : "?")}";
                propText.Text = htmlForPanel;
                selectedOriginalOuterHtml = htmlForPanel;
                selectedInspectorId = nodeId >= 0 ? nodeId.ToString() : ("backend:" + backendNodeId);
                SetInspectorPanelEnabled(true);

                inspectorMode = false;
                if (inspectBtn != null) { inspectBtn.Checked = false; inspectBtn.Text = "Inspect"; }
            }));
        }
        catch (Exception ex)
        {
            var msg = "Error @" + stepInfo + ": " + ex.Message;
            BeginInvoke(new Action(() => propInfo.Text = msg));
        }
    }

    async Task<bool> EnsureNodeId()
    {
        if (selectedNodeId >= 0) return true;
        if (selectedBackendNodeId < 0) return false;
        try
        {
            var r = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "DOM.pushNodesByBackendIdsToFrontend",
                $"{{\"backendNodeIds\":[{selectedBackendNodeId}]}}");
            using var d = JsonDocument.Parse(r);
            if (d.RootElement.TryGetProperty("nodeIds", out var arr)
                && arr.ValueKind == JsonValueKind.Array
                && arr.GetArrayLength() > 0)
            {
                selectedNodeId = arr[0].GetInt32();
                return selectedNodeId >= 0;
            }
        }
        catch { }
        return false;
    }

    async Task<bool> EnsureSelectedNodeId()
    {
        if (wv.CoreWebView2 == null) return false;
        if (selectedNodeId >= 0) return true;
        if (selectedBackendNodeId < 0) return false;

        try
        {
            await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("DOM.enable", "{}");

            // Populate frontend DOM tree first. This makes backendNodeId -> nodeId conversion more reliable.
            try
            {
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "DOM.getDocument",
                    "{\"depth\":-1,\"pierce\":true}");
            }
            catch { }

            var result = await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "DOM.pushNodesByBackendIdsToFrontend",
                $"{{\"backendNodeIds\":[{selectedBackendNodeId}]}}");

            using var doc = JsonDocument.Parse(result);
            if (doc.RootElement.TryGetProperty("nodeIds", out var arr) &&
                arr.ValueKind == JsonValueKind.Array &&
                arr.GetArrayLength() > 0)
            {
                selectedNodeId = arr[0].GetInt32();
                return selectedNodeId >= 0;
            }
        }
        catch { }

        return false;
    }

    void ClearCurrentSelection(bool clearText = true)
    {
        selectedNodeId = -1;
        selectedBackendNodeId = -1;
        selectedInspectorId = null;
        selectedOriginalOuterHtml = null;
        propInfo.Text = "(none)";
        if (clearText) propText.Text = "";
        SetInspectorPanelEnabled(false);
    }

    async Task ApplyInspectorText()
    {
        if (wv.CoreWebView2 == null) return;

        if (!await EnsureSelectedNodeId())
        {
            MessageBox.Show(this, "Apply failed: selected nodeId is not available.\n请重新点 Inspect 再选一次更小的元素。");
            return;
        }

        try
        {
            if (selectedOriginalOuterHtml != null && propText.Text == selectedOriginalOuterHtml)
            {
                propInfo.Text = "(unchanged) no apply needed";
                return;
            }

            var escaped = JsonSerializer.Serialize(propText.Text);
            await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                "DOM.setOuterHTML",
                $"{{\"nodeId\":{selectedNodeId},\"outerHTML\":{escaped}}}");

            try { await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("Overlay.hideHighlight", "{}"); } catch { }

            // setOuterHTML replaces the node, so the old nodeId is no longer reliable.
            selectedNodeId = -1;
            selectedBackendNodeId = -1;
            selectedInspectorId = null;
            selectedOriginalOuterHtml = null;
            propInfo.Text = "(applied) reselect element to continue";
            SetInspectorPanelEnabled(false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Apply HTML failed:\n" + ex.Message);
        }
    }

    async Task RunJsOnSelected(string action)
    {
        if (wv.CoreWebView2 == null) return;

        if (!await EnsureSelectedNodeId())
        {
            MessageBox.Show(this, "Action failed: selected nodeId is not available.\n请重新点 Inspect 再选一次更小的元素。");
            return;
        }

        try
        {
            if (action.Contains("el.remove()"))
            {
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "DOM.removeNode",
                    $"{{\"nodeId\":{selectedNodeId}}}");

                ClearCurrentSelection();
            }
            else if (action.Contains("display='none'"))
            {
                await wv.CoreWebView2.CallDevToolsProtocolMethodAsync(
                    "DOM.setAttributeValue",
                    $"{{\"nodeId\":{selectedNodeId},\"name\":\"style\",\"value\":\"display:none !important\"}}");

                try { await wv.CoreWebView2.CallDevToolsProtocolMethodAsync("Overlay.hideHighlight", "{}"); } catch { }

                selectedNodeId = -1;
                selectedBackendNodeId = -1;
                selectedInspectorId = null;
                propInfo.Text = "(hidden) reselect element to continue";
                SetInspectorPanelEnabled(false);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "CDP action failed:\n" + ex.Message);
        }
    }

}

public static class ThumbnailGenerator
{
    const int WS_POPUP = unchecked((int)0x80000000);
    const int WS_CLIPCHILDREN = 0x02000000;
    const int SW_HIDE = 0;
    const int VIEWPORT_W = 1024;
    const int VIEWPORT_H = 1024;
    const int RENDER_DELAY_MS = 500;
    const int TIMEOUT_MS = 15000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(int dwExStyle, string lpClassName, string lpWindowName,
        int dwStyle, int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    static void Log(string msg)
    {
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "MhtmlPreviewShim");
            Directory.CreateDirectory(dir);
            File.AppendAllText(System.IO.Path.Combine(dir, "mhtml-thumb.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] PID={Environment.ProcessId} {msg}\r\n");
        }
        catch { }
    }

    public static void Run(string inFile, string outFile, int cx, string method = "direct")
    {
        Log($"Run start cx={cx} method={method} in={inFile} out={outFile}");
        if (!Program.FileExists(inFile, "thumb"))
        {
            Log("input file NOT FOUND");
            return;
        }

        IntPtr hwnd = CreateWindowExW(0, "STATIC", "MhtmlThumbHost",
            WS_POPUP | WS_CLIPCHILDREN, -32000, -32000, VIEWPORT_W, VIEWPORT_H,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            Log("CreateWindowExW failed err=" + Marshal.GetLastWin32Error());
            return;
        }
        ShowWindow(hwnd, SW_HIDE);
        Log($"host hwnd=0x{hwnd.ToInt64():X}");

        var ctx = new WindowsFormsSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(ctx);
        var tcs = new TaskCompletionSource<bool>();

        var kickoff = new System.Windows.Forms.Timer { Interval = 1 };
        EventHandler? handler = null;
        handler = async (s, e) =>
        {
            kickoff.Stop();
            kickoff.Tick -= handler;
            kickoff.Dispose();
            try
            {
                await CaptureAsync(hwnd, inFile, outFile, cx, method);
                tcs.TrySetResult(true);
            }
            catch (Exception ex)
            {
                Log("CaptureAsync EX: " + ex);
                tcs.TrySetResult(false);
            }
            finally
            {
                Application.ExitThread();
            }
        };
        kickoff.Tick += handler;
        kickoff.Start();

        var timeout = new System.Windows.Forms.Timer { Interval = TIMEOUT_MS };
        timeout.Tick += (s, e) =>
        {
            timeout.Stop();
            Log("TIMEOUT");
            tcs.TrySetResult(false);
            Application.ExitThread();
        };
        timeout.Start();

        Application.Run();
        timeout.Stop();

        try { DestroyWindow(hwnd); } catch { }
        Log("Run end result=" + (tcs.Task.IsCompleted ? tcs.Task.Result.ToString() : "unknown"));
    }

    static async Task CaptureAsync(IntPtr hwnd, string inFile, string outFile, int cx, string method = "direct")
    {
        Log("Creating env...");
        string udf = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "AppData", "LocalLow", "MhtmlPreviewShim", "ThumbWV2-" + Environment.ProcessId);
        Directory.CreateDirectory(udf);
        var env = await CoreWebView2Environment.CreateAsync(Program.GetWv2RuntimePath(), udf);

        Log("Creating controller...");
        var controller = await env.CreateCoreWebView2ControllerAsync(hwnd);
        controller.Bounds = new System.Drawing.Rectangle(0, 0, VIEWPORT_W, VIEWPORT_H);
        controller.IsVisible = true;
        var wv = controller.CoreWebView2;

        var navDone = new TaskCompletionSource<bool>();
        var domReady = new TaskCompletionSource<bool>();

        wv.DOMContentLoaded += (s, e) =>
        {
            Log("DOMContentLoaded");
            domReady.TrySetResult(true);
        };

        wv.NavigationCompleted += (s, e) =>
        {
            Log($"NavDone success={e.IsSuccess} err={e.WebErrorStatus}");
            navDone.TrySetResult(e.IsSuccess);
        };

        var uri = new Uri(inFile).AbsoluteUri;
        Log("Navigate " + uri);
        wv.Navigate(uri);

        var waitStart = Environment.TickCount64;
        var winner = await Task.WhenAny(domReady.Task, navDone.Task, Task.Delay(1500));
        var waited = Environment.TickCount64 - waitStart;

        if (winner == domReady.Task)
        {
            Log($"DOM ready after {waited}ms; wait 250ms for first paint...");
            await Task.Delay(250);
        }
        else if (winner == navDone.Task)
        {
            Log($"NavigationCompleted before DOM task after {waited}ms; wait 150ms...");
            await Task.Delay(150);
        }
        else
        {
            Log($"thumb wait hard timeout after {waited}ms; capture current viewport");
        }

        Log("CapturePreviewAsync...");
        using var ms = new MemoryStream();
        await wv.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
        ms.Position = 0;
        Log($"captured bytes={ms.Length}");

        using var srcBmp = new System.Drawing.Bitmap(ms);
        Log($"src size={srcBmp.Width}x{srcBmp.Height}, target cx={cx}, method={method}");

        var dstBmp = ThumbnailScaler.Scale(srcBmp, cx, method);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outFile)!);
        dstBmp.Save(outFile, System.Drawing.Imaging.ImageFormat.Png);
        dstBmp.Dispose();
        Log("saved to " + outFile);

        controller.Close();
    }
}










// 深色主题下的菜单/工具栏渲染：把分隔线画成深色，避免亮色分割线刺眼
public sealed class DarkToolStripRenderer : ToolStripProfessionalRenderer
{
    public DarkToolStripRenderer() : base(new DarkColorTable()) { }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        var g = e.Graphics;
        var b = e.Item.Bounds;
        var pen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(90, 90, 90));
        if (e.Vertical)
            g.DrawLine(pen, b.Width / 2, b.Top + 3, b.Width / 2, b.Bottom - 3);
        else
            g.DrawLine(pen, b.Left + 3, b.Height / 2, b.Right - 3, b.Height / 2);
    }

    // 深色配色表，完整覆盖选中/悬停/底色，避免回退到浅色系统色（比如“选中变白”）
    sealed class DarkColorTable : ProfessionalColorTable
    {
        // 基础色阶
        static readonly System.Drawing.Color BarBg    = System.Drawing.Color.FromArgb(45, 45, 45);
        static readonly System.Drawing.Color Hover    = System.Drawing.Color.FromArgb(70, 70, 70);
        static readonly System.Drawing.Color Pressed  = System.Drawing.Color.FromArgb(58, 58, 58);
        static readonly System.Drawing.Color Border   = System.Drawing.Color.FromArgb(90, 90, 90);
        static readonly System.Drawing.Color DropBg   = System.Drawing.Color.FromArgb(45, 45, 45);

        public DarkColorTable() { UseSystemColors = false; }

        // ==== 下拉菜单整体 ====
        public override System.Drawing.Color ToolStripDropDownBackground => DropBg;
        public override System.Drawing.Color MenuBorder                  => Border;
        public override System.Drawing.Color MenuItemBorder              => Border;
        public override System.Drawing.Color MenuItemSelected            => Hover;
        public override System.Drawing.Color ImageMarginGradientBegin    => DropBg;
        public override System.Drawing.Color ImageMarginGradientMiddle   => DropBg;
        public override System.Drawing.Color ImageMarginGradientEnd      => DropBg;

        // ==== 菜单项选中/按下（修“选中变白”的关键）====
        public override System.Drawing.Color MenuItemSelectedGradientBegin => Hover;
        public override System.Drawing.Color MenuItemSelectedGradientEnd   => Hover;
        public override System.Drawing.Color MenuItemPressedGradientBegin  => Pressed;
        public override System.Drawing.Color MenuItemPressedGradientMiddle => Pressed;
        public override System.Drawing.Color MenuItemPressedGradientEnd    => Pressed;

        // ==== 顶级菜单栏背景（MenuStrip 生效，悬停/选中不再发白）====
        public override System.Drawing.Color MenuStripGradientBegin => BarBg;
        public override System.Drawing.Color MenuStripGradientEnd   => BarBg;

        // ==== 工具栏（ToolStrip）====
        public override System.Drawing.Color ToolStripGradientBegin        => BarBg;
        public override System.Drawing.Color ToolStripGradientMiddle       => BarBg;
        public override System.Drawing.Color ToolStripGradientEnd          => BarBg;
        public override System.Drawing.Color ToolStripBorder               => BarBg;
        public override System.Drawing.Color ButtonSelectedHighlight        => Hover;
        public override System.Drawing.Color ButtonSelectedHighlightBorder  => Border;
        public override System.Drawing.Color ButtonPressedHighlight         => Pressed;
        public override System.Drawing.Color ButtonPressedHighlightBorder   => Border;
        public override System.Drawing.Color ButtonCheckedHighlight         => Hover;
        public override System.Drawing.Color ButtonCheckedHighlightBorder   => Border;

        // ==== 分隔线 ====
        public override System.Drawing.Color SeparatorDark  => Border;
        public override System.Drawing.Color SeparatorLight => Border;

    }
}
