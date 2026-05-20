using System.Net.Sockets;
using System.Text;

namespace SparkPrintService.Printers;

public static class NetworkPrinter
{
    public static void Print(string ipAddress, int port, string content)
    {
        TcpClient client;
        try
        {
            client = new TcpClient(ipAddress, port);
        }
        catch (SocketException ex)
        {
            throw new InvalidOperationException($"Cannot connect to printer at {ipAddress}:{port} — {ex.Message}", ex);
        }

        using (client)
        {
            var stream = client.GetStream();

            var statusError = QueryOfflineStatus(stream);
            if (statusError != null)
                throw new InvalidOperationException($"Printer not ready: {statusError}");

            byte[] data = Encoding.ASCII.GetBytes(
                "\x1B\x40" +           // Init printer (ESC @)
                content +
                "\n\n\n" +             // Line feeds before cut
                "\x1D\x56\x41\x00"     // Full cut
            );

            try
            {
                stream.Write(data, 0, data.Length);
                stream.Flush();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Print failed for {ipAddress}:{port} — {ex.Message}", ex);
            }
        }
    }

    // Sends DLE EOT n=2 (offline status request) and parses the 1-byte response.
    // Returns an error string if the printer reports a fault; null if ready or unresponsive.
    private static string? QueryOfflineStatus(NetworkStream stream)
    {
        try
        {
            stream.Write(new byte[] { 0x10, 0x04, 0x02 }, 0, 3);
            stream.Flush();

            stream.ReadTimeout = 800;
            int b = stream.ReadByte();

            if (b == -1 || (b & 0x93) != 0x02) return null;

            byte status = (byte)b;
            if ((status & 0x04) != 0) return "Cover open";
            if ((status & 0x20) != 0) return "Paper end";
            if ((status & 0x40) != 0) return "Printer error";
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        finally
        {
            stream.ReadTimeout = System.Threading.Timeout.Infinite;
        }
    }

    public static bool IsPrinterOnline(string ipAddress, int port, int timeoutMs = 2000)
    {
        try
        {
            using var client = new TcpClient();
            var result = client.BeginConnect(ipAddress, port, null, null);
            bool success = result.AsyncWaitHandle.WaitOne(timeoutMs);
            if (!success) return false;
            client.EndConnect(result);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
