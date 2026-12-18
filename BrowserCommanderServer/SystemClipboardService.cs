using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BrowserCommanderServer;

public interface IClipboardService
{
    Task<string> ReadTextAsync(CancellationToken cancellationToken);
    Task WriteTextAsync(string text, CancellationToken cancellationToken);
}

internal sealed class ClipboardException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed class SystemClipboardService : IClipboardService
{
    private readonly SemaphoreSlim _gate = new(1);

    public Task<string> ReadTextAsync(CancellationToken cancellationToken) =>
        ExecuteAsync(null, cancellationToken);

    public async Task WriteTextAsync(string text, CancellationToken cancellationToken) =>
        _ = await ExecuteAsync(text, cancellationToken);

    private async Task<string> ExecuteAsync(string? text, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (OperatingSystem.IsWindows())
                return await WindowsAsync(text, token);
            if (OperatingSystem.IsMacOS())
                return await RunAsync(text is null ? "/usr/bin/pbpaste" : "/usr/bin/pbcopy", [], text, token);
            if (OperatingSystem.IsLinux())
            {
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                    return await RunAsync(text is null ? "wl-paste" : "wl-copy",
                        text is null ? ["--no-newline", "--type", "text"] : ["--type", "text/plain;charset=utf-8"], text, token);
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
                    return await RunAsync("xclip", ["-selection", "clipboard", text is null ? "-out" : "-in"], text, token);
                throw new ClipboardException("clipboard_unavailable");
            }
            throw new ClipboardException("clipboard_not_supported");
        }
        finally { _gate.Release(); }
    }

    private static async Task<string> RunAsync(string executable, string[] arguments, string? text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true
        }};
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        try { process.Start(); }
        catch (System.ComponentModel.Win32Exception) { throw new ClipboardException("clipboard_unavailable"); }
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            if (text is not null) await process.StandardInput.WriteAsync(text.AsMemory(), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            var value = await output;
            await error;
            if (process.ExitCode != 0) throw new ClipboardException("clipboard_operation_failed");
            return value;
        }
        finally
        {
            if (!process.HasExited)
                try { process.Kill(true); } catch (InvalidOperationException) { }
        }
    }

    private static async Task<string> WindowsAsync(string? text, CancellationToken token)
    {
        // A message-only owner window is needed for EmptyClipboard/SetClipboardData.
        // Keep all native calls on one thread and retry clipboard contention.
        return await Task.Run(() =>
        {
            var owner = CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (owner == IntPtr.Zero) throw new ClipboardException("clipboard_unavailable");
            try
            {
                while (!OpenClipboard(owner))
                {
                    token.ThrowIfCancellationRequested();
                    token.WaitHandle.WaitOne(20);
                }
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (text is null)
                    {
                        if (!IsClipboardFormatAvailable(13)) return "";
                        var handle = GetClipboardData(13);
                        if (handle == IntPtr.Zero) throw new ClipboardException("clipboard_operation_failed");
                        var pointer = GlobalLock(handle);
                        if (pointer == IntPtr.Zero) throw new ClipboardException("clipboard_operation_failed");
                        try { return Marshal.PtrToStringUni(pointer) ?? ""; }
                        finally { GlobalUnlock(handle); }
                    }
                    if (text.Contains('\0')) throw new ClipboardException("clipboard_operation_failed");
                    var bytes = Encoding.Unicode.GetBytes(text + "\0");
                    var memory = GlobalAlloc(2, (UIntPtr)bytes.Length);
                    if (memory == IntPtr.Zero) throw new ClipboardException("clipboard_operation_failed");
                    try
                    {
                        var pointer = GlobalLock(memory);
                        if (pointer == IntPtr.Zero) throw new ClipboardException("clipboard_operation_failed");
                        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
                        finally { GlobalUnlock(memory); }
                        if (!EmptyClipboard() || SetClipboardData(13, memory) == IntPtr.Zero)
                            throw new ClipboardException("clipboard_operation_failed");
                        memory = IntPtr.Zero;
                        return "";
                    }
                    finally { if (memory != IntPtr.Zero) GlobalFree(memory); }
                }
                finally { CloseClipboard(); }
            }
            finally { DestroyWindow(owner); }
        }, token);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr memory);
}
