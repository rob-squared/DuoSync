using System.Net;
using System.Reflection;
using System.Security;
using System.Text;
using DuoSync.Core.Runner;

namespace DuoSync.Core.Engine;

/// <summary>
/// Web interface + REST/JSON API for the engine.
///   /            full dashboard (password if set)        /status   read-only page (no password)
///   /control     run/stop page (optionally no password)  /rss      RSS feed of profile status
///   GET  /api/summary  /api/profiles[?category=&amp;state=&amp;local=1&amp;remote=1&amp;stale=1]  /api/profiles/{id}
///   GET  /api/history  /api/history/{id}  /api/categories  /api/nodes
///   POST /api/profiles/{id}/run|stop|pause|resume|enable|disable    POST /api/shutdown   POST /api/push   POST /api/reload
/// </summary>
public sealed class WebServer : IDisposable
{
    readonly SyncEngine _engine;
    readonly HttpListener _http = new();
    readonly CancellationTokenSource _cts = new();
    public string Prefix { get; }

    public WebServer(SyncEngine engine)
    {
        _engine = engine;
        var s = engine.Settings;
        Prefix = s.WebListenOnNetwork ? $"http://+:{s.WebPort}/" : $"http://localhost:{s.WebPort}/";
        _http.Prefixes.Add(Prefix);
    }

    public void Start()
    {
        _http.Start();
        _ = Task.Run(Loop);
    }

    async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _http.GetContextAsync(); }
            catch { if (_cts.IsCancellationRequested) return; continue; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    string Password => SecretProtector.Unprotect(_engine.Settings.WebPasswordProtected);

    bool Authorized(HttpListenerRequest req)
    {
        var pw = Password;
        if (pw.Length == 0) return true;
        var h = req.Headers["Authorization"];
        if (h == null || !h.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(h[6..]));
            var given = raw[(raw.IndexOf(':') + 1)..];
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(pw));
        }
        catch { return false; }
    }

    void Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request; var res = ctx.Response;
        try
        {
            var path = req.Url!.AbsolutePath.TrimEnd('/');
            if (path.Length == 0) path = "/";
            var method = req.HttpMethod;

            bool open = path is "/status" or "/rss" or "/favicon.ico"
                        || (path == "/control" || (method == "POST" && (path.EndsWith("/run") || path.EndsWith("/stop")))) && _engine.Settings.WebAllowControlWithoutPassword
                        || (path == "/api/summary" || path == "/api/profiles") && method == "GET" && req.QueryString["public"] == "1";
            if (!open && !Authorized(req))
            {
                res.StatusCode = 401;
                res.AddHeader("WWW-Authenticate", "Basic realm=\"DuoSync\"");
                Send(res, "Password required", "text/plain");
                return;
            }

            switch (method, path)
            {
                case ("GET", "/"): Send(res, Page("full"), "text/html"); return;
                case ("GET", "/status"): Send(res, Page("readonly"), "text/html"); return;
                case ("GET", "/control"): Send(res, Page("control"), "text/html"); return;
                case ("GET", "/rss"): Send(res, Rss(), "application/rss+xml"); return;
                case ("GET", "/api/summary"): SendJson(res, Summary()); return;
                case ("GET", "/api/profiles"): SendJson(res, Filtered(req)); return;
                case ("GET", "/api/categories"): SendJson(res, _engine.Status().Select(s => s.Category).Distinct().OrderBy(x => x)); return;
                case ("GET", "/api/nodes"):
                    SendJson(res, new[] { new { node = _engine.Settings.NodeName, local = true, lastSeenUtc = DateTime.UtcNow, stale = false } }
                        .Concat(_engine.RemoteNodes.Select(n => new { node = n.Key, local = false, lastSeenUtc = n.Value.receivedUtc, stale = DateTime.UtcNow - n.Value.receivedUtc > TimeSpan.FromMinutes(5) })));
                    return;
                case ("GET", "/api/history"): SendJson(res, History.All().Take(200)); return;
                case ("POST", "/api/shutdown"): SendJson(res, new { ok = true }); _engine.RequestShutdown(); return;
                case ("POST", "/api/push"): Push(req); SendJson(res, new { ok = true }); return;
                case ("POST", "/api/reload"): _engine.Reload(AppSettings.Load()); SendJson(res, new { ok = true }); return;
            }

            var seg = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (seg.Length >= 3 && seg[0] == "api")
            {
                var id = Uri.UnescapeDataString(seg[2]);
                if (seg[1] == "history" && method == "GET") { SendJson(res, History.For(id)); return; }
                if (seg[1] == "profiles")
                {
                    if (seg.Length == 3 && method == "GET")
                    {
                        var st = _engine.Status().FirstOrDefault(s => s.Id == id || string.Equals(s.Name, id, StringComparison.OrdinalIgnoreCase));
                        if (st == null) { res.StatusCode = 404; SendJson(res, new { error = "not found" }); } else SendJson(res, st);
                        return;
                    }
                    if (seg.Length == 4 && method == "POST")
                    {
                        bool ok = true;
                        try
                        {
                            switch (seg[3])
                            {
                                case "run": _engine.RunNow(id, "Web/API"); break;
                                case "stop": ok = _engine.Stop(id); break;
                                case "pause": ok = _engine.PauseRun(id, true); break;
                                case "resume": ok = _engine.PauseRun(id, false); break;
                                case "enable": ok = _engine.SetEnabled(id, true); break;
                                case "disable": ok = _engine.SetEnabled(id, false); break;
                                default: ok = false; break;
                            }
                        }
                        catch (KeyNotFoundException) { ok = false; }
                        res.StatusCode = ok ? 200 : 404;
                        SendJson(res, new { ok });
                        return;
                    }
                }
            }
            res.StatusCode = 404;
            Send(res, "Not found", "text/plain");
        }
        catch (Exception ex)
        {
            try { res.StatusCode = 500; Send(res, ex.Message, "text/plain"); } catch { }
        }
    }

    object Summary()
    {
        var all = _engine.Status();
        return new
        {
            node = _engine.Settings.NodeName,
            startedUtc = _engine.StartedUtc,
            profiles = all.Count,
            running = all.Count(s => s.State == ProfileState.Running),
            queued = all.Count(s => s.State == ProfileState.Queued),
            disabled = all.Count(s => s.State == ProfileState.Disabled),
            failed = all.Count(s => s.LastStatus is "Failed" or "Aborted"),
            warnings = all.Count(s => s.LastStatus == "Warnings"),
            alerts = all.Count(s => s.Alert),
            stale = all.Count(s => s.Stale),
        };
    }

    IEnumerable<ProfileStatus> Filtered(HttpListenerRequest req)
    {
        IEnumerable<ProfileStatus> q = _engine.Status();
        var cat = req.QueryString["category"]; if (!string.IsNullOrEmpty(cat)) q = q.Where(s => string.Equals(s.Category, cat, StringComparison.OrdinalIgnoreCase));
        var state = req.QueryString["state"]; if (!string.IsNullOrEmpty(state)) q = q.Where(s => string.Equals(s.State.ToString(), state, StringComparison.OrdinalIgnoreCase) || string.Equals(s.LastStatus, state, StringComparison.OrdinalIgnoreCase));
        if (req.QueryString["local"] == "1") q = q.Where(s => !s.Remote);
        if (req.QueryString["remote"] == "1") q = q.Where(s => s.Remote);
        if (req.QueryString["stale"] == "1") q = q.Where(s => s.Stale);
        var node = req.QueryString["node"]; if (!string.IsNullOrEmpty(node)) q = q.Where(s => string.Equals(s.Node, node, StringComparison.OrdinalIgnoreCase));
        return q;
    }

    void Push(HttpListenerRequest req)
    {
        using var r = new StreamReader(req.InputStream, Encoding.UTF8);
        using var doc = System.Text.Json.JsonDocument.Parse(r.ReadToEnd());
        var node = doc.RootElement.GetProperty("node").GetString() ?? "remote";
        var list = Json.Deserialize<List<ProfileStatus>>(doc.RootElement.GetProperty("profiles").GetRawText()) ?? new();
        _engine.RemoteNodes[node] = (DateTime.UtcNow, list);
    }

    string Rss()
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><rss version=\"2.0\"><channel><title>DuoSync — ")
          .Append(SecurityElement.Escape(_engine.Settings.NodeName)).Append("</title><link>/</link><description>Profile status</description>");
        foreach (var r in History.All().Take(50))
        {
            sb.Append("<item><title>").Append(SecurityElement.Escape($"{r.ProfileName}: {r.Status}")).Append("</title><description>")
              .Append(SecurityElement.Escape(ProfileRunner.Report(r))).Append("</description><pubDate>")
              .Append(r.EndUtc.ToString("r")).Append("</pubDate><guid isPermaLink=\"false\">")
              .Append(SecurityElement.Escape(r.ProfileId + r.StartUtc.Ticks)).Append("</guid></item>");
        }
        sb.Append("</channel></rss>");
        return sb.ToString();
    }

    static string? _template;
    static string Page(string mode)
    {
        _template ??= LoadTemplate();
        return _template.Replace("__MODE__", mode);
    }

    static string LoadTemplate()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().First(n => n.EndsWith("Dashboard.html"));
        using var s = asm.GetManifestResourceStream(name)!;
        return new StreamReader(s).ReadToEnd();
    }

    static void Send(HttpListenerResponse res, string body, string type)
    {
        var b = Encoding.UTF8.GetBytes(body);
        res.ContentType = type + "; charset=utf-8";
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = b.Length;
        res.OutputStream.Write(b);
        res.Close();
    }

    static void SendJson(HttpListenerResponse res, object o) => Send(res, Json.Serialize(o), "application/json");

    public void Dispose()
    {
        _cts.Cancel();
        try { _http.Stop(); _http.Close(); } catch { }
    }
}
