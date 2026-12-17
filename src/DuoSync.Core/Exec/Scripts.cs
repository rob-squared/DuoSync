using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Text;
using DuoSync.Core.Models;

namespace DuoSync.Core.Exec;

public static class Scripts
{
    /// <summary>Run a user command (bat/cmd/ps1/js/vbs/sh or a command line). Returns exit code and combined output.</summary>
    public static (int code, string output) RunCommand(string command, IDictionary<string, string> env, int timeoutSeconds)
    {
        command = PathVariables.Expand(command);
        string file; string[] args;
        var trimmed = command.Trim().Trim('"');
        var ext = File.Exists(trimmed) ? Path.GetExtension(trimmed).ToLowerInvariant() : "";
        if (OperatingSystem.IsWindows())
        {
            (file, args) = ext switch
            {
                ".ps1" => ("powershell.exe", new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", trimmed }),
                ".js" or ".vbs" => ("cscript.exe", new[] { "//nologo", trimmed }),
                _ => ("cmd.exe", new[] { "/c", command }),
            };
        }
        else
        {
            (file, args) = ext switch
            {
                ".sh" => ("/bin/sh", new[] { trimmed }),
                ".ps1" => ("pwsh", new[] { "-NoProfile", "-File", trimmed }),
                _ => ("/bin/sh", new[] { "-c", command }),
            };
        }
        return RunCapture(file, args, timeoutSeconds, env);
    }

    public static (int code, string output) RunCapture(string file, string[] args, int timeoutSeconds, IDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        var sb = new StringBuilder();
        try
        {
            using var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
            p.Start();
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutSeconds * 1000))
            {
                try { p.Kill(true); } catch { }
                return (-1, sb + "\n(timed out)");
            }
            p.WaitForExit();
            return (p.ExitCode, sb.ToString());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }
}

public static class Mailer
{
    public static void Send(EmailSettings s, string subject, string body, string? attachmentPath)
    {
        using var client = new SmtpClient(s.SmtpHost, s.Port) { EnableSsl = s.UseSsl, Timeout = 60_000 };
        if (!string.IsNullOrEmpty(s.User))
            client.Credentials = new NetworkCredential(s.User, SecretProtector.Unprotect(s.EncryptedPassword));
        using var msg = new MailMessage { From = new MailAddress(string.IsNullOrWhiteSpace(s.From) ? s.User ?? "duosync@localhost" : s.From), Subject = subject, Body = body };
        foreach (var to in s.To.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            msg.To.Add(to);
        if (s.AttachLog && attachmentPath != null && File.Exists(attachmentPath))
            msg.Attachments.Add(new Attachment(attachmentPath));
        client.Send(msg);
    }
}
