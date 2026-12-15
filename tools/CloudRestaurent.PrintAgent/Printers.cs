using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CloudRestaurent.PrintAgent;

/// <summary>Gets bytes to a printer: a Windows print queue by name, or a socket.</summary>
public static class Printers
{
    /// <summary>The printers installed for the signed-in Windows user.</summary>
    public static IReadOnlyList<string> Installed()
    {
        if (!OperatingSystem.IsWindows()) return [];
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\Devices");
        return key?.GetValueNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList() ?? [];
    }

    public static async Task SendAsync(string printer, byte[] data, CancellationToken ct)
    {
        if (printer.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(printer);
            using var client = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(uri.Host, uri.Port > 0 ? uri.Port : 9100, timeout.Token);
            await using var stream = client.GetStream();
            await stream.WriteAsync(data, timeout.Token);
            await stream.FlushAsync(timeout.Token);
            return;
        }

        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("Printing to a named printer needs Windows. Use tcp://host:port instead.");

        // RAW: hand the bytes to the queue untouched, bypassing the driver's page layout.
        // That is what makes a thermal printer print instantly and cut where told.
        await Task.Run(() => SendRaw(printer, data), ct);
    }

    private static void SendRaw(string printer, byte[] data)
    {
        if (!OpenPrinter(printer, out var handle, IntPtr.Zero))
            throw new InvalidOperationException(
                $"Windows has no printer named \"{printer}\" (error {Marshal.GetLastWin32Error()}). Check the name in Settings > Printers.");
        try
        {
            var doc = new DocInfo { Name = "CloudRestaurent slip", DataType = "RAW" };
            if (StartDocPrinter(handle, 1, ref doc) == 0) throw Fail("start a print job on", printer);
            try
            {
                if (!StartPagePrinter(handle)) throw Fail("start a page on", printer);
                var buffer = Marshal.AllocHGlobal(data.Length);
                try
                {
                    Marshal.Copy(data, 0, buffer, data.Length);
                    if (!WritePrinter(handle, buffer, data.Length, out var written) || written != data.Length)
                        throw Fail("write to", printer);
                }
                finally { Marshal.FreeHGlobal(buffer); }
                EndPagePrinter(handle);
            }
            finally { EndDocPrinter(handle); }
        }
        finally { ClosePrinter(handle); }
    }

    private static InvalidOperationException Fail(string what, string printer) =>
        new($"Could not {what} \"{printer}\" (Windows error {Marshal.GetLastWin32Error()}). Is it switched on and connected?");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfo
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string? OutputFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string DataType;
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinter(string name, out IntPtr handle, IntPtr defaults);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool ClosePrinter(IntPtr handle);
    [DllImport("winspool.drv", EntryPoint = "StartDocPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int StartDocPrinter(IntPtr handle, int level, ref DocInfo info);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool EndDocPrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool StartPagePrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool EndPagePrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)] private static extern bool WritePrinter(IntPtr handle, IntPtr bytes, int count, out int written);
}
