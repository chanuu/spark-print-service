using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using SparkPrintService.Models;
using SparkPrintService.Printers;
using SparkPrintService.Services;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

static void WriteStartupLog(string message)
{
    try
    {
        var logFile = Path.Combine(AppContext.BaseDirectory, "startup-error.log");
        File.AppendAllText(logFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
    }
    catch { }
    try { EventLog.WriteEntry("Application", $"SparkPrintService: {message}", EventLogEntryType.Error, 1001); }
    catch { }
}

AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    WriteStartupLog($"UNHANDLED EXCEPTION: {e.ExceptionObject}");

const string ApiKey = "z4F2XG2YJ0lq9r7zY0bYvK5P2nQm8C6A4ZcJ5m1pU0s=";
const string ListenUrl = "http://localhost:5152";

var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true
};

try { Console.Title = "Spark Print Service"; } catch { }
try { Console.WriteLine($"Starting Spark Print Service on {ListenUrl} ..."); } catch { }

var startTime = DateTime.Now;

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService();
builder.Host.UseContentRoot(AppContext.BaseDirectory); // required so appsettings.json is found when running as a service
builder.WebHost.UseUrls(ListenUrl);

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

// ── Dashboard (HTTP, served from same origin — no CORS) ──────────────────────

app.MapGet("/dashboard", async (HttpContext ctx) =>
{
    ctx.Response.ContentType = "text/html; charset=utf-8";
    await ctx.Response.WriteAsync(BuildDashboard());
});

app.MapGet("/dashboard/stats", () =>
{
    var uptime = DateTime.Now - startTime;
    var uptimeStr = uptime.TotalHours >= 1
        ? $"{(int)uptime.TotalHours}h {uptime.Minutes}m"
        : $"{uptime.Minutes}m {uptime.Seconds}s";
    var (total, success, failed) = PrintJobLog.GetStats();
    return Results.Ok(new { uptimeStr, total, success, failed, jobs = PrintJobLog.GetAll() });
});

app.MapGet("/dashboard/printer-status/{ip}/{port:int}", (string ip, int port) =>
{
    bool online = NetworkPrinter.IsPrinterOnline(ip, port);
    return online
        ? Results.Ok(new { ip, port, status = "ONLINE" })
        : Results.Problem(
            title: "Printer Offline",
            detail: $"Printer at {ip}:{port} is not reachable",
            statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapGet("/dashboard/test-print/{ip}/{port:int}", (string ip, int port) =>
{
    var content =
        "\n================================\n" +
        "         TEST PRINT\n" +
        "================================\n" +
        $"Printer : {ip}:{port}\n" +
        $"Time    : {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
        "================================\n" +
        "           ** OK **\n";
    try
    {
        NetworkPrinter.Print(ip, port, content);
        PrintJobLog.Record(ip, port, 1, true);
        return Results.Ok(new { success = true });
    }
    catch (Exception ex)
    {
        PrintJobLog.Record(ip, port, 1, false, ex.Message);
        return Results.Problem(
            title: "Test Print Failed",
            detail: ex.Message,
            statusCode: StatusCodes.Status502BadGateway);
    }
});

// ── USB / local printer endpoints (dashboard) ────────────────────────────────

app.MapGet("/dashboard/printers", () =>
    Results.Ok(UsbPrinter.GetInstalledPrinters()));

app.MapGet("/dashboard/test-print-usb/{printerName}", (string printerName) =>
{
    var name = Uri.UnescapeDataString(printerName);
    var content =
        "\n================================\n" +
        "         TEST PRINT\n" +
        "================================\n" +
        $"Printer : {name}\n" +
        $"Time    : {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
        "================================\n" +
        "           ** OK **\n";
    try
    {
        UsbPrinter.Print(name, content);
        PrintJobLog.Record(name, 0, 1, true);
        return Results.Ok(new { success = true });
    }
    catch (Exception ex)
    {
        PrintJobLog.Record(name, 0, 1, false, ex.Message);
        return Results.Problem(
            title: "Test Print Failed",
            detail: ex.Message,
            statusCode: StatusCodes.Status502BadGateway);
    }
});

// ── WebSocket endpoint (replaces the HTTP REST API) ──────────────────────────

app.MapGet("/ws", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsync($"WebSocket connection required — connect to ws://localhost:5152/ws");
        return;
    }
    using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
    await RunSession(ws);
});

try
{
    app.Run();
}
catch (Exception ex)
{
    WriteStartupLog($"STARTUP FAILED: {ex}");
    throw;
}

// ─────────────────────────────────────────────────────────────────────────────
// WebSocket session: receive messages, dispatch, reply
// ─────────────────────────────────────────────────────────────────────────────
async Task RunSession(WebSocket ws)
{
    var buf = new byte[65536]; // 64 KB — enough for any reasonable print payload
    try
    {
        while (ws.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                ms.Write(buf, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Close)
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                break;
            }

            var reply = Dispatch(Encoding.UTF8.GetString(ms.ToArray()));
            var bytes = Encoding.UTF8.GetBytes(reply);
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }
    }
    catch (WebSocketException) { }
    catch (OperationCanceledException) { }
}

// ─────────────────────────────────────────────────────────────────────────────
// Message dispatcher
// ─────────────────────────────────────────────────────────────────────────────
string Dispatch(string json)
{
    WsRequest? req;
    try { req = JsonSerializer.Deserialize<WsRequest>(json, jsonOptions); }
    catch (JsonException ex) { return Fail($"Invalid JSON: {ex.Message}"); }

    if (req is null) return Fail("Empty request");

    // Every action except ping requires the API key
    if (!string.Equals(req.Action, "ping", StringComparison.OrdinalIgnoreCase) && req.ApiKey != ApiKey)
        return Fail("Unauthorized");

    return (req.Action ?? "").ToLowerInvariant() switch
    {
        "ping"            => Ok(new { pong = true, serverTime = DateTime.Now }),
        // network printer actions
        "print"           => DoPrint(req),
        "status"          => DoStatus(req),
        "test_print"      => DoTestPrint(req),
        // usb / local printer actions
        "list_printers"   => Ok(new { success = true, printers = UsbPrinter.GetInstalledPrinters() }),
        "print_usb"       => DoPrintUsb(req),
        "test_print_usb"  => DoTestPrintUsb(req),
        // general
        "jobs"            => Ok(new { success = true, jobs = PrintJobLog.GetAll() }),
        "stats"           => DoStats(),
        _                 => Fail($"Unknown action '{req.Action}'")
    };
}

string DoPrint(WsRequest req)
{
    if (string.IsNullOrWhiteSpace(req.Ip)) return Fail("ip is required");
    int port = req.Port ?? 9100;
    int copies = Math.Max(1, req.Copies ?? 1);
    try
    {
        for (int i = 0; i < copies; i++)
            NetworkPrinter.Print(req.Ip, port, req.Data ?? "");
        PrintJobLog.Record(req.Ip, port, copies, true);
        return Ok(new { success = true });
    }
    catch (Exception ex)
    {
        PrintJobLog.Record(req.Ip, port, copies, false, ex.Message);
        return Fail(ex.Message);
    }
}

string DoStatus(WsRequest req)
{
    if (string.IsNullOrWhiteSpace(req.Ip)) return Fail("ip is required");
    int port = req.Port ?? 9100;
    bool online = NetworkPrinter.IsPrinterOnline(req.Ip, port);
    return Ok(new { success = true, ip = req.Ip, port, status = online ? "ONLINE" : "OFFLINE" });
}

string DoTestPrint(WsRequest req)
{
    if (string.IsNullOrWhiteSpace(req.Ip)) return Fail("ip is required");
    int port = req.Port ?? 9100;
    var content =
        "\n================================\n" +
        "         TEST PRINT\n" +
        "================================\n" +
        $"Printer : {req.Ip}:{port}\n" +
        $"Time    : {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
        "================================\n" +
        "           ** OK **\n";
    try
    {
        NetworkPrinter.Print(req.Ip, port, content);
        PrintJobLog.Record(req.Ip, port, 1, true);
        return Ok(new { success = true });
    }
    catch (Exception ex)
    {
        PrintJobLog.Record(req.Ip, port, 1, false, ex.Message);
        return Fail(ex.Message);
    }
}

string DoPrintUsb(WsRequest req)
{
    if (string.IsNullOrWhiteSpace(req.PrinterName)) return Fail("printerName is required");
    int copies = Math.Max(1, req.Copies ?? 1);
    try
    {
        for (int i = 0; i < copies; i++)
            UsbPrinter.Print(req.PrinterName, req.Data ?? "");
        PrintJobLog.Record(req.PrinterName, 0, copies, true);
        return Ok(new { success = true });
    }
    catch (Exception ex)
    {
        PrintJobLog.Record(req.PrinterName, 0, copies, false, ex.Message);
        return Fail(ex.Message);
    }
}

string DoTestPrintUsb(WsRequest req)
{
    if (string.IsNullOrWhiteSpace(req.PrinterName)) return Fail("printerName is required");
    var content =
        "\n================================\n" +
        "         TEST PRINT\n" +
        "================================\n" +
        $"Printer : {req.PrinterName}\n" +
        $"Time    : {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
        "================================\n" +
        "           ** OK **\n";
    try
    {
        UsbPrinter.Print(req.PrinterName, content);
        PrintJobLog.Record(req.PrinterName, 0, 1, true);
        return Ok(new { success = true });
    }
    catch (Exception ex)
    {
        PrintJobLog.Record(req.PrinterName, 0, 1, false, ex.Message);
        return Fail(ex.Message);
    }
}

string DoStats()
{
    var uptime = DateTime.Now - startTime;
    var uptimeStr = uptime.TotalHours >= 1
        ? $"{(int)uptime.TotalHours}h {uptime.Minutes}m"
        : $"{uptime.Minutes}m {uptime.Seconds}s";
    var (total, ok, fail) = PrintJobLog.GetStats();
    return Ok(new { success = true, uptimeStr, total, successful = ok, failed = fail });
}

string Ok(object data) => JsonSerializer.Serialize(data, jsonOptions);
string Fail(string msg) => JsonSerializer.Serialize(new { success = false, error = msg }, jsonOptions);

// ─────────────────────────────────────────────────────────────────────────────
// Dashboard HTML
// ─────────────────────────────────────────────────────────────────────────────
string BuildDashboard()
{
    var jobs = PrintJobLog.GetAll();
    var (total, success, failed) = PrintJobLog.GetStats();
    var uptime = DateTime.Now - startTime;
    var uptimeStr = uptime.TotalHours >= 1
        ? $"{(int)uptime.TotalHours}h {uptime.Minutes}m"
        : $"{uptime.Minutes}m {uptime.Seconds}s";

    var rows = jobs.Count == 0
        ? "<tr><td colspan='6' style='text-align:center;color:#aaa;padding:24px'>No print jobs yet</td></tr>"
        : string.Concat(jobs.Select(j => $$"""
            <tr>
              <td>{{j.Id}}</td>
              <td>{{j.Timestamp:HH:mm:ss}}</td>
              <td>{{j.Ip}}:{{j.Port}}</td>
              <td>{{j.Copies}}</td>
              <td class="{{(j.Success ? "ok" : "fail")}}">{{(j.Success ? "OK" : "FAILED")}}</td>
              <td class="err">{{WebUtility.HtmlEncode(j.Error ?? "")}}</td>
            </tr>
            """));

    return $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="UTF-8">
          <title>Spark Print Service</title>
          <style>
            *{box-sizing:border-box;margin:0;padding:0}
            body{font-family:system-ui,sans-serif;background:#f0f2f5;color:#222}
            header{background:#1a1a2e;color:#fff;padding:18px 32px;display:flex;justify-content:space-between;align-items:center}
            header h1{font-size:1.2em;font-weight:600}
            header span{font-size:.85em;opacity:.6}
            main{padding:24px 32px;display:flex;flex-direction:column;gap:24px}
            .cards{display:flex;gap:16px}
            .card{background:#fff;border-radius:10px;padding:18px 24px;flex:1;box-shadow:0 1px 4px rgba(0,0,0,.08)}
            .card .num{font-size:2.2em;font-weight:700;line-height:1}
            .card .lbl{font-size:.8em;color:#888;margin-top:4px}
            .card.green .num{color:#16a34a}
            .card.red .num{color:#dc2626}
            .panel{background:#fff;border-radius:10px;padding:18px 24px;box-shadow:0 1px 4px rgba(0,0,0,.08)}
            .panel h2{font-size:.95em;font-weight:600;margin-bottom:14px;color:#333}
            .row{display:flex;gap:8px;align-items:center;flex-wrap:wrap}
            input[type=text],input[type=number]{padding:8px 12px;border:1px solid #ddd;border-radius:6px;font-size:.9em;outline:none}
            input[type=text]{width:200px}
            input[type=number]{width:90px}
            input:focus{border-color:#1a1a2e}
            button{padding:8px 18px;background:#1a1a2e;color:#fff;border:none;border-radius:6px;font-size:.9em;cursor:pointer}
            button:hover{background:#2d2d4e}
            button:disabled{opacity:.5;cursor:default}
            .badge{display:inline-flex;align-items:center;gap:6px;padding:6px 14px;border-radius:20px;font-size:.85em;font-weight:600}
            .badge.online{background:#dcfce7;color:#16a34a}
            .badge.offline{background:#fee2e2;color:#dc2626}
            .badge.checking{background:#f0f0f0;color:#888}
            .ws-box{background:#e0f2fe;border:1px solid #bae6fd;border-radius:8px;padding:14px 18px;font-size:.85em;color:#0c4a6e;line-height:1.8}
            .ws-box code{font-family:monospace;font-weight:700;background:#bae6fd;padding:2px 6px;border-radius:4px;word-break:break-all}
            table{width:100%;border-collapse:collapse}
            th{background:#1a1a2e;color:#fff;padding:10px 16px;text-align:left;font-size:.82em;font-weight:500;letter-spacing:.03em}
            th:first-child{border-radius:10px 0 0 0}
            th:last-child{border-radius:0 10px 0 0}
            td{padding:9px 16px;font-size:.88em;border-top:1px solid #f0f0f0}
            tr:hover td{background:#fafafa}
            .ok{color:#16a34a;font-weight:600}
            .fail{color:#dc2626;font-weight:600}
            .err{color:#666;font-size:.85em}
            .tbl-wrap{background:#fff;border-radius:10px;overflow:hidden;box-shadow:0 1px 4px rgba(0,0,0,.08)}
          </style>
        </head>
        <body>
          <header>
            <h1>Spark Print Service</h1>
            <span id="uptimeLabel">Uptime: {{uptimeStr}}</span>
          </header>
          <main>
            <div class="cards">
              <div class="card"><div class="num" id="statTotal">{{total}}</div><div class="lbl">Total Jobs</div></div>
              <div class="card green"><div class="num" id="statOk">{{success}}</div><div class="lbl">Successful</div></div>
              <div class="card red"><div class="num" id="statFail">{{failed}}</div><div class="lbl">Failed</div></div>
            </div>

            <div class="panel">
              <h2>WebSocket API Endpoint</h2>
              <div class="ws-box">
                Connect to: <code>ws://localhost:5152/ws</code><br>
                Send JSON — example print request:<br>
                <code>{"action":"print","apiKey":"z4F2XG2YJ0lq9r7zY0bYvK5P2nQm8C6A4ZcJ5m1pU0s=","ip":"192.168.1.100","port":9100,"data":"Hello\n","copies":1}</code><br>
                Network: <code>ping</code> &nbsp;·&nbsp; <code>print</code> &nbsp;·&nbsp; <code>status</code> &nbsp;·&nbsp; <code>test_print</code><br>
                USB/Local: <code>list_printers</code> &nbsp;·&nbsp; <code>print_usb</code> &nbsp;·&nbsp; <code>test_print_usb</code><br>
                General: <code>jobs</code> &nbsp;·&nbsp; <code>stats</code>
              </div>
            </div>

            <div class="panel">
              <h2>Network Printer</h2>
              <div class="row">
                <input id="ipInput" type="text" placeholder="192.168.1.100" />
                <input id="portInput" type="number" value="9100" min="1" max="65535" />
                <button id="checkBtn" onclick="checkStatus()">Check</button>
                <button id="printBtn" onclick="testPrint()" style="background:#0f766e">Test Print</button>
                <span id="statusBadge"></span>
              </div>
            </div>

            <div class="panel">
              <h2>USB / Local Printer</h2>
              <div class="row" style="margin-bottom:10px">
                <select id="usbSelect" style="padding:8px 12px;border:1px solid #ddd;border-radius:6px;font-size:.9em;min-width:280px;outline:none">
                  <option value="">— loading printers —</option>
                </select>
                <button onclick="loadPrinters()" style="background:#475569">Refresh</button>
                <button id="usbPrintBtn" onclick="testPrintUsb()" style="background:#0f766e">Test Print</button>
                <span id="usbBadge"></span>
              </div>
              <div id="printerList" style="font-size:.82em;color:#666"></div>
            </div>

            <div class="tbl-wrap">
              <table>
                <thead><tr><th>#</th><th>Time</th><th>Printer</th><th>Copies</th><th>Status</th><th>Error</th></tr></thead>
                <tbody id="jobTable">{{rows}}</tbody>
              </table>
            </div>
          </main>
          <script>
            setInterval(refreshData, 5000);
            loadPrinters();

            async function loadPrinters() {
              try {
                const r = await fetch('/dashboard/printers');
                if (!r.ok) return;
                const printers = await r.json();
                const sel = document.getElementById('usbSelect');
                sel.innerHTML = printers.length
                  ? printers.map(p => `<option value="${escHtml(p.name)}">${escHtml(p.name)} (${p.type} — ${p.port})</option>`).join('')
                  : '<option value="">No printers found</option>';
                document.getElementById('printerList').textContent =
                  `${printers.length} printer(s) found`;
              } catch (e) {
                document.getElementById('printerList').textContent = 'Failed to load printers';
              }
            }

            async function testPrintUsb() {
              const name = document.getElementById('usbSelect').value;
              const badge = document.getElementById('usbBadge');
              const btn = document.getElementById('usbPrintBtn');
              if (!name) return;
              btn.disabled = true;
              badge.className = 'badge checking';
              badge.textContent = 'Printing...';
              try {
                const r = await fetch(`/dashboard/test-print-usb/${encodeURIComponent(name)}`);
                if (r.ok) {
                  badge.className = 'badge online';
                  badge.textContent = 'Print sent';
                } else {
                  const d = await r.json().catch(() => ({}));
                  badge.className = 'badge offline';
                  badge.textContent = d.detail || 'Print failed';
                }
              } catch {
                badge.className = 'badge offline';
                badge.textContent = 'ERROR';
              } finally {
                btn.disabled = false;
              }
            }

            async function refreshData() {
              try {
                const r = await fetch('/dashboard/stats');
                if (!r.ok) return;
                const d = await r.json();
                document.getElementById('uptimeLabel').textContent = 'Uptime: ' + d.uptimeStr;
                document.getElementById('statTotal').textContent = d.total;
                document.getElementById('statOk').textContent = d.success;
                document.getElementById('statFail').textContent = d.failed;
                document.getElementById('jobTable').innerHTML = buildRows(d.jobs);
              } catch {}
            }

            function buildRows(jobs) {
              if (!jobs.length) return "<tr><td colspan='6' style='text-align:center;color:#aaa;padding:24px'>No print jobs yet</td></tr>";
              return jobs.map(j => `<tr>
                <td>${j.id}</td>
                <td>${new Date(j.timestamp).toLocaleTimeString()}</td>
                <td>${j.ip}:${j.port}</td>
                <td>${j.copies}</td>
                <td class="${j.success ? 'ok' : 'fail'}">${j.success ? 'OK' : 'FAILED'}</td>
                <td class="err">${escHtml(j.error || '')}</td>
              </tr>`).join('');
            }

            function escHtml(s) {
              return s.replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;');
            }

            async function testPrint() {
              const ip = document.getElementById('ipInput').value.trim();
              const port = document.getElementById('portInput').value || 9100;
              const badge = document.getElementById('statusBadge');
              const btn = document.getElementById('printBtn');
              if (!ip) return;
              btn.disabled = true;
              badge.className = 'badge checking';
              badge.textContent = 'Printing...';
              try {
                const r = await fetch(`/dashboard/test-print/${ip}/${port}`);
                if (r.ok) {
                  badge.className = 'badge online';
                  badge.textContent = 'Print sent';
                } else {
                  const d = await r.json().catch(() => ({}));
                  badge.className = 'badge offline';
                  badge.textContent = d.detail || 'Print failed';
                }
              } catch {
                badge.className = 'badge offline';
                badge.textContent = 'ERROR';
              } finally {
                btn.disabled = false;
              }
            }

            async function checkStatus() {
              const ip = document.getElementById('ipInput').value.trim();
              const port = document.getElementById('portInput').value || 9100;
              const badge = document.getElementById('statusBadge');
              const btn = document.getElementById('checkBtn');
              if (!ip) return;
              btn.disabled = true;
              badge.className = 'badge checking';
              badge.textContent = 'Checking...';
              try {
                const r = await fetch(`/dashboard/printer-status/${ip}/${port}`);
                badge.className = r.ok ? 'badge online' : 'badge offline';
                badge.textContent = r.ok ? 'ONLINE' : 'OFFLINE';
              } catch {
                badge.className = 'badge offline';
                badge.textContent = 'ERROR';
              } finally {
                btn.disabled = false;
              }
            }
          </script>
        </body>
        </html>
        """;
}
