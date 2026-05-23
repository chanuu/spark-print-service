namespace SparkPrintService.Models;

public class PrinterInfo
{
    public string Name { get; set; } = "";
    public string Port { get; set; } = "";
    public string Type { get; set; } = ""; // USB | NETWORK | LOCAL | FILE
}
