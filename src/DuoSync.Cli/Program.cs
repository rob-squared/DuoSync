using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using DuoSync.Core;
using DuoSync.Core.Compare;
using DuoSync.Core.Engine;
using DuoSync.Core.Models;
using DuoSync.Core.Runner;
using DuoSync.Core.Scanning;
using DuoSync.Core.Transform;

Console.OutputEncoding = Encoding.UTF8;
var argv = args.ToList();

// global option: --home <dir> (data folder; used by the background service)
var homeIdx = argv.IndexOf("--home");
if (homeIdx >= 0 && homeIdx + 1 < argv.Count) { AppPaths.Root = argv[homeIdx + 1]; argv.RemoveRange(homeIdx, 2); }

string? Opt(string name)
{
    var i = argv.IndexOf(name);
    if (i < 0 || i + 1 >= argv.Count) return null;
    var v = argv[i + 1]; argv.RemoveRange(i, 2); return v;
}
bool Flag(string name) => argv.Remove(name);

if (argv.Count == 0 || argv[0] is "help" or "-h" or "--help" or "/?") { Help(); return 0; }

try
{
    switch (argv[0].ToLowerInvariant())
    {
        case "list":
        {
            var all = ProfileStore.LoadAll();
            if (all.Count == 0) Console.WriteLine("No profiles yet. Create one in the DuoSync app or with 'duosync-cli new'.");
            foreach (var p in all)
            {
                var last = History.For(p.Id).FirstOrDefault();
                Console.WriteLine($"{p.Id}  {p.Name,-28} {p.Category,-12} {p.Method,-11} {SyncEngine.Describe(p.Schedule),-28} {(p.Paused ? "DISABLED " : "")}{(last != null ? $"last: {last.Status} {last.StartUtc.ToLocalTime():g}" : "never run")}");
            }
            return 0;
        }

        case "run":
        {
            bool dry = Flag("--dry-run");
            var trigger = Opt("--trigger") ?? "Command line";
            var names = argv.Skip(1).ToList();
            if (names.Count == 0) throw new ArgumentException("Usage: duosync-cli run <profile> [<profile> ...] [--dry-run]");
            int worst = 0;
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); Console.WriteLine("Stopping…"); };
            foreach (var n in names)
            {
                var p = ProfileStore.Find(n) ?? throw new ArgumentException("No such profile: " + n);
                var r = ProfileRunner.Run(p, trigger, cts.Token, onSession: s => s.Log += Console.WriteLine, dryRun: dry);
                Console.WriteLine();
                Console.WriteLine(ProfileRunner.Report(r));
                worst = Math.Max(worst, r.Status switch { RunStatus.Success => 0, RunStatus.Warnings => 1, RunStatus.Cancelled => 3, _ => 2 });
            }
            return worst;
        }

        case "compare":
        {
            var csv = Opt("--csv");
            var p = ProfileStore.Find(argv.ElementAtOrDefault(1) ?? "") ?? throw new ArgumentException("Usage: duosync-cli compare <profile> [--csv file]");
            using var s = new SyncSession(p, "Compare");
            s.Compare(CancellationToken.None);
            foreach (var i in s.AllItems.Where(i => i.Action != SyncAction.None || i.Status != ItemStatus.Identical))
                Console.WriteLine($"{Arrow(i.Action),-14} {i.Status,-16} {i.RelPath}{(i.Note != null ? "   — " + i.Note : "")}");
            var sum = s.Summarize();
            Console.WriteLine($"\n→ target: {sum.ToTarget} ({SyncSession.FormatBytes(sum.BytesToTarget)})   ← source: {sum.ToSource} ({SyncSession.FormatBytes(sum.BytesToSource)})   moves: {sum.Moves}");
            Console.WriteLine($"delete target: {sum.DeleteTarget}   delete source: {sum.DeleteSource}   conflicts: {sum.Conflicts} ({sum.Unresolved} unresolved)   identical: {sum.Identical}");
            foreach (var v in sum.SafetyViolations) Console.WriteLine("SAFETY: " + v);
            if (csv != null) { CsvExport.Comparison(s.AllItems, csv); Console.WriteLine("Saved " + csv); }
            return 0;
        }

        case "engine":
        {
            var port = Opt("--port");
            var settings = AppSettings.Load();
            if (port != null) settings.WebPort = int.Parse(port);
            using var engine = new SyncEngine(settings);
            engine.Log += Console.WriteLine;
            using var done = new ManualResetEventSlim();
            engine.ShutdownRequested += () => done.Set();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; done.Set(); });
            WebServer? web = null;
            try { web = new WebServer(engine); web.Start(); Console.WriteLine($"Web interface: {web.Prefix.Replace("+", "localhost")}"); }
            catch (Exception ex) { Console.WriteLine($"Web interface not started: {ex.Message}"); web = null; }
            engine.Start();
            done.Wait();
            Console.WriteLine("Engine shutting down…");
            engine.RunShutdownProfiles(TimeSpan.FromMinutes(10));
            web?.Dispose();
            return 0;
        }

        case "console":
            return await ConsoleCmd();

        case "install-service":
        {
            var (ok, msg) = ServiceInstaller.Install(Flag("--system"));
            Console.WriteLine(msg); return ok ? 0 : 2;
        }
        case "uninstall-service":
        {
            var (ok, msg) = ServiceInstaller.Uninstall(Flag("--system"));
            Console.WriteLine(msg); return ok ? 0 : 2;
        }

        case "restore":
        {
            var pw = Opt("--password");
            var prof = Opt("--profile");
            if (pw == null && prof != null) pw = SecretProtector.Unprotect(ProfileStore.Find(prof)?.Transform.EncryptedPassword);
            if (argv.Count < 3) throw new ArgumentException("Usage: duosync-cli restore <backup folder> <destination> [--password pw | --profile name]");
            var (ok, errors) = Container.RestoreFolder(PathVariables.Expand(argv[1]), PathVariables.Expand(argv[2]), pw, Console.WriteLine);
            Console.WriteLine($"Restored {ok} file(s), {errors.Count} error(s).");
            foreach (var e in errors) Console.WriteLine("  " + e);
            return errors.Count == 0 ? 0 : 2;
        }

        case "snapshot":
        {
            if (argv.Count < 4) throw new ArgumentException("Usage: duosync-cli snapshot save|compare <folder> <snapshot.json>");
            if (argv[1] == "save") { Console.WriteLine($"Saved {Snapshot.Save(argv[2], argv[3])} entries to {argv[3]}"); return 0; }
            var d = Snapshot.Compare(argv[2], argv[3]);
            foreach (var x in d.Added) Console.WriteLine("+ " + x);
            foreach (var x in d.Removed) Console.WriteLine("- " + x);
            foreach (var x in d.Changed) Console.WriteLine("* " + x);
            Console.WriteLine($"{d.Added.Count} added, {d.Removed.Count} removed, {d.Changed.Count} changed");
            return 0;
        }

        case "listing":
        {
            if (argv.Count < 3) throw new ArgumentException("Usage: duosync-cli listing <folder> <file.csv>");
            var scan = Scanner.Scan(PathVariables.Expand(argv[1]), new FileFilter(new FilterSettings()), 4, false);
            CsvExport.Listing(scan, argv[2]);
            Console.WriteLine($"Saved {scan.Entries.Count} entries to {argv[2]}");
            return 0;
        }

        case "new":
        {
            var p = new Profile
            {
                Name = Opt("--name") ?? "New profile",
                Category = Opt("--category") ?? "General",
                Method = Enum.Parse<SyncMethod>(Opt("--method") ?? "Synchronize", true),
            };
            var src = Opt("--source"); var tgt = Opt("--target");
            if (src == null || tgt == null) throw new ArgumentException("Usage: duosync-cli new --name N --source A --target B [--method Synchronize|Consolidate|Replicate|Mirror|Move] [--category C]");
            p.Pairs.Add(new FolderPair { Source = src, Target = tgt });
            ProfileStore.Save(p);
            Console.WriteLine($"Created profile {p.Name} ({p.Id}) — {ProfileStore.PathFor(p)}");
            return 0;
        }

        case "import": { var p = ProfileStore.Import(argv[1]); Console.WriteLine($"Imported {p.Name} ({p.Id})"); return 0; }
        case "export":
        {
            var p = ProfileStore.Find(argv[1]) ?? throw new ArgumentException("No such profile");
            ProfileStore.Export(p, argv[2]); Console.WriteLine("Exported to " + argv[2]); return 0;
        }
        case "set-password":
        {
            if (argv.Count < 3) throw new ArgumentException("Usage: duosync-cli set-password <profile> <encryption password>");
            var p = ProfileStore.Find(argv[1]) ?? throw new ArgumentException("No such profile");
            p.Transform.EncryptedPassword = SecretProtector.Protect(argv[2]);
            ProfileStore.Save(p); Console.WriteLine("Encryption password saved."); return 0;
        }
        case "reset-tracking":
        {
            var p = ProfileStore.Find(argv[1]) ?? throw new ArgumentException("No such profile");
            DuoSync.Core.State.PairState.Reset(p.Id); Console.WriteLine("Tracking database cleared; the next run compares from scratch."); return 0;
        }
        case "purge-archive":
        {
            var keep = int.Parse(Opt("--keep") ?? "10"); var days = int.Parse(Opt("--days") ?? "0");
            Console.WriteLine($"Removed {DuoSync.Core.Exec.Archiver.PurgeFolder(argv[1], keep, days)} old version(s).");
            return 0;
        }
        case "time":
        {
            var off = SystemInfo.InternetTimeOffset();
            Console.WriteLine(off is { } o ? $"Local clock is {Math.Abs(o.TotalSeconds):F2}s {(o.TotalSeconds >= 0 ? "behind" : "ahead of")} internet time." : "Could not reach an internet time server.");
            return 0;
        }
        case "history":
        {
            var list = argv.Count > 1 ? History.For(ProfileStore.Find(argv[1])?.Id ?? argv[1]) : History.All().Take(30).ToList();
            foreach (var r in list) Console.WriteLine($"{r.StartUtc.ToLocalTime():g}  {r.ProfileName,-24} {r.Trigger,-16} {r.Status,-9} copied {r.Copied,5}  deleted {r.Deleted,5}  failed {r.Failed,4}  {r.Seconds,6:F1}s  {r.Message}");
            return 0;
        }
        default:
            Console.Error.WriteLine("Unknown command: " + argv[0]);
            Help();
            return 64;
    }
}
catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 64; }
catch (Exception ex) { Console.Error.WriteLine("Error: " + ex.Message); return 2; }

static string Arrow(SyncAction a) => a switch
{
    SyncAction.CopyToTarget => "copy →",
    SyncAction.CopyToSource => "copy ←",
    SyncAction.MoveToTarget => "move →",
    SyncAction.DeleteTarget => "delete target",
    SyncAction.DeleteSource => "delete source",
    SyncAction.RenameOlder => "rename older",
    SyncAction.FixTimestampOnTarget => "time →",
    SyncAction.FixTimestampOnSource => "time ←",
    SyncAction.RealignPermissions => "perms →",
    _ => "—",
};

async Task<int> ConsoleCmd()
{
    // VVConsole equivalent: talk to a running engine over its REST API.
    var url = (Opt("--url") ?? $"http://localhost:{AppSettings.Load().WebPort}").TrimEnd('/');
    var pw = Opt("--password");
    var verb = argv.ElementAtOrDefault(1) ?? "status";
    var target = argv.ElementAtOrDefault(2);
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
    if (pw != null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("duosync:" + pw)));
    HttpResponseMessage res;
    switch (verb)
    {
        case "status":
            res = await http.GetAsync(url + (target == null ? "/api/profiles" : "/api/profiles/" + Uri.EscapeDataString(target)));
            break;
        case "summary": res = await http.GetAsync(url + "/api/summary"); break;
        case "shutdown": res = await http.PostAsync(url + "/api/shutdown", null); break;
        case "run" or "stop" or "pause" or "resume" or "enable" or "disable":
            if (target == null) throw new ArgumentException($"Usage: duosync-cli console {verb} <profile>");
            res = await http.PostAsync($"{url}/api/profiles/{Uri.EscapeDataString(target)}/{verb}", null);
            break;
        default: throw new ArgumentException("console verbs: status [profile] | summary | run | stop | pause | resume | enable | disable <profile> | shutdown");
    }
    Console.WriteLine(await res.Content.ReadAsStringAsync());
    return res.IsSuccessStatusCode ? 0 : 2;
}

static void Help() => Console.WriteLine("""
DuoSync command-line tool (duosync-cli)

  duosync-cli list                               list profiles
  duosync-cli run <profile>... [--dry-run]       run profile(s) now (exit 0 ok, 1 warnings, 2 failed)
  duosync-cli compare <profile> [--csv out.csv]  preview what a run would do
  duosync-cli history [profile]                  recent runs
  duosync-cli new --name N --source A --target B [--method Mirror] [--category C]
  duosync-cli import <file.json> | export <profile> <file.json>
  duosync-cli set-password <profile> <password>  set the encryption password
  duosync-cli reset-tracking <profile>           forget the two-way tracking database
  duosync-cli restore <backup folder> <dest> [--password pw | --profile name]
                                                 decode a compressed/encrypted backup
  duosync-cli snapshot save|compare <folder> <file.json>
  duosync-cli listing <folder> <out.csv>         export a folder listing
  duosync-cli purge-archive <folder> [--keep N] [--days D]
  duosync-cli time                               check the clock against internet time

  duosync-cli engine [--port 8765]               run the scheduler + web interface headless
  duosync-cli install-service [--system]         run the engine in the background (Windows task / macOS launchd)
  duosync-cli uninstall-service [--system]
  duosync-cli console <verb> [profile] [--url http://host:8765] [--password pw]
         verbs: status, summary, run, stop, pause, resume, enable, disable, shutdown

Global: --home <folder>   use another data folder (profiles, logs, tracking).
Profiles can be referred to by name, id, or a path to a .json profile file.
""");
