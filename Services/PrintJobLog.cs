using SparkPrintService.Models;

namespace SparkPrintService.Services;

public static class PrintJobLog
{
    private static readonly object _lock = new();
    private static readonly List<PrintJobRecord> _jobs = new();
    private static int _counter;

    public static void Record(string ip, int port, int copies, bool success, string? error = null)
    {
        lock (_lock)
        {
            _jobs.Insert(0, new PrintJobRecord
            {
                Id = ++_counter,
                Timestamp = DateTime.Now,
                Ip = ip,
                Port = port,
                Copies = copies,
                Success = success,
                Error = error
            });
            if (_jobs.Count > 100)
                _jobs.RemoveAt(_jobs.Count - 1);
        }
    }

    public static List<PrintJobRecord> GetAll()
    {
        lock (_lock) return _jobs.ToList();
    }

    public static (int total, int success, int failed) GetStats()
    {
        lock (_lock)
        {
            int total = _jobs.Count;
            int ok = _jobs.Count(j => j.Success);
            return (total, ok, total - ok);
        }
    }
}
