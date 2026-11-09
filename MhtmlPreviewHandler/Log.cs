using System;
using System.IO;

namespace MhtmlPreviewHandler;

internal static class Log
{
    private static readonly string LogPath = @"C:\Temp\mhtml-preview.log";
    private static readonly object _lock = new();

    public static void Write(string msg)
    {
        try
        {
            Directory.CreateDirectory(@"C:\Temp");
            lock (_lock)
            {
                File.AppendAllText(LogPath,
                    $"[{DateTime.Now:HH:mm:ss.fff}] PID={Environment.ProcessId} {msg}{Environment.NewLine}");
            }
        }
        catch { }
    }
}
