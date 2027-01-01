using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;

[assembly: AssemblyTitle("OC2 Sakura Relay One-Click Launcher")]
[assembly: AssemblyProduct("OC2 Sakura Relay")]
[assembly: AssemblyVersion("0.6.0.0")]
[assembly: AssemblyFileVersion("0.6.0.0")]
[assembly: AssemblyInformationalVersion("0.6.0")]

namespace OC2SakuraRelay.Launcher
{
    internal static class Bootstrap
    {
#if UNINSTALL_LAUNCHER
        private const string PayloadResource = "OC2Launcher.uninstaller.zip";
        private const string EntryScript = "uninstall.ps1";
        private const string LauncherTitle = "《胡闹厨房2》樱花中继 MOD - 一键卸载";
        private const string VersionLabel = "v0.6.0";
#else
        private const string PayloadResource = "OC2Launcher.install.zip";
        private const string EntryScript = "install.ps1";
        private const string LauncherTitle = "《胡闹厨房2》樱花中继 MOD - 一键安装";
        private const string VersionLabel = "v0.6.0";
#endif

        public static int Main(string[] args)
        {
            bool noPause = string.Equals(Environment.GetEnvironmentVariable("OC2_RELAY_NO_PAUSE"), "1", StringComparison.Ordinal);
            List<string> forwarded = new List<string>();
            foreach (string arg in args)
            {
                if (string.Equals(arg, "--no-pause", StringComparison.OrdinalIgnoreCase))
                {
                    noPause = true;
                    continue;
                }
                forwarded.Add(arg);
            }

            int exitCode = 1;
            string workRoot = null;
            try
            {
                Console.WriteLine("========================================================");
                Console.WriteLine("  " + LauncherTitle + "（" + VersionLabel + "）");
                Console.WriteLine("========================================================");
                Console.WriteLine("正在准备内置文件（不会联网下载）...");

                workRoot = Path.Combine(Path.GetTempPath(), "OC2SakuraRelay-Bootstrap-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workRoot);

                string archivePath = Path.Combine(workRoot, "payload.zip");
                using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource))
                {
                    if (resource == null) throw new InvalidDataException("启动器内置压缩包资源缺失。");
                    using (FileStream output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        resource.CopyTo(output);
                    }
                }

                string extractDir = Path.Combine(workRoot, "payload");
                Directory.CreateDirectory(extractDir);
                ZipFile.ExtractToDirectory(archivePath, extractDir);

                string scriptPath = Path.Combine(extractDir, EntryScript);
                if (!File.Exists(scriptPath)) throw new InvalidDataException("内置压缩包里缺少 " + EntryScript + "，请重新获取完整的启动器。");

                string powerShell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(powerShell)) powerShell = "powershell.exe";

                ProcessStartInfo startInfo = new ProcessStartInfo();
                startInfo.FileName = powerShell;
                startInfo.Arguments = BuildPowerShellArguments(scriptPath, forwarded);
                startInfo.WorkingDirectory = extractDir;
                startInfo.UseShellExecute = false;

                using (Process child = Process.Start(startInfo))
                {
                    if (child == null) throw new InvalidOperationException("无法启动 Windows PowerShell。");
                    child.WaitForExit();
                    exitCode = child.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine("[错误] 一键启动器执行失败：" + ex.Message);
                Console.WriteLine("请确认已把启动器完整复制到本机，并有可写的系统临时目录。若仍失败，可使用完整安装包里的 install.cmd / uninstall.cmd（必须先完整解压）。");
                exitCode = 1;
            }
            finally
            {
                if (workRoot != null)
                {
                    try { Directory.Delete(workRoot, true); } catch { }
                }
            }

            if (!noPause && !Console.IsInputRedirected)
            {
                Console.WriteLine();
                Console.Write("按任意键关闭窗口...");
                try { Console.ReadKey(true); } catch { }
            }
            return exitCode;
        }

        private static string BuildPowerShellArguments(string scriptPath, List<string> forwarded)
        {
            StringBuilder commandLine = new StringBuilder();
            commandLine.Append("-NoProfile -ExecutionPolicy Bypass -File ");
            commandLine.Append(QuoteArgument(scriptPath));
            foreach (string arg in forwarded)
            {
                commandLine.Append(' ');
                commandLine.Append(QuoteArgument(arg));
            }
            return commandLine.ToString();
        }

        private static string QuoteArgument(string argument)
        {
            if (argument == null) return "\"\"";
            if (argument.Length == 0) return "\"\"";
            if (argument.IndexOfAny(new char[] { ' ', '\t', '\n', '\v', '"' }) < 0) return argument;

            StringBuilder result = new StringBuilder();
            result.Append('"');
            int backslashes = 0;
            foreach (char c in argument)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    result.Append('\\', backslashes * 2 + 1);
                    result.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        result.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    result.Append(c);
                }
            }
            if (backslashes > 0) result.Append('\\', backslashes * 2);
            result.Append('"');
            return result.ToString();
        }
    }
}
