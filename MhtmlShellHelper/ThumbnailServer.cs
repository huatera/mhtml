using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;

namespace MhtmlShellHelper;

public static class ThumbnailServer
{
    const string PIPE_NAME = "MhtmlThumb";
    const int VIEWPORT_W = 1024;
    const int VIEWPORT_H = 1024;
    const int IDLE_TIMEOUT_MS = 60000;
    const int WS_POPUP = unchecked((int)0x80000000);
    const int WS_CLIPCHILDREN = 0x02000000;
    const int SW_HIDE = 0;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName,
        int dwStyle, int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    static CoreWebView2Controller? controller;
    static IntPtr hwnd = IntPtr.Zero;

    // 本进程专用的 WebView2 user data folder（每进程独占，符合 WebView2 一 UDF 一 Environment 约束）
    static readonly string UdfPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData", "LocalLow", "MhtmlPreviewShim",
        "ThumbServerWV2-" + Environment.ProcessId);

    static void Log(string msg)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AppData", "LocalLow", "MhtmlPreviewShim");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "mhtml-thumb.log"),
                $"[{DateTime.Now:HH:mm:ss.fff}] PID={Environment.ProcessId} SERVER {msg}\r\n");
        }
        catch { }
    }

    public static void Run()
    {
        Log("Run start");
        Program.CleanupStaleUdfDirs();

        hwnd = CreateWindowExW(0, "STATIC", "MhtmlThumbServerHost",
            WS_POPUP | WS_CLIPCHILDREN,
            -32000, -32000, VIEWPORT_W, VIEWPORT_H,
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

        var kickoff = new System.Windows.Forms.Timer { Interval = 1 };
        EventHandler? handler = null;
        handler = async (s, e) =>
        {
            kickoff.Stop();
            kickoff.Tick -= handler;
            kickoff.Dispose();

            try
            {
                await InitControllerAsync();
                await PipeLoopAsync();
            }
            catch (Exception ex)
            {
                Log("main EX: " + ex);
            }
            finally
            {
                Application.ExitThread();
            }
        };

        kickoff.Tick += handler;
        kickoff.Start();

        Application.Run();

        try { controller?.Close(); } catch { }
        try { DestroyWindow(hwnd); } catch { }

        CleanupUdf();

        Log("Run end");
    }

    // 退出时删掉本进程的 UDF，避免目录无限堆积。失败就重试几次（msedgewebview2 可能还没退干净）
    static void CleanupUdf()
    {
        try
        {
            if (!Directory.Exists(UdfPath)) return;
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                try
                {
                    Directory.Delete(UdfPath, recursive: true);
                    Log($"UDF cleaned: {UdfPath}");
                    return;
                }
                catch (Exception ex)
                {
                    Log($"UDF cleanup attempt {attempt} failed: {ex.Message}");
                    Thread.Sleep(400);
                }
            }
            Log($"UDF cleanup gave up, left: {UdfPath}");
        }
        catch (Exception ex)
        {
            Log("CleanupUdf EX: " + ex.Message);
        }
    }

    static async Task InitControllerAsync()
    {
        Log("Creating env...");
        string udf = UdfPath;

        Directory.CreateDirectory(udf);

        var env = await CoreWebView2Environment.CreateAsync(null, udf);

        Log("Creating controller once...");
        controller = await env.CreateCoreWebView2ControllerAsync(hwnd);
        controller.Bounds = new Rectangle(0, 0, VIEWPORT_W, VIEWPORT_H);
        controller.IsVisible = true;

        Log("controller ready");
    }

    static async Task PipeLoopAsync()
    {
        while (true)
        {
            using var pipe = new NamedPipeServerStream(
                PIPE_NAME,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            Log("waiting for client...");

            using var idleCts = new CancellationTokenSource(IDLE_TIMEOUT_MS);

            try
            {
                await pipe.WaitForConnectionAsync(idleCts.Token);
            }
            catch (OperationCanceledException)
            {
                Log("idle timeout, exiting");
                break;
            }

            Log("client connected");

            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true)
                {
                    AutoFlush = true
                };

                string? cxLine = await reader.ReadLineAsync();
                string? inFile = await reader.ReadLineAsync();
                string? outFile = await reader.ReadLineAsync();

                if (!int.TryParse(cxLine, out int cx) ||
                    string.IsNullOrEmpty(inFile) ||
                    string.IsNullOrEmpty(outFile))
                {
                    Log("bad request");
                    await writer.WriteLineAsync("ERR:bad-request");
                    continue;
                }

                Log($"request cx={cx} in={inFile} out={outFile}");

                var sw = Stopwatch.StartNew();
                try
                {
                    await ProcessOneAsync(cx, inFile, outFile);
                    sw.Stop();
                    Log($"OK in {sw.ElapsedMilliseconds}ms");
                    await writer.WriteLineAsync("OK");
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    Log($"process EX after {sw.ElapsedMilliseconds}ms: {ex.Message}");
                    await writer.WriteLineAsync("ERR:" + ex.Message.Replace("\r", " ").Replace("\n", " "));
                }
            }
            catch (Exception ex)
            {
                Log("pipe EX: " + ex.Message);
            }
            finally
            {
                try { pipe.Disconnect(); } catch { }
            }
        }
    }

    static async Task ProcessOneAsync(int cx, string inFile, string outFile)
    {
        if (controller == null)
            throw new InvalidOperationException("controller is null");

        var wv = controller.CoreWebView2;

        var navDone = new TaskCompletionSource<bool>();
        var domReady = new TaskCompletionSource<bool>();

        EventHandler<CoreWebView2NavigationCompletedEventArgs>? navH = null;
        EventHandler<CoreWebView2DOMContentLoadedEventArgs>? domH = null;

        navH = (s, e) =>
        {
            Log($"NavDone success={e.IsSuccess} err={e.WebErrorStatus}");
            navDone.TrySetResult(e.IsSuccess);
        };

        domH = (s, e) =>
        {
            Log("DOMContentLoaded");
            domReady.TrySetResult(true);
        };

        wv.NavigationCompleted += navH;
        wv.DOMContentLoaded += domH;

        try
        {
            string uri = new Uri(inFile).AbsoluteUri;
            Log("Navigate " + uri);
            wv.Navigate(uri);

            long start = Environment.TickCount64;
            var winner = await Task.WhenAny(domReady.Task, navDone.Task, Task.Delay(1500));
            long waited = Environment.TickCount64 - start;

            if (winner == domReady.Task)
            {
                Log($"DOM ready after {waited}ms; wait 250ms");
                await Task.Delay(250);
            }
            else if (winner == navDone.Task)
            {
                Log($"NavDone after {waited}ms; wait 150ms");
                await Task.Delay(150);
            }
            else
            {
                Log($"hard timeout after {waited}ms; capture current viewport");
            }

            using var ms = new MemoryStream();
            Log("CapturePreviewAsync...");
            await wv.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
            ms.Position = 0;
            Log($"captured bytes={ms.Length}");

            using var srcBmp = new Bitmap(ms);
            Log($"src size={srcBmp.Width}x{srcBmp.Height}, target cx={cx}");

            using var dstBmp = ThumbnailScaler.Scale(srcBmp, cx, "direct");
            Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
            dstBmp.Save(outFile, System.Drawing.Imaging.ImageFormat.Png);
            Log("saved to " + outFile);
        }
        finally
        {
            wv.NavigationCompleted -= navH;
            wv.DOMContentLoaded -= domH;
            try { wv.Navigate("about:blank"); } catch { }
        }
    }
}

