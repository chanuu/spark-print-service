namespace SparkPrintService.Models;

public class WsRequest
{
    public string Action { get; set; } = "";
    public string? ApiKey { get; set; }
    public string? Ip { get; set; }
    public int? Port { get; set; }
    public string? Data { get; set; }
    public int? Copies { get; set; }
    public string? PrinterName { get; set; }  // for USB / local printer actions
}
