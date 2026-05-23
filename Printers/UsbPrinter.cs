using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text;

namespace SparkPrintService.Printers;

public static class UsbPrinter
{
    // ── Win32 raw spooler API ─────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private class DocInfoA
    {
        [MarshalAs(UnmanagedType.LPStr)] public string DocName = "ESC/POS";
        [MarshalAs(UnmanagedType.LPStr)] public string? OutputFile;
        [MarshalAs(UnmanagedType.LPStr)] public string DataType = "RAW";
    }

    [DllImport("winspool.Drv", EntryPoint = "OpenPrinterA", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern bool OpenPrinter(string szPrinter, out IntPtr hPrinter, IntPtr pd);

    [DllImport("winspool.Drv", EntryPoint = "ClosePrinter")]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.Drv", EntryPoint = "StartDocPrinterA", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int StartDocPrinter(IntPtr hPrinter, int level, [In, MarshalAs(UnmanagedType.LPStruct)] DocInfoA di);

    [DllImport("winspool.Drv", EntryPoint = "EndDocPrinter")]
    private static extern bool EndDocPrinter(IntPtr hPrinter);

    [DllImport("winspool.Drv", EntryPoint = "StartPagePrinter")]
    private static extern bool StartPagePrinter(IntPtr hPrinter);

    [DllImport("winspool.Drv", EntryPoint = "EndPagePrinter")]
    private static extern bool EndPagePrinter(IntPtr hPrinter);

    [DllImport("winspool.Drv", EntryPoint = "WritePrinter", SetLastError = true)]
    private static extern bool WritePrinter(IntPtr hPrinter, IntPtr pBytes, int dwCount, out int dwWritten);

    // ── Public print API ─────────────────────────────────────────────────────

    public static void Print(string printerName, string content)
    {
        byte[] data = Encoding.ASCII.GetBytes(
            "\x1B\x40" +           // ESC @ — init printer
            content +
            "\n\n\n" +             // line feeds before cut
            "\x1D\x56\x41\x00"    // GS V A — full cut
        );
        PrintRaw(printerName, data);
    }

    public static void PrintRaw(string printerName, byte[] data)
    {
        if (!OpenPrinter(printerName.Trim(), out var hPrinter, IntPtr.Zero))
            throw new InvalidOperationException(
                $"Cannot open printer '{printerName}' — Win32 error {Marshal.GetLastWin32Error()}. " +
                "Ensure the printer is installed and the name is exact.");
        try
        {
            if (StartDocPrinter(hPrinter, 1, new DocInfoA()) == 0)
                throw new InvalidOperationException($"StartDocPrinter failed ({Marshal.GetLastWin32Error()})");
            try
            {
                StartPagePrinter(hPrinter);

                var ptr = Marshal.AllocCoTaskMem(data.Length);
                try
                {
                    Marshal.Copy(data, 0, ptr, data.Length);
                    if (!WritePrinter(hPrinter, ptr, data.Length, out _))
                        throw new InvalidOperationException($"WritePrinter failed ({Marshal.GetLastWin32Error()})");
                }
                finally { Marshal.FreeCoTaskMem(ptr); }

                EndPagePrinter(hPrinter);
            }
            finally { EndDocPrinter(hPrinter); }
        }
        finally { ClosePrinter(hPrinter); }
    }

    // ── Printer discovery via registry ────────────────────────────────────────

    public static List<SparkPrintService.Models.PrinterInfo> GetInstalledPrinters()
    {
        var list = new List<SparkPrintService.Models.PrinterInfo>();
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\Print\Printers");
        if (key == null) return list;

        foreach (var name in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(name);
            var port = sub?.GetValue("Port")?.ToString() ?? "";
            list.Add(new SparkPrintService.Models.PrinterInfo
            {
                Name = name,
                Port = port,
                Type = ClassifyPort(port)
            });
        }

        return list;
    }

    private static string ClassifyPort(string port)
    {
        if (port.StartsWith("USB", StringComparison.OrdinalIgnoreCase))  return "USB";
        if (port.StartsWith("IP_", StringComparison.OrdinalIgnoreCase) ||
            port.StartsWith("\\\\", StringComparison.OrdinalIgnoreCase)) return "NETWORK";
        if (port.Equals("FILE:", StringComparison.OrdinalIgnoreCase))    return "FILE";
        return "LOCAL";
    }
}
