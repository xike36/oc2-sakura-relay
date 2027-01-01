using System;
using System.Globalization;

namespace OC2SakuraRelay
{
    public enum RelayConsoleCommandKind
    {
        Empty,
        Help,
        Status,
        Join,
        Host,
        Test,
        RouteAuto,
        RouteSakura,
        RouteP2P,
        Unknown
    }

    /// <summary>Parsed F8 console command. DisplayLine is safe to echo: Join never contains the secret.</summary>
    public sealed class RelayConsoleCommand
    {
        public RelayConsoleCommandKind Kind;
        public string DisplayLine = "";
        public string Error;
        public string TunnelAddress;
        public string HostName;
        public int Port;
        public string Secret;
        public int Seconds;
    }

    /// <summary>Pure text parsing shared by the plugin console and the net35/net8 tests.</summary>
    public static class RelayConsoleParser
    {
        public const int MinimumSeconds = 10;
        public const int MaximumSeconds = 600;

        public static RelayConsoleCommand Parse(string raw)
        {
            RelayConsoleCommand result = new RelayConsoleCommand();
            string line = (raw ?? "").Trim();
            if (line.Length == 0)
            {
                result.Kind = RelayConsoleCommandKind.Empty;
                return result;
            }

            string verb;
            string rest;
            SplitFirst(line, out verb, out rest);
            if (verb.Length > 0 && verb[0] == '/') verb = verb.Substring(1);
            if (!string.Equals(verb, "oc2r", StringComparison.OrdinalIgnoreCase))
            {
                result.Kind = RelayConsoleCommandKind.Unknown;
                result.DisplayLine = "（无法识别的输入，已隐藏）";
                result.Error = "命令要以 /oc2r 开头。输入 /oc2r help 查看帮助。";
                return result;
            }

            string sub, args;
            SplitFirst(rest, out sub, out args);
            sub = sub.ToLowerInvariant();
            if (sub.Length == 0 || sub == "help" || sub == "?")
            {
                result.Kind = RelayConsoleCommandKind.Help;
                result.DisplayLine = "/oc2r help";
                return result;
            }
            if (sub == "status")
            {
                result.Kind = RelayConsoleCommandKind.Status;
                result.DisplayLine = "/oc2r status";
                return result;
            }
            if (sub == "join")
            {
                result.Kind = RelayConsoleCommandKind.Join;
                SplitFirst(args, out string endpoint, out string secret);
                if (endpoint.Length == 0 || secret.Trim().Length == 0)
                {
                    result.DisplayLine = "/oc2r join <服务器地址:端口> ********";
                    result.Error = "用法：/oc2r join relay.example.com:23456 共享口令。口令至少 12 位且不能有首尾空格。";
                    return result;
                }
                string hostName;
                int port;
                if (!RelayEndpointText.TryParse(endpoint, out hostName, out port))
                {
                    result.DisplayLine = "/oc2r join <无效地址> ********";
                    result.Error = "服务器地址格式应为 节点域名:端口，例如 relay.example.com:23456；端口范围 1–65535。";
                    return result;
                }
                if (secret.Length < 12 || secret.Length > 256)
                {
                    result.DisplayLine = "/oc2r join " + endpoint + " ********";
                    result.Error = "共享口令长度应为 12–256 位；请检查是否完整粘贴。";
                    return result;
                }
                result.TunnelAddress = endpoint;
                result.HostName = hostName;
                result.Port = port;
                result.Secret = secret;
                result.DisplayLine = "/oc2r join " + endpoint + " ********";
                return result;
            }
            if (sub == "host")
            {
                result.Kind = RelayConsoleCommandKind.Host;
                string portText = args.Trim();
                if (portText.Length == 0)
                {
                    result.Port = 0;
                    result.DisplayLine = "/oc2r host";
                    return result;
                }
                int localPort;
                if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out localPort)
                    || localPort < 1024 || localPort > 65535)
                {
                    result.DisplayLine = "/oc2r host <无效端口>";
                    result.Error = "用法：/oc2r host [本地端口]。本地端口范围 1024–65535，不填则沿用当前值。";
                    return result;
                }
                result.Port = localPort;
                result.DisplayLine = "/oc2r host " + localPort.ToString(CultureInfo.InvariantCulture);
                return result;
            }
            if (sub == "test")
            {
                result.Kind = RelayConsoleCommandKind.Test;
                string secondsText = args.Trim();
                if (secondsText.Length == 0)
                {
                    result.DisplayLine = "/oc2r test";
                    return result;
                }
                int seconds;
                if (!int.TryParse(secondsText, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                    || seconds < MinimumSeconds || seconds > MaximumSeconds)
                {
                    result.Kind = RelayConsoleCommandKind.Unknown;
                    result.DisplayLine = "/oc2r test <无效秒数>";
                    result.Error = "用法：/oc2r test [秒数]，秒数范围 " + MinimumSeconds + "–" + MaximumSeconds + "；不填则使用配置的 MeasureSeconds。";
                    return result;
                }
                result.Seconds = seconds;
                result.DisplayLine = "/oc2r test " + seconds.ToString(CultureInfo.InvariantCulture);
                return result;
            }
            if (sub == "route")
            {
                string route = args.Trim().ToLowerInvariant();
                if (route == "auto") { result.Kind = RelayConsoleCommandKind.RouteAuto; result.DisplayLine = "/oc2r route auto"; return result; }
                if (route == "sakura") { result.Kind = RelayConsoleCommandKind.RouteSakura; result.DisplayLine = "/oc2r route sakura"; return result; }
                if (route == "p2p") { result.Kind = RelayConsoleCommandKind.RouteP2P; result.DisplayLine = "/oc2r route p2p"; return result; }
                result.Kind = RelayConsoleCommandKind.Unknown;
                result.DisplayLine = "/oc2r route";
                result.Error = "用法：/oc2r route auto|sakura|p2p。auto=自动比较；sakura=始终樱花；p2p=主机立即切原生（需先测速确认 P2P 可用）。";
                return result;
            }

            result.Kind = RelayConsoleCommandKind.Unknown;
            result.DisplayLine = "/oc2r <无法识别的子命令，已隐藏>";
            result.Error = "未知子命令。输入 /oc2r help 查看全部命令。";
            return result;
        }

        public static string HelpText
        {
            get
            {
                return "OC2 Sakura Relay 控制台命令（F8 开关）\r\n"
                    + "  /oc2r join <地址:端口> <共享口令>  保存并切换为加入者；口令不会写入日志\r\n"
                    + "  /oc2r host [本地端口]               保存并切换为主机（默认沿用 24820）\r\n"
                    + "  /oc2r status                        显示本机共享口令、角色、当前路径、测速进度与丢包/延迟\r\n"
                    + "  /oc2r test [10–600秒]              主机立即对已握手队友发起双路测速；不填用配置秒数\r\n"
                    + "  /oc2r route auto                    双方恢复自动双路测速（会重启中转握手，请在大厅/开局前用）\r\n"
                    + "  /oc2r route sakura                  保存并切换为始终樱花中转（会重启中转握手）\r\n"
                    + "  /oc2r route p2p                     主机立即申请安全切换到原生 Steam P2P（不等待测速结论）\r\n"
                    + "  /oc2r help                          显示本帮助\r\n"
                    + "测速时延是主动探测的往返 RTT；丢包率是未在超时内收到应答的比例。丢包率优先，其次平均 RTT。\r\n"
                    + "自动/手动比较需要主机和队友都启用自动选路。P2P 无样本/不通时请不要强制 p2p。";
            }
        }

        private static void SplitFirst(string line, out string first, out string rest)
        {
            first = "";
            rest = "";
            if (string.IsNullOrEmpty(line)) return;
            int i = 0;
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            int start = i;
            while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
            first = line.Substring(start, i - start);
            rest = line.Substring(i).Trim();
        }
    }

    public static class RelayEndpointText
    {
        public static bool TryParse(string text, out string host, out int port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrEmpty(text)) return false;
            text = text.Trim();
            int colon = text.LastIndexOf(':');
            if (colon <= 0 || colon >= text.Length - 1) return false;
            host = text.Substring(0, colon).Trim();
            if (host.Length >= 2 && host[0] == '[' && host[host.Length - 1] == ']')
                host = host.Substring(1, host.Length - 2);
            if (host.Length == 0 || host.Length > 253) return false;
            for (int i = 0; i < host.Length; i++)
                if (char.IsWhiteSpace(host[i]) || host[i] == '/' || host[i] == '\\') return false;
            if (!int.TryParse(text.Substring(colon + 1).Trim(), NumberStyles.None,
                    CultureInfo.InvariantCulture, out port))
                return false;
            return port >= 1 && port <= 65535;
        }
    }
}
