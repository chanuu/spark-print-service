namespace SparkPrintService.Models;

public class PrintJobRecord
{
    public int Id { get; init; }
    public DateTime Timestamp { get; init; }
    public string Ip { get; init; } = "";
    public int Port { get; init; }
    public int Copies { get; init; }
    public bool Success { get; init; }
    public string? Error { get; init; }
}
