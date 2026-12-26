using System.CommandLine;
using System.Runtime.InteropServices;
using System.Text;
using AffinityPatcher.Enums;
using AffinityPatcher.Utils;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using Humanizer;
using Spectre.Console;

namespace AffinityPatcher
{
    internal class Program
    {
        static async Task<int> Main(string[] args)
        {
            var rootCommand =
                new RootCommand("Universal application patcher for Affinity series of products (v1.x ~ v3.x).");

            var inputOptions = new Option<DirectoryInfo?>("--input")
            {
                Description = "Target application directory (i.e., path containing the main executable).",
                Required = true
            };

            var modeOptions = new Option<PatcherMode>("--mode")
            {
                Description = "Select which application to patch.",
                DefaultValueFactory = _ => PatcherMode.Affinity
            };

            var verboseOptions = new Option<bool>("--verbose") { Description = "Enable verbose logging." };
            var backupOptions = new Option<bool>("--keep") { Description = "Backup original assembly." };
            var noAnalyticsOptions = new Option<bool>("--no-analytics-patch")
            {
                Description = "Do not install the Snowplow analytics patch (v3.x)."
            };

            rootCommand.Options.Add(inputOptions);
            rootCommand.Options.Add(modeOptions);
            rootCommand.Options.Add(verboseOptions);
            rootCommand.Options.Add(backupOptions);
            rootCommand.Options.Add(noAnalyticsOptions);

            rootCommand.SetAction(parseResult =>
            {
                var di = parseResult.GetValue(inputOptions);
                var mode = parseResult.GetValue(modeOptions);
                var shouldVerbose = parseResult.GetValue(verboseOptions);
                var shouldBackup = parseResult.GetValue(backupOptions);
                var noAnalyticsPatch = parseResult.GetValue(noAnalyticsOptions);

                if (di is not { Exists: true })
                    throw new DirectoryNotFoundException($"Cannot find the target {mode} directory.");

                bool hasWriteAccess = DirectoryAccessGeneric.HasWriteAccess(di.FullName);
                if (shouldVerbose)
                    AnsiConsole.MarkupLine($"[grey]Checking write access to {Markup.Escape(di.FullName)}: {hasWriteAccess}[/]");
                if (!hasWriteAccess)
                    throw new AccessViolationException("Target directory does not have write access. You may need to re-run this application as administrator.");

                AnsiConsole.MarkupLine(
                    $"[grey]Patching product \"{mode}\" - if this is incorrect, make sure you have selected the desired product via the \"--mode\" switch.[/]");
                switch (mode)
                {
                    case PatcherMode.Affinity:
                        PatchAffinity(di, shouldVerbose, shouldBackup, !noAnalyticsPatch);
                        break;
                    default:
                        throw new ArgumentException("Invalid patcher mode specified.");
                }
            });

            return await rootCommand.Parse(args).InvokeAsync();
        }

        private static void PatchAffinity(DirectoryInfo directoryInfo, bool verbose, bool keepOriginal, bool patchAnalytics)
        {
            AnsiConsole.MarkupLine("[blue]Starting Affinity patching process...[/]");

            var personaAssembly = FindAssembly("Serif.Interop.Persona.dll", directoryInfo);
            if (personaAssembly == null)
                throw new FileNotFoundException("Cannot find the required Affinity assembly (Serif.Interop.Persona.dll).");

            PatchAffinityAssembly(personaAssembly.FullName, verbose: verbose, keepOriginal: keepOriginal);

            // crash report client, v3.x only
            var backtraceAssembly = FindAssembly("Backtrace.dll", directoryInfo);
            if (backtraceAssembly != null)
                PatchBacktraceAssembly(backtraceAssembly.FullName, verbose: verbose, keepOriginal: keepOriginal);

            if (patchAnalytics)
                AnalyticsPatch.Install(directoryInfo, verbose);
        }

        private static FileInfo? FindAssembly(string dllName, DirectoryInfo? directoryInfo)
        {
            // use the backup file if one exists
            var expectedPath = Path.Join(directoryInfo?.FullName, dllName);
            var expectedFi = new FileInfo(expectedPath);
            return expectedFi.Exists ? expectedFi : null;
        }

        private static void BackupOriginal(string targetFile)
        {
            var backupFile = targetFile + ".bak";
            var name = Path.GetFileName(targetFile);

            if (File.Exists(backupFile) && !IsSigned(targetFile))
            {
                AnsiConsole.MarkupLine($"[grey]{name} is already patched, keeping the existing backup.[/]");
                return;
            }

            File.Copy(targetFile, backupFile, overwrite: true);
            AnsiConsole.MarkupLine($"[green]Backed up original {name}.[/]");
        }

        private static bool IsSigned(string file)
        {
            using var stream = File.OpenRead(file);
            try
            {
                var header = new System.Reflection.PortableExecutable.PEHeaders(stream).PEHeader;
                if (header == null)
                    return false;

                var table = header.CertificateTableDirectory;
                return table.RelativeVirtualAddress > 0 && table.Size > 0 &&
                       (long)table.RelativeVirtualAddress + table.Size <= stream.Length;
            }
            catch (BadImageFormatException)
            {
                return false;
            }
        }

        private static void PatchBacktraceAssembly(string targetFile, bool verbose, bool keepOriginal)
        {
            var tempOutput = Path.GetTempFileName();

            using (var module = ModuleDefMD.Load(targetFile, ModuleDef.CreateModuleContext()))
            {
                // This method loads the stored crashes and is responsible for the timer that sends the crash reports
                // Returning ensures nothing is stored or sent
                var databaseStart = module.Types.FirstOrDefault(x => x.FullName == "Backtrace.BacktraceDatabase")
                    ?.Methods.FirstOrDefault(x => x.Name == "Start");
                if (databaseStart == null)
                {
                    File.Delete(tempOutput);
                    return;
                }

                if (keepOriginal)
                    BackupOriginal(targetFile);

                if (verbose)
                {
                    AnsiConsole.MarkupLine(
                        $"Located [grey]{databaseStart.FullName}[/], patching with [grey]\"return\"[/].");
                }

                Patcher.PatchWithRet(databaseStart.Body);
                SaveAssembly(module, tempOutput, new List<string> { databaseStart.FullName }, "Backtrace");
            }

            FinalizeAssembly(targetFile, tempOutput);
        }

        private static bool CanPatchFromBackup(string targetFile, string backupFile)
        {
            if (!File.Exists(backupFile) || IsSigned(targetFile) || !IsSigned(backupFile))
                return false;

            using var target = ModuleDefMD.Load(targetFile);
            using var backup = ModuleDefMD.Load(backupFile);
            /// patching should keep the module version ID
            /// different ID means the backup is likely from another build
            return target.Mvid != null && target.Mvid == backup.Mvid;
        }

        private static void PatchAffinityAssembly(string targetFile, bool verbose, bool keepOriginal)
        {
            if (keepOriginal)
                BackupOriginal(targetFile);

            // patch from backup instead of running it on a patched file
            var sourceFile = targetFile;
            if (CanPatchFromBackup(targetFile, targetFile + ".bak"))
            {
                sourceFile = targetFile + ".bak";
                AnsiConsole.MarkupLine(
                    $"[grey]{Path.GetFileName(targetFile)} is already patched, patching its backup of the original instead.[/]");
            }

            var moduleContext = ModuleDef.CreateModuleContext();
            var tempOutput = Path.GetTempFileName();

            using (var module = ModuleDefMD.Load(sourceFile, moduleContext))
            {
                var patchedList = new List<string>();
                var serifApplicationTypeName = "Serif.Interop.Persona.Application";
                var serifApplicationType = module.Types.FirstOrDefault(x => x.FullName == serifApplicationTypeName);

                var methodsToPatchAsTrue = serifApplicationType?.Methods.Where(x =>
                    x.Name == "CheckProductKey" || // v1
                    x.Name == "HasEntitlementToRun" || 
                    x.Name == "CheckEula" || 
                    x.Name == "CheckAnalytics" || 
                    x.Name == "get_HasSubscriptionLicence" || 
                    x.Name == "IsEphemerallyLicensed");

                if (methodsToPatchAsTrue != null)
                {
                    foreach (var method in methodsToPatchAsTrue)
                    {
                        if (verbose)
                        {
                            AnsiConsole.MarkupLine(
                                $"Located [grey]{method.FullName}[/], patching with [grey]\"return true\"[/].");
                        }

                        Patcher.PatchWithLdcRet(method.Body, 1);
                        patchedList.Add(method.FullName);
                    }
                }

                var methodsToPatchAsFalse = serifApplicationType?.Methods.Where(x =>
                    x.Name == "BetaExpiredCheck" || // v1
                    x.Name == "IsProductKeyRequired" || // v1
                    x.Name == "get_AllowsOptInAnalytics" || 
                    x.Name == "HasCrashReports" ||
                    x.Name == "get_HasNetworkConnectivity");
                if (methodsToPatchAsFalse != null)
                {
                    foreach (var method in methodsToPatchAsFalse)
                    {
                        if (verbose)
                        {
                            AnsiConsole.MarkupLine(
                                $"Located [grey]{method.FullName}[/], patching with [grey]\"return false\"[/].");
                        }

                        Patcher.PatchWithLdcRet(method.Body, 0);
                        patchedList.Add(method.FullName);
                    }
                }

                var crashPolicy = serifApplicationType?.Methods.FirstOrDefault(x => x.Name == "GetCrashReportUploadPolicy");
                if (crashPolicy != null)
                {
                    if (verbose)
                    {
                        AnsiConsole.MarkupLine(
                            $"Located [grey]{crashPolicy.FullName}[/], patching as [grey]{CrashReportUploadPolicy.Never.Humanize()}.[/]");
                    }

                    Patcher.PatchWithLdcRet(crashPolicy.Body, (int)CrashReportUploadPolicy.Never);
                    patchedList.Add(crashPolicy.FullName);
                }

                var appMode = serifApplicationType?.Methods.FirstOrDefault(x => x.Name == "get_AppMode");
                if (appMode != null)
                {
                    if (verbose)
                    {
                        AnsiConsole.MarkupLine(
                            $"Located [grey]{appMode.FullName}[/], patching as [grey]{ApplicationMode.Ultimate.Humanize()}.[/]");
                    }
                    Patcher.PatchWithLdcRet(appMode.Body, (int)ApplicationMode.Ultimate);
                    patchedList.Add(appMode.FullName);
                }

                var serifCloudServicesTypeName = "Serif.Interop.Persona.Services.CloudServicesService";
                var serifCloudServices = module.Types.FirstOrDefault(x => x.FullName == serifCloudServicesTypeName);
                var serifCloudServicesPatchAsTrue =
                    serifCloudServices?.Methods.Where(x => x.Name == "HasLinkedAffinityID" || x.Name == "HasEntitlement");

                if (serifCloudServicesPatchAsTrue != null)
                {
                    foreach (var method in serifCloudServicesPatchAsTrue)
                    {
                        if (verbose)
                        {
                            AnsiConsole.MarkupLine(
                                $"Located [grey]{method.FullName}[/], patching with [grey]\"return true\"[/].");
                        }

                        Patcher.PatchWithLdcRet(method.Body, 1);
                        patchedList.Add(method.FullName);
                    }
                }

                var serifCrashHandlerOptionsTypeName = "Serif.Interop.Persona.CrashHandlerOptions";
                var serifCrashHandlerOptions = module.Types.FirstOrDefault(x => x.FullName == serifCrashHandlerOptionsTypeName);
                var includeDiagnosticId =
                    serifCrashHandlerOptions?.Methods.FirstOrDefault(x => x.Name == "get_IncludeDiagnosticId");
                if (includeDiagnosticId != null)
                {
                    if (verbose)
                    {
                        AnsiConsole.MarkupLine(
                            $"Located [grey]{includeDiagnosticId.FullName}[/], patching with [grey]\"return false\"[/].");
                    }

                    Patcher.PatchWithLdcRet(includeDiagnosticId.Body, 0);
                    patchedList.Add(includeDiagnosticId.FullName);
                }

                SaveAssembly(module, tempOutput, patchedList, "Affinity");
            }

            FinalizeAssembly(targetFile, tempOutput);
        }

        private static void SaveAssembly(ModuleDefMD module, string tempOutput, List<string> patchedList, string appName)
        {
            AnsiConsole.Status().Spinner(Spinner.Known.Aesthetic)
                .Start($"Saving {appName} assembly...", _ =>
                {
                    if (module.IsILOnly)
                    {
                        module.Write(tempOutput);
                    }
                    else
                    {
                        var writerOptions = new NativeModuleWriterOptions(module, false);
                        module.NativeWrite(tempOutput, writerOptions);
                    }
                });

            var sb = new StringBuilder();
            foreach (var patched in patchedList)
            {
                sb.AppendLine($"- [green]{patched}[/]");
            }

            var panel = new Panel(sb.ToString())
            {
                Padding = new Padding(1, 1)
            };
            panel.Header($"Patched ({appName})");
            AnsiConsole.Write(panel);
        }

        private static void FinalizeAssembly(string targetFile, string tempOutput)
        {
            if (targetFile.EndsWith(".bak")) targetFile = targetFile.Replace(".bak", "");

            File.Move(tempOutput, targetFile, overwrite: true);

            AnsiConsole.MarkupLine(
                $"[green]Assembly saved as {Markup.Escape(targetFile)}[/] with file size [bold]{new FileInfo(targetFile).Length.Bytes().Humanize()}[/].");
        }
    }
}
