using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using Steamworks;
using Team17.Online;
using UnityEngine;

namespace OC2SakuraRelay
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class SakuraRelayPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.xike.oc2sakurarelay";
        public const string PluginName = "OC2 Sakura Relay";
    public const string PluginVersion = "0.6.0";
        private const string DefaultSecret = "请在这里填写至少12位的共享口令";

        internal static SakuraRelayPlugin Instance;
        internal static RelayNode Relay;
        internal static SteamNativeTransport NativeTransport;
        internal static bool ConsoleVisible { get { return Instance != null && Instance._consoleVisible; } }
        private Harmony _harmony;
        private long _lastErrorLogMs;
        private ConfigEntry<bool> _cfgEnabled;
        private ConfigEntry<string> _cfgTunnelAddress;
        private ConfigEntry<int> _cfgLocalPort;
        private ConfigEntry<string> _cfgSecret;
        private ConfigEntry<bool> _cfgAutoSelect;
        private ConfigEntry<int> _cfgMeasureSeconds;
        private string _role = "未启动";
        private bool _consoleVisible;
        private bool _oldCursorVisible;
        private CursorLockMode _oldCursorLock;
        private bool _focusConsoleInput;
        private string _consoleInput = "";
        private readonly List<string> _consoleLines = new List<string>();
        private Vector2 _consoleScroll;
        private bool _scrollConsoleToBottom;
        private GUIStyle _transcriptStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _hintStyle;
        private GUIStyle _inputStyle;
        private Font _consoleFont;

        private void Awake()
        {
            Instance = this;
            try
            {
                _cfgEnabled = Config.Bind("Relay", "Enabled", true,
                    "启用中转。设为 false 后完全使用游戏原生 Steam 联机。也可以在游戏内按 F8 用 /oc2r 命令修改。");
                _cfgTunnelAddress = Config.Bind("Relay", "TunnelAddress", "",
                    "【仅加入者填写】主机樱花映射的 UDP 公网地址，格式：节点域名:公网端口。主机留空。也可用 F8 的 /oc2r join 设置。");
                _cfgLocalPort = Config.Bind("Relay", "LocalPort", 24820,
                    "【仅主机使用】本机 UDP 监听端口，默认 24820。樱花 UDP 隧道本地端口请填相同数字。加入者无需修改。");
                _cfgSecret = Config.Bind("Relay", "Secret", DefaultSecret,
                    "所有玩家必须填写同一个共享口令（至少12位，建议随机长口令）。它不是 Steam 密码，不会显示在日志中。也可以在游戏内按 F8 用 /oc2r join 设置。");
                _cfgAutoSelect = Config.Bind("Relay", "AutoSelect", true,
                    "开启后先同时测量原生 Steam P2P 和樱花中转，持续默认20秒。丢包率优先，其次平均延迟；只有原生 P2P 严格更优才自动切换，样本不足保持樱花中转。也可以在 F8 用 /oc2r route 修改。");
                _cfgMeasureSeconds = Config.Bind("Relay", "MeasureSeconds", 20,
                    "自动选路的测量时长（秒），默认20，可用20–600。仅主机驱动，所有玩家都要启用 AutoSelect。F8 的 /oc2r test 可对单次测速指定时长。");

                string error;
                bool started = RebuildRelay(out error);
                string loadedSummary = "OC2 Sakura Relay v" + PluginVersion + " 已加载。自动选路="
                    + (Relay != null && Relay.AutoRoutingEnabled ? "开，测量" + EffectiveMeasureSeconds() + "秒，丢包优先" : "关")
                    + "。按 F8 打开命令面板。";
                StatusLog.Initialize(_role, loadedSummary);
                if (started)
                {
                    Logger.LogInfo(loadedSummary);
                }
                else
                {
                    Logger.LogError("中转未启动：" + error + " 当前仍可使用原生 Steam。按 F8 输入 /oc2r help，或修改配置后重启。");
                    StatusLog.Write("启动失败：" + error);
                }
                string statusPath = StatusLog.FilePath;
                if (statusPath != null) Logger.LogInfo("状态日志（便于观察握手、测速进度、丢包/延迟和最终选路）：" + statusPath);

                _harmony = new Harmony(PluginGuid);
                _harmony.PatchAll(Assembly.GetExecutingAssembly());
            }
            catch (Exception ex)
            {
                Logger.LogError("启动中转时出错，将回退原生 Steam：" + ex);
                StatusLog.Initialize("启动失败", "启动中转时出错");
                StatusLog.Write("启动出错，回退原生 Steam：" + ex.Message);
                if (Relay != null) { try { Relay.Dispose(); } catch { } Relay = null; }
                NativeTransport = null;
                _role = "启动失败";
            }
        }

        private int EffectiveMeasureSeconds()
        {
            return Math.Max(20, Math.Min(600, _cfgMeasureSeconds != null ? _cfgMeasureSeconds.Value : 20));
        }

        private bool RebuildRelay(out string error)
        {
            error = null;
            if (Relay != null)
            {
                try { Relay.Dispose(); } catch { }
                Relay = null;
            }
            NativeTransport = null;
            if (!_cfgEnabled.Value)
            {
                _role = "已禁用";
                return true;
            }
            string secret = _cfgSecret.Value ?? "";
            if (secret.Length < 12 || secret == DefaultSecret)
            {
                _role = "配置错误";
                error = "共享口令无效：请输入至少12位、所有玩家相同的共享口令（/oc2r join <服务器地址:端口> <共享口令>，或 /oc2r host）。";
                return false;
            }
            bool autoSelect = _cfgAutoSelect.Value;
            int measureSeconds = EffectiveMeasureSeconds();
            string trimmedTunnel = (_cfgTunnelAddress.Value ?? "").Trim();
            int localPort = _cfgLocalPort.Value;
            NativeTransport = autoSelect ? new SteamNativeTransport() : null;
            try
            {
                if (trimmedTunnel.Length == 0)
                {
                    if (localPort < 1024 || localPort > 65535)
                    {
                        _role = "配置错误";
                        error = "LocalPort 必须在 1024–65535 之间，推荐 24820。请用 /oc2r host <端口> 修正。";
                        NativeTransport = null;
                        return false;
                    }
                    Relay = autoSelect
                        ? RelayNode.CreateWithAutoRouting(true, localPort, null, 0, secret, LogRelay,
                            NativeTransport, new RelayAutoRouteOptions { MeasureMilliseconds = measureSeconds * 1000 })
                        : RelayNode.Create(true, localPort, null, 0, secret, LogRelay);
                    _role = "主机";
                }
                else
                {
                    string hostName;
                    int port;
                    if (!RelayEndpointText.TryParse(trimmedTunnel, out hostName, out port))
                    {
                        _role = "配置错误";
                        error = "TunnelAddress 应为 节点域名:端口，例如 relay.example.com:23456。请用 /oc2r join <服务器地址:端口> <共享口令> 修正。";
                        NativeTransport = null;
                        return false;
                    }
                    Relay = autoSelect
                        ? RelayNode.CreateWithAutoRouting(false, 0, hostName, port, secret, LogRelay,
                            NativeTransport, new RelayAutoRouteOptions { MeasureMilliseconds = measureSeconds * 1000 })
                        : RelayNode.Create(false, 0, hostName, port, secret, LogRelay);
                    _role = "加入者";
                }
                return true;
            }
            catch (Exception ex)
            {
                if (Relay != null) { try { Relay.Dispose(); } catch { } Relay = null; }
                NativeTransport = null;
                _role = "启动失败";
                error = ex.Message;
                return false;
            }
        }

        private string SaveAndRebuild(string action)
        {
            try { Config.Save(); }
            catch (Exception ex)
            {
                string saveError = "配置保存失败：" + ex.Message + "；未重建中转。";
                StatusLog.Write("[F8] " + saveError);
                return saveError;
            }
            string error;
            bool started = RebuildRelay(out error);
            if (!started)
            {
                string fail = "配置已保存，但" + action + "后未能启动：" + error;
                StatusLog.Write("[F8] " + fail);
                if (Logger != null) Logger.LogError(fail);
                return fail;
            }
            string summary = "已保存并应用" + action + "：角色=" + _role + "；自动选路="
                + (Relay != null && Relay.AutoRoutingEnabled ? "开，测量" + EffectiveMeasureSeconds() + "秒" : "关（始终樱花中转）") + "。";
            if (Relay == null) summary += " 中转当前已禁用，使用原生 Steam。";
            StatusLog.Write("[F8] " + summary);
            if (Logger != null) Logger.LogInfo(summary);
            if (Relay != null)
            {
                if (Relay.AutoRoutingEnabled)
                    summary += " 需要主机和加入者都启用自动选路，才会安全比较并切换。";
                else
                    summary += " 此模式不发送原生探测，也不自动切换。";
                summary += " 重建会重置中转握手；若已在联机房间，请让双方重新进入/重建房间后再测试。";
            }
            return summary;
        }

        private string BuildConsoleStatus()
        {
            StringBuilder sb = new StringBuilder();
            bool secretValid = HasUsableSecret();
            sb.Append("配置：Enabled=").Append(_cfgEnabled.Value ? "true" : "false")
                .Append("；角色配置=").Append(_role)
                .Append("；自动选路=").Append(_cfgAutoSelect.Value ? "开" : "关")
                .Append("；MeasureSeconds=").Append(EffectiveMeasureSeconds())
                .Append("；LocalPort=").Append(_cfgLocalPort.Value)
                .Append("；TunnelAddress=").Append(string.IsNullOrEmpty(_cfgTunnelAddress.Value) ? "(空，主机)" : _cfgTunnelAddress.Value)
                .Append("；共享口令=").Append(secretValid ? _cfgSecret.Value : "未设置或无效")
                .Append("（仅本机 F8 面板显示；不写状态日志或 LogOutput.log）。\r\n");
            if (Relay == null)
            {
                sb.Append("中转节点当前未运行。可用 /oc2r join 或 /oc2r host 重新配置；/oc2r help 查看帮助。");
                return sb.ToString();
            }
            sb.Append(Relay.GetConsolePeerReport());
            return sb.ToString();
        }

        private bool HasUsableSecret()
        {
            return _cfgSecret != null && (_cfgSecret.Value ?? "").Length >= 12 && _cfgSecret.Value != DefaultSecret;
        }

        private void CopySecretToClipboard()
        {
            if (!HasUsableSecret())
            {
                AppendConsoleText("无法复制口令：当前未设置有效的共享口令。");
                return;
            }
            try
            {
                GUIUtility.systemCopyBuffer = _cfgSecret.Value;
                AppendConsoleText("已复制共享口令到系统剪贴板（可直接粘贴给队友）。");
            }
            catch (Exception ex)
            {
                AppendConsoleText("复制口令到剪贴板失败：" + ex.Message);
            }
        }

        private void CopyTranscriptToClipboard(string transcript)
        {
            if (string.IsNullOrEmpty(transcript))
            {
                AppendConsoleText("控制台当前没有可复制的内容。");
                return;
            }
            try
            {
                GUIUtility.systemCopyBuffer = transcript;
                AppendConsoleText("已复制当前控制台的全部显示内容到系统剪贴板（包含明文口令，请只发给可信队友）。");
            }
            catch (Exception ex)
            {
                AppendConsoleText("复制控制台内容到剪贴板失败：" + ex.Message);
            }
        }

        private void AppendConsoleText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] pieces = normalized.Split('\n');
            for (int i = 0; i < pieces.Length; i++)
            {
                _consoleLines.Add(pieces[i]);
                while (_consoleLines.Count > 200) _consoleLines.RemoveAt(0);
            }
            _scrollConsoleToBottom = true;
        }

        private void ExecuteConsoleInput()
        {
            string raw = _consoleInput ?? "";
            _consoleInput = "";
            _focusConsoleInput = true;
            RelayConsoleCommand command = RelayConsoleParser.Parse(raw);
            if (command.Kind == RelayConsoleCommandKind.Empty) return;
            AppendConsoleText("> " + command.DisplayLine);
            if (!string.IsNullOrEmpty(command.Error))
            {
                AppendConsoleText(command.Error);
                return;
            }
            try
            {
                AppendConsoleText(ExecuteRelayCommand(command));
            }
            catch (Exception ex)
            {
                AppendConsoleText("执行命令时出错：" + ex.Message);
                LogErrorThrottled("执行 F8 命令出错：" + ex.Message);
            }
        }

        private string ExecuteRelayCommand(RelayConsoleCommand command)
        {
            switch (command.Kind)
            {
                case RelayConsoleCommandKind.Help:
                    return RelayConsoleParser.HelpText;
                case RelayConsoleCommandKind.Status:
                    return BuildConsoleStatus();
                case RelayConsoleCommandKind.Join:
                    if (command.Secret == DefaultSecret || command.Secret.Length < 12)
                        return "共享口令无效：请输入至少12位、所有玩家相同的共享口令。";
                    _cfgEnabled.Value = true;
                    _cfgTunnelAddress.Value = command.TunnelAddress;
                    _cfgSecret.Value = command.Secret;
                    return SaveAndRebuild("加入者配置 " + command.TunnelAddress + "（口令隐藏）");
                case RelayConsoleCommandKind.Host:
                    if ((_cfgSecret.Value ?? "").Length < 12 || _cfgSecret.Value == DefaultSecret)
                        return "尚未设置有效共享口令。请先输入 /oc2r join <服务器地址:端口> <共享口令>，或把配置里的 Secret 改成至少12位。";
                    _cfgEnabled.Value = true;
                    _cfgTunnelAddress.Value = "";
                    if (command.Port > 0) _cfgLocalPort.Value = command.Port;
                    return SaveAndRebuild("主机配置（监听 " + _cfgLocalPort.Value + "）");
                case RelayConsoleCommandKind.Test:
                    if (Relay == null) return "中转节点未运行，无法测速。请先修复配置。";
                    return Relay.StartManualMeasurementFromConsole(command.Seconds);
                case RelayConsoleCommandKind.RouteAuto:
                    _cfgEnabled.Value = true;
                    _cfgAutoSelect.Value = true;
                    return SaveAndRebuild("自动选路配置");
                case RelayConsoleCommandKind.RouteSakura:
                    _cfgEnabled.Value = true;
                    _cfgAutoSelect.Value = false;
                    return SaveAndRebuild("纯樱花中转配置");
                case RelayConsoleCommandKind.RouteP2P:
                    if (Relay == null) return "中转节点未运行，无法切换路径。请先修复配置。";
                    return Relay.ForceNativeFromConsole();
                default:
                    return "未知命令。输入 /oc2r help 查看帮助。";
            }
        }

        private void ToggleConsole(bool show)
        {
            if (_consoleVisible == show) return;
            _consoleVisible = show;
            if (show)
            {
                _oldCursorVisible = UnityEngine.Cursor.visible;
                _oldCursorLock = UnityEngine.Cursor.lockState;
                UnityEngine.Cursor.visible = true;
                UnityEngine.Cursor.lockState = CursorLockMode.None;
                _focusConsoleInput = true;
                AppendConsoleText("> /oc2r status");
                AppendConsoleText(BuildConsoleStatus());
                AppendConsoleText("输入 /oc2r help 查看命令；共享口令仅在本机面板显示，不写入状态日志或 LogOutput.log。再按 F8 关闭。");
            }
            else
            {
                UnityEngine.Cursor.visible = _oldCursorVisible;
                UnityEngine.Cursor.lockState = _oldCursorLock;
            }
            try { InControl.InputManager.ClearInputState(); } catch { }
        }

        private void Update()
        {
            try
            {
                if (UnityEngine.Input.GetKeyDown(KeyCode.F8)) ToggleConsole(!_consoleVisible);
                // IMGUI's TextField consumes the Return key in its own event pass, so handle
                // Enter here (from Unity Input) to make the command line submit reliably.
                if (_consoleVisible && !string.IsNullOrEmpty(_consoleInput) &&
                    (UnityEngine.Input.GetKeyDown(KeyCode.Return) || UnityEngine.Input.GetKeyDown(KeyCode.KeypadEnter)))
                {
                    ExecuteConsoleInput();
                }
            }
            catch (Exception ex)
            {
                LogErrorThrottled("读取 F8 按键出错：" + ex.Message);
            }
        }

        private void EnsureConsoleStyles()
        {
            if (_transcriptStyle != null) return;
            try { _consoleFont = Font.CreateDynamicFontFromOSFont(new string[] { "Microsoft YaHei UI", "Microsoft YaHei", "SimHei", "Arial" }, 18); }
            catch { _consoleFont = null; }
            _transcriptStyle = new GUIStyle(GUI.skin.label);
            _transcriptStyle.fontSize = 18;
            _transcriptStyle.wordWrap = true;
            _transcriptStyle.normal.textColor = new Color(0.92f, 0.95f, 1f, 1f);
            _titleStyle = new GUIStyle(_transcriptStyle);
            _titleStyle.fontSize = 23;
            _titleStyle.fontStyle = FontStyle.Bold;
            _titleStyle.normal.textColor = new Color(0.55f, 0.9f, 1f, 1f);
            _hintStyle = new GUIStyle(_transcriptStyle);
            _hintStyle.fontSize = 16;
            _hintStyle.normal.textColor = new Color(0.8f, 0.85f, 0.9f, 1f);
            _inputStyle = new GUIStyle(GUI.skin.textField);
            _inputStyle.fontSize = 19;
            if (_consoleFont != null)
            {
                _transcriptStyle.font = _consoleFont;
                _titleStyle.font = _consoleFont;
                _hintStyle.font = _consoleFont;
                _inputStyle.font = _consoleFont;
            }
        }

        private void OnGUI()
        {
            if (!_consoleVisible) return;
            try
            {
                // Handle Return before drawing the TextField: IMGUI consumes Enter while
                // editing the field, so checking Event.current afterwards misses it.
                Event keystroke = Event.current;
                if (keystroke != null && keystroke.type == EventType.KeyDown &&
                    (keystroke.keyCode == KeyCode.Return || keystroke.keyCode == KeyCode.KeypadEnter) &&
                    !string.IsNullOrEmpty(_consoleInput))
                {
                    keystroke.Use();
                    ExecuteConsoleInput();
                }
                EnsureConsoleStyles();
                float width = Math.Min(1100f, Screen.width - 24f);
                float height = Math.Min(760f, Screen.height - 24f);
                Rect area = new Rect((Screen.width - width) * 0.5f, (Screen.height - height) * 0.5f, width, height);
                Color previousColor = GUI.color;
                GUI.color = new Color(0.035f, 0.055f, 0.09f, 0.96f);
                GUI.DrawTexture(area, Texture2D.whiteTexture);
                GUI.color = previousColor;

                GUILayout.BeginArea(new Rect(area.x + 18f, area.y + 14f, area.width - 36f, area.height - 28f));
                GUILayout.Label("OC2 Sakura Relay v" + PluginVersion + " · F8 控制台", _titleStyle);
                GUILayout.Label("命令：/oc2r join、host、status、test、route auto|sakura|p2p、help。丢包率优先于平均 RTT。", _hintStyle);
                GUILayout.Space(6f);
                _consoleScroll = GUILayout.BeginScrollView(_consoleScroll, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
                StringBuilder transcript = new StringBuilder();
                for (int i = 0; i < _consoleLines.Count; i++)
                {
                    if (i > 0) transcript.Append('\n');
                    transcript.Append(_consoleLines[i]);
                }
                GUILayout.Label(transcript.ToString(), _transcriptStyle);
                GUILayout.EndScrollView();

                GUILayout.BeginHorizontal();
                bool copySecret = GUILayout.Button("复制口令", GUILayout.Height(32f), GUILayout.Width(110f));
                bool copyAll = GUILayout.Button("复制全部内容", GUILayout.Height(32f), GUILayout.Width(140f));
                GUILayout.Label("只写入系统剪贴板，不写入日志；粘贴前请确认聊天对象。", _hintStyle);
                GUILayout.EndHorizontal();

                GUI.SetNextControlName("OC2SakuraRelayConsoleInput");
                _consoleInput = GUILayout.TextField(_consoleInput ?? "", _inputStyle, GUILayout.Height(34f));
                GUILayout.BeginHorizontal();
                bool submit = GUILayout.Button("执行 (Enter)", GUILayout.Height(32f), GUILayout.Width(140f));
                bool refresh = GUILayout.Button("刷新状态", GUILayout.Height(32f), GUILayout.Width(110f));
                bool help = GUILayout.Button("帮助", GUILayout.Height(32f), GUILayout.Width(80f));
                GUILayout.Label("F8 关闭；提交后口令只显示 * 且不写入日志", _hintStyle);
                GUILayout.EndHorizontal();

                if (refresh) _consoleInput = "/oc2r status";
                if (help) _consoleInput = "/oc2r help";
                if (submit || refresh || help)
                {
                    ExecuteConsoleInput();
                }
                if (copySecret) CopySecretToClipboard();
                if (copyAll) CopyTranscriptToClipboard(transcript.ToString());
                if (_focusConsoleInput)
                {
                    GUI.FocusControl("OC2SakuraRelayConsoleInput");
                    _focusConsoleInput = false;
                }
                GUILayout.EndArea();
                if (_scrollConsoleToBottom)
                {
                    _consoleScroll.y = 1000000f;
                    _scrollConsoleToBottom = false;
                }
            }
            catch (Exception ex)
            {
                LogErrorThrottled("绘制 F8 控制台出错：" + ex.Message);
            }
        }

        private void OnDestroy()
        {
            if (_consoleVisible)
            {
                try { UnityEngine.Cursor.visible = _oldCursorVisible; UnityEngine.Cursor.lockState = _oldCursorLock; } catch { }
                _consoleVisible = false;
            }
            StatusLog.Write("OC2 Sakura Relay 已卸载（通常为退出游戏）。");
            if (Relay != null) { try { Relay.Dispose(); } catch { } Relay = null; }
            NativeTransport = null;
            if (_consoleFont != null) { try { Destroy(_consoleFont); } catch { } _consoleFont = null; }
            Instance = null;
        }

        internal static void LogRelay(string message)
        {
            StatusLog.Write(message);
            if (Instance != null && Instance.Logger != null) Instance.Logger.LogInfo("[中转] " + message);
        }

        internal static void LogErrorThrottled(string message)
        {
            long now = Environment.TickCount;
            if (Instance == null) return;
            if (now - Instance._lastErrorLogMs < 3000) return;
            Instance._lastErrorLogMs = now;
            StatusLog.Write("错误：" + message);
            Instance.Logger.LogError(message);
        }

        internal static ulong LocalSteamId()
        {
            try { return SteamUser.GetSteamID().m_SteamID; }
            catch { return 0; }
        }
    }

    /// <summary>
    /// Thin SteamNetworking adapter. Channel 1 is the game's own gameplay channel. Channel 7 is
    /// used only for end-to-end diagnostic RTT probes; it never carries gameplay messages, so
    /// the coordinator's normal Update loop keeps owning received channel-1 data.
    /// </summary>
    internal sealed class SteamNativeTransport : INativeP2PTransport
    {
        private const int ProbeChannel = 7;
        private const int GameChannel = 1;
        private readonly byte[] _probeBuffer = new byte[64];

        public bool SendProbe(ulong targetSteamId, byte[] data, int length)
        {
            if (targetSteamId == 0 || data == null || length <= 0 || length > data.Length) return false;
            try
            {
                return SteamNetworking.SendP2PPacket(new CSteamID(targetSteamId), data, (uint)length,
                    EP2PSend.k_EP2PSendUnreliable, ProbeChannel);
            }
            catch (Exception ex)
            {
                SakuraRelayPlugin.LogErrorThrottled("原生 Steam P2P 探测发送异常：" + ex.Message);
                return false;
            }
        }

        public bool SendGameData(ulong targetSteamId, byte[] data, int length, bool reliable)
        {
            if (targetSteamId == 0 || data == null || length < 0 || length > data.Length) return false;
            try
            {
                EP2PSend mode = reliable ? EP2PSend.k_EP2PSendReliable : EP2PSend.k_EP2PSendUnreliable;
                return SteamNetworking.SendP2PPacket(new CSteamID(targetSteamId), data, (uint)length, mode, GameChannel);
            }
            catch (Exception ex)
            {
                SakuraRelayPlugin.LogErrorThrottled("原生 Steam P2P 游戏数据发送异常：" + ex.Message);
                return false;
            }
        }

        /// <summary>Reads only our diagnostic channel, without consuming channel-1 game data.</summary>
        internal void PollProbeResponses(RelayNode relay)
        {
            if (relay == null || !relay.AutoRoutingEnabled) return;
            try
            {
                for (int i = 0; i < 32; i++)
                {
                    uint available;
                    if (!SteamNetworking.IsP2PPacketAvailable(out available, ProbeChannel)) break;
                    CSteamID remote;
                    uint received;
                    if (!SteamNetworking.ReadP2PPacket(_probeBuffer, (uint)_probeBuffer.Length, out received, out remote, ProbeChannel)) break;
                    if (received > _probeBuffer.Length) continue;
                    if (remote.m_SteamID != 0)
                        relay.HandleNativeProbePacket(remote.m_SteamID, _probeBuffer, (int)received);
                }
            }
            catch (Exception ex)
            {
                SakuraRelayPlugin.LogErrorThrottled("原生 Steam P2P 探测接收异常：" + ex.Message);
            }
        }
    }

    /// <summary>While the F8 console is open, gamepad/keyboard navigation must not steer the game.</summary>
    [HarmonyPatch(typeof(InControl.InputManager), "Update")]
    internal static class ConsoleInputBlockPatch
    {
        [HarmonyPrefix]
        private static bool Prefix()
        {
            return !SakuraRelayPlugin.ConsoleVisible;
        }
    }

    [HarmonyPatch(typeof(SteamOnlineMultiplayerSessionTransportCoordinator), "Open")]
    internal static class OpenPatch
    {
        [HarmonyPostfix]
        private static void Postfix(bool __result)
        {
            if (__result && SakuraRelayPlugin.Relay != null) SakuraRelayPlugin.Relay.OnSessionOpened();
        }
    }

    [HarmonyPatch(typeof(SteamOnlineMultiplayerSessionTransportCoordinator), "Close")]
    internal static class ClosePatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            if (SakuraRelayPlugin.Relay != null) SakuraRelayPlugin.Relay.OnSessionClosed();
        }
    }

    [HarmonyPatch(typeof(SteamOnlineMultiplayerSessionTransportCoordinator), "SendData")]
    internal static class SendDataPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(SteamOnlineMultiplayerSessionTransportCoordinator __instance, CSteamID toSteamId, byte[] data, int dataSize, bool sendReliably, ref bool __result)
        {
            RelayNode relay = SakuraRelayPlugin.Relay;
            if (relay == null) return true;
            try
            {
                RelaySendOutcome outcome = relay.TrySend(toSteamId.m_SteamID, data, dataSize, sendReliably);
                if (outcome == RelaySendOutcome.Sent)
                {
                    __result = true;
                    return false;
                }
                if (outcome == RelaySendOutcome.Dropped)
                {
                    __result = false;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                SakuraRelayPlugin.LogErrorThrottled("中转发送异常，本次交由原生 Steam：" + ex.Message);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(SteamOnlineMultiplayerSessionTransportCoordinator), "Update")]
    internal static class UpdatePatch
    {
        private static readonly MethodInfo OnDataEventMethod = typeof(SteamOnlineMultiplayerSessionTransportCoordinator).GetMethod(
            "OnDataEvent", BindingFlags.Instance | BindingFlags.NonPublic);

        [HarmonyPrefix]
        private static void Prefix(SteamOnlineMultiplayerSessionTransportCoordinator __instance)
        {
            RelayNode relay = SakuraRelayPlugin.Relay;
            if (relay == null) return;
            SteamNativeTransport native = SakuraRelayPlugin.NativeTransport;
            if (native != null) native.PollProbeResponses(relay);
            if (OnDataEventMethod == null) return;
            try
            {
                ulong localId = SakuraRelayPlugin.LocalSteamId();
                if (localId == 0) return;
                relay.Pump(localId, delegate(ulong fromSteamId, byte[] payload, int length)
                {
                    try
                    {
                        OnDataEventMethod.Invoke(__instance, new object[] { new CSteamID(fromSteamId), payload, length });
                    }
                    catch (Exception ex)
                    {
                        Exception cause = ex.InnerException ?? ex;
                        SakuraRelayPlugin.LogErrorThrottled("转入游戏会话失败：" + cause.Message);
                    }
                });
            }
            catch (Exception ex)
            {
                SakuraRelayPlugin.LogErrorThrottled("中转轮询异常：" + ex.Message);
            }
        }
    }
}
