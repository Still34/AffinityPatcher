using System.Diagnostics;
using Spectre.Console;

namespace AffinityPatcher.Utils;

/// <summary>
/// Installs the Snowplow analytics patch (see AffinitySpPatcher) into an Affinity v3.x directory:
/// namazso's dll_universal_patcher and its patches.toml, loaded through a proxy mscms.dll.
/// </summary>
public static class AnalyticsPatch
{
    private const string PatcherDll = "dll_universal_patcher.dll";
    private const string PatchList = "patches.toml";
    private const string ProxyGenerator = "dll-proxy-generator.exe";
    private const string ProxiedDll = "mscms.dll";

    public static void Install(DirectoryInfo appDirectory, bool verbose)
    {
        // the analytics code is in libacs.dll, which only v3.x has
        if (!File.Exists(Path.Join(appDirectory.FullName, "libacs.dll")))
        {
            AnsiConsole.MarkupLine("[grey]No libacs.dll in the target directory, skipping the analytics patch.[/]");
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            AnsiConsole.MarkupLine(
                "[yellow]The analytics patch can only be installed from Windows, skipping. See AffinitySpPatcher/README.md to install it by hand.[/]");
            return;
        }

        var toolDirectory = AppContext.BaseDirectory;
        var missing = new[] { PatcherDll, PatchList, ProxyGenerator }
            .Where(file => !File.Exists(Path.Join(toolDirectory, file)))
            .ToList();

        // a release without these files leaves the analytics patch out
        if (missing.Count > 0)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Skipping the analytics patch: {string.Join(", ", missing)} not found next to the patcher. " +
                "Use a release that includes the analytics patch files to have it installed.[/]");
            return;
        }

        foreach (var file in new[] { PatcherDll, PatchList })
        {
            var source = Path.GetFullPath(Path.Join(toolDirectory, file));
            var target = Path.GetFullPath(Path.Join(appDirectory.FullName, file));

            // nothing to copy when the patcher was extracted into the Affinity directory itself
            if (!string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
                File.Copy(source, target, overwrite: true);
        }

        // the proxy forwards to the mscms.dll of this Windows install, so it is generated here
        var startInfo = new ProcessStartInfo(Path.Join(toolDirectory, ProxyGenerator)) { UseShellExecute = false };
        var arguments = new[]
        {
            "--import-dll", PatcherDll, "--import", "dummy",
            "-o", Path.Join(appDirectory.FullName, ProxiedDll),
            Path.Join(Environment.SystemDirectory, ProxiedDll)
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        if (verbose)
            AnsiConsole.MarkupLine($"[grey]Running {ProxyGenerator} {Markup.Escape(string.Join(' ', arguments))}[/]");

        using var process = Process.Start(startInfo);
        process?.WaitForExit();
        if (process is not { ExitCode: 0 })
            throw new InvalidOperationException(
                $"{ProxyGenerator} failed (exit code {process?.ExitCode}), the analytics patch is not installed.");

        AnsiConsole.MarkupLine(
            $"[green]Installed the analytics patch[/] ({ProxiedDll}, {PatcherDll}, {PatchList}).");
    }
}
