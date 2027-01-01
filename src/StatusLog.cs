using System;
using System.IO;
using System.Text;

namespace OC2SakuraRelay
{
    /// <summary>
    /// Small append-only human-readable status file next to BepInEx's own logs. The normal
    /// Unity log remains the detailed source; this file is a convenient place to follow the
    /// relay handshake and automatic path measurement without searching through engine noise.
    /// It must never receive the shared secret.
    /// </summary>
    internal static class StatusLog
    {
        private static readonly object Gate = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static string _filePath;

        internal static string FilePath { get { return _filePath; } }

        internal static void Initialize(string role, string startupSummary)
        {
            try
            {
                string pluginDir = Path.GetDirectoryName(typeof(StatusLog).Assembly.Location);
                string bepInExDir = Path.GetFullPath(Path.Combine(Path.Combine(pluginDir, ".."), ".."));
                _filePath = Path.Combine(bepInExDir, "OC2SakuraRelay-status.log");
                lock (Gate)
                {
                    File.AppendAllText(_filePath,
                        "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] 启动："
                        + startupSummary + "角色=" + role + "；状态日志=" + _filePath
                        + Environment.NewLine, Utf8NoBom);
                }
            }
            catch
            {
                // Status logging is a convenience only and must never prevent the MOD loading.
                _filePath = null;
            }
        }

        internal static void Write(string message)
        {
            if (string.IsNullOrEmpty(_filePath)) return;
            try
            {
                lock (Gate)
                {
                    File.AppendAllText(_filePath,
                        "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message + Environment.NewLine,
                        Utf8NoBom);
                }
            }
            catch
            {
                // Do not recursively log a status-file failure through RelayNode.
            }
        }
    }
}
