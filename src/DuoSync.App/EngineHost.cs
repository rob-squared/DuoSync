using System.Net.Http.Headers;
using System.Text;
using DuoSync.Core;
using DuoSync.Core.Engine;

namespace DuoSync.App;

/// <summary>The app either hosts the scheduler itself, or — when the background service is already running — talks to it over its REST API.</summary>
public interface IEngineHost : IDisposable
{
    bool IsRemote { get; }
    string DashboardUrl { get; }
    List<ProfileStatus> Status();
    void RunNow(string id);
    void Stop(string id);
    void Pause(string id, bool pause);
    void SetEnabled(string id, bool enabled);
    void Reload();
    event Action<string>? Log;
}

public sealed class LocalEngineHost : IEngineHost
{
    public SyncEngine Engine { get; }
    readonly WebServer? _web;
    public bool IsRemote => false;
    public string DashboardUrl { get; }
    public event Action<string>? Log;

    public LocalEngineHost(AppSettings settings)
    {
        Engine = new SyncEngine(settings);
        Engine.Log += l => Log?.Invoke(l);
        try { _web = new WebServer(Engine); _web.Start(); }
        catch (Exception ex) { Log?.Invoke("Web interface not started: " + ex.Message); _web = null; }
        DashboardUrl = $"http://localhost:{settings.WebPort}/";
        Engine.Start();
    }

    public List<ProfileStatus> Status() => Engine.Status();
    public void RunNow(string id) => Engine.RunNow(id, "Manual (app)");
    public void Stop(string id) => Engine.Stop(id);
    public void Pause(string id, bool pause) => Engine.PauseRun(id, pause);
    public void SetEnabled(string id, bool enabled) => Engine.SetEnabled(id, enabled);
    public void Reload() => Engine.Reload(AppSettings.Load());
    public void Dispose() { _web?.Dispose(); Engine.Dispose(); }
}

public sealed class RemoteEngineHost : IEngineHost
{
    readonly HttpClient _http;
    readonly string _url;
    public bool IsRemote => true;
    public string DashboardUrl => _url + "/";
    public event Action<string>? Log;

    public RemoteEngineHost(AppSettings settings)
    {
        _url = $"http://localhost:{settings.WebPort}";
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var pw = SecretProtector.Unprotect(settings.WebPasswordProtected);
        if (pw.Length > 0) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("duosync:" + pw)));
    }

    public List<ProfileStatus> Status()
    {
        try
        {
            var json = _http.GetStringAsync(_url + "/api/profiles").GetAwaiter().GetResult();
            return Json.Deserialize<List<ProfileStatus>>(json) ?? new();
        }
        catch { return new(); }
    }

    void Post(string path)
    {
        try { _http.PostAsync(_url + path, null).GetAwaiter().GetResult(); }
        catch (Exception ex) { Log?.Invoke("Background engine not reachable: " + ex.Message); }
    }

    public void RunNow(string id) => Post($"/api/profiles/{Uri.EscapeDataString(id)}/run");
    public void Stop(string id) => Post($"/api/profiles/{Uri.EscapeDataString(id)}/stop");
    public void Pause(string id, bool pause) => Post($"/api/profiles/{Uri.EscapeDataString(id)}/{(pause ? "pause" : "resume")}");
    public void SetEnabled(string id, bool enabled) => Post($"/api/profiles/{Uri.EscapeDataString(id)}/{(enabled ? "enable" : "disable")}");
    public void Reload() => Post("/api/reload");
    public void Dispose() => _http.Dispose();
}
