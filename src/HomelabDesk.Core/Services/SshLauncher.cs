using System.Diagnostics;

namespace ProxmoxDesk.Services;

/// <summary>Opens an SSH session in the system terminal, using the OpenSSH client that ships with Windows 10/11 (or ssh on Linux/macOS).</summary>
public static class SshLauncher
{
    private static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);

    /// <returns>null on success, otherwise an error to show.</returns>
    public static string? Launch(string user, string host, int port, string title)
    {
        if (Platform.LaunchSsh is { } hook) return hook(user, host, port);
        var target = string.IsNullOrWhiteSpace(user) ? host : $"{user}@{host}";
        var sshArgs = new List<string>();
        if (port is > 0 and not 22) { sshArgs.Add("-p"); sshArgs.Add(port.ToString()); }
        sshArgs.Add(target);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var ssh = FindOnPath("ssh.exe") ?? Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
                if (!File.Exists(ssh))
                    return "The OpenSSH client isn't installed. Add it under Settings › System › Optional features › OpenSSH Client, then try again.";
                var wt = FindOnPath("wt.exe") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
                ProcessStartInfo psi;
                if (File.Exists(wt))
                {
                    psi = new ProcessStartInfo(wt) { UseShellExecute = false };
                    foreach (var a in new[] { "new-tab", "--title", title, ssh }.Concat(sshArgs)) psi.ArgumentList.Add(a);
                }
                else
                {
                    // Classic console window that stays open after ssh exits, so errors stay readable.
                    psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = true };
                    psi.Arguments = $"/k title {title} && \"{ssh}\" " + string.Join(" ", sshArgs.Select(a => $"\"{a}\""));
                }
                Process.Start(psi);
                return null;
            }
            if (OperatingSystem.IsMacOS())
            {
                var cmd = "ssh " + string.Join(" ", sshArgs);
                Process.Start(new ProcessStartInfo("osascript") { ArgumentList = { "-e", $"tell application \"Terminal\" to do script \"{cmd}\"", "-e", "tell application \"Terminal\" to activate" } });
                return null;
            }
            foreach (var term in new[] { "x-terminal-emulator", "gnome-terminal", "konsole", "xfce4-terminal", "xterm" })
            {
                var path = FindOnPath(term);
                if (path is null) continue;
                var psi = new ProcessStartInfo(path) { UseShellExecute = false };
                psi.ArgumentList.Add(term == "gnome-terminal" ? "--" : "-e");
                psi.ArgumentList.Add("ssh");
                foreach (var a in sshArgs) psi.ArgumentList.Add(a);
                Process.Start(psi);
                return null;
            }
            return "No terminal found. Run:  ssh " + string.Join(" ", sshArgs);
        }
        catch (Exception ex)
        {
            return "Couldn't open SSH: " + ex.Message + "\n\nRun it yourself:  ssh " + string.Join(" ", sshArgs);
        }
    }
}
