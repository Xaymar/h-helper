using System.Diagnostics;

namespace HHelper.App;

/// <summary>Autostart through a logon scheduled task with highest privileges (no service, no UAC prompt at logon).</summary>
internal static class Autostart
{
    private const string TaskName = "H-Helper";

    public static bool IsEnabled() => Run("/Query", "/TN", TaskName) == 0;

    public static void Set(bool enabled)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        var code = enabled
            ? Run("/Create", "/F", "/TN", TaskName, "/SC", "ONLOGON", "/RL", "HIGHEST", "/TR", $"\"{exe}\"")
            : Run("/Delete", "/F", "/TN", TaskName);
        if (code != 0) throw new InvalidOperationException($"schtasks exited with code {code}.");
    }

    private const string BootTaskName = "H-Helper boot check";

    public static bool BootCheckRegistered() => Run("/Query", "/TN", BootTaskName) == 0;

    /// <summary>
    /// Spec part 2, 4.6: a start-at-boot task (SYSTEM, before anyone signs in) that restores an interrupted
    /// battery calibration and makes sure the forced-discharge flag is clear.
    /// </summary>
    public static void RegisterBootCheck()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown executable path.");
        var code = Run("/Create", "/F", "/TN", BootTaskName, "/SC", "ONSTART", "/RU", "SYSTEM", "/RL", "HIGHEST", "/TR", $"\"{exe}\" --boot-check");
        if (code != 0) throw new InvalidOperationException($"schtasks exited with code {code}.");
    }

    public static void RemoveBootCheck() => Run("/Delete", "/F", "/TN", BootTaskName);

    private static int Run(params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode;
    }
}
