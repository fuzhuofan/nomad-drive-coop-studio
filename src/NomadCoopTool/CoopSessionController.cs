using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Mirror;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace NomadCoopTool
{
    public sealed class CoopSessionController : MonoBehaviour
    {
        public static CoopSessionController Instance { get; private set; }

        private enum Phase { Idle, HostLoading, HostWaitingStart, JoinProbing, JoinLoading, JoinWaitingStart, ReconnectWait }

        private CoopConfig _cfg;
        private readonly HostHandshakeBeacon _beacon = new HostHandshakeBeacon();

        // Runtime state
        private Phase _phase = Phase.Idle;
        private float _phaseStartedAt;
        private string _status = "就绪 (按 F8 开关联机面板)";
        private string _lastError = "";
        private bool _intentionalDisconnect;
        private bool _wasConnectedAsClient;
        private int _reconnectAttempt;
        private float _nextReconnectAt;
        private bool _autoStartPending;
        private float _menuReadyAt = -1f;

        // Pending join/host params
        private string _activeJoinHost = "127.0.0.1";
        private int _activeJoinPort = 7777;
        private string _activeTransport = "KCP";
        private int _activeTickRate = 30;
        private string _activeWorldName = "Nomad Coop V1";
        private int _activeMaxPlayers = 2;

        // Background probe
        private volatile ProbeResult _probeResult;
        private volatile bool _probeDone;
        private bool _probeConnectAfter;

        // UI state
        private bool _showUi = true;
        private KeyCode _toggleKey = KeyCode.F8;
        private Rect _winRect = new Rect(20, 20, 440, 560);
        private int _tab; // 0=Host, 1=Join, 2=Logs/Status
        private string _uiHostPort = "7777";
        private string _uiMaxPlayers = "2";
        private string _uiTickRate = "30";
        private string _uiWorldName = "Nomad Coop V1";
        private string _uiSeed = "0";
        private string _uiPassword = "";
        private string _uiJoinAddr = "127.0.0.1:7777";
        private string _uiTransport = "KCP";
        private bool _uiPreflight = true;
        private bool _uiAutoReconnect = true;
        private string _selectedSlotId = "";
        private List<SlotEntry> _sandboxSlots = new List<SlotEntry>();
        private string _localIps = "";
        private float _nextIpRefresh;
        private float _nextTelemetryRefresh;
        private int _cachedPlayerCount;
        private int _cachedVehicleCount;

        // Game reflection handles
        private NetworkManager _nm;
        private object _resolver;
        private object _sceneFlow;
        private object _saves;
        private object _lobby;
        private Type _sceneFlowIface;
        private Type _savesIface;
        private Type _playerType;
        private Type _vehicleType;
        private PropertyInfo _pIsMainMenu;
        private PropertyInfo _pIsGame;
        private PropertyInfo _pIsTransitioning;
        private string _lastStateSig = "";

        private sealed class SlotEntry
        {
            public string SlotId;
            public string DisplayName;
            public string LastSaved;
        }

        public void Initialize(CoopConfig config)
        {
            Instance = this;
            _cfg = config;
            _showUi = config.showOverlayOnStart;
            if (Enum.TryParse(config.overlayToggleKey, true, out KeyCode kc)) _toggleKey = kc;

            _uiHostPort = config.hostBindPort.ToString();
            _uiMaxPlayers = config.maxPlayers.ToString();
            _uiTickRate = config.tickRate.ToString();
            _uiWorldName = config.worldName;
            _uiSeed = config.worldSeed.ToString();
            _uiPassword = config.roomPassword ?? "";
            _uiJoinAddr = $"{config.joinAddress}:{config.joinPort}";
            _uiTransport = config.transport;
            _uiPreflight = config.enablePreflightProbe;
            _uiAutoReconnect = config.autoReconnect;
            _selectedSlotId = config.continueSlotId ?? "";

            _activeTransport = config.transport;
            _activeTickRate = config.tickRate;
            _activeMaxPlayers = config.maxPlayers;
            _activeWorldName = config.worldName;

            if (config.mode == "host" || config.mode == "join")
            {
                _autoStartPending = true;
                _tab = config.mode == "join" ? 1 : 0;
            }

            RefreshLocalIps();
            RefreshSandboxSlots();
        }

        private void OnDestroy()
        {
            _beacon.Dispose();
        }

        private void RefreshLocalIps()
        {
            _localIps = CoopNetworkDiagnostics.GetLocalIpSummary();
            _nextIpRefresh = Time.unscaledTime + 15f;
        }

        private void RefreshSandboxSlots()
        {
            _sandboxSlots.Clear();
            string root = _cfg.useSaveSandbox
                ? _cfg.sandboxSaveDir
                : Path.Combine(Application.persistentDataPath, "EvilSave");
            try
            {
                if (!Directory.Exists(root)) return;
                foreach (string dir in Directory.GetDirectories(root, "slot_*"))
                {
                    string metaFile = Path.Combine(dir, "meta.json");
                    string slotId = Path.GetFileName(dir);
                    string display = slotId;
                    string saved = "";
                    if (File.Exists(metaFile))
                    {
                        try
                        {
                            var jo = JObject.Parse(System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(metaFile)));
                            display = jo["displayName"]?.ToString() ?? slotId;
                            string rawDate = jo["lastSavedAt"]?.ToString() ?? "";
                            if (rawDate.Length >= 16) saved = rawDate.Substring(5, 11).Replace('T', ' ');
                        }
                        catch { }
                    }
                    _sandboxSlots.Add(new SlotEntry { SlotId = slotId, DisplayName = display, LastSaved = saved });
                }
                _sandboxSlots.Sort((a, b) => string.Compare(b.LastSaved, a.LastSaved, StringComparison.Ordinal));
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("RefreshSandboxSlots error: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ Reflection Resolution

        private bool ResolveGameRefs()
        {
            if (_sceneFlow != null && _nm != null) return true;

            if (_nm == null)
            {
                _nm = NetworkManager.singleton;
                if (_nm == null)
                {
                    var all = FindObjectsOfType<NetworkManager>();
                    if (all != null && all.Length > 0) _nm = all[0];
                }
                if (_nm == null) return false;
            }

            var nmType = _nm.GetType();
            var rf = nmType.GetField("_resolver", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            var lf = nmType.GetField("_lobbyManager", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
            _resolver = rf != null ? rf.GetValue(_nm) : null;
            _lobby = lf != null ? lf.GetValue(_nm) : null;
            if (_resolver == null || _lobby == null) return false;

            _sceneFlowIface = FindType("EvilCore.ISceneFlowManager");
            _savesIface = FindType("EvilCore.IGameSaveService");
            _playerType = FindType("NomadDrive.Features.Player.Player");
            _vehicleType = FindType("NomadDrive.Features.Vehicle.Networking.NetworkedNWHVehicle");
            if (_sceneFlowIface == null || _savesIface == null) return false;

            var resolveMethod = FindResolveMethod(_resolver.GetType());
            if (resolveMethod == null) return false;

            try
            {
                _sceneFlow = resolveMethod.Invoke(_resolver, new object[] { _sceneFlowIface });
                _saves = resolveMethod.Invoke(_resolver, new object[] { _savesIface });
            }
            catch
            {
                return false;
            }

            if (_sceneFlow == null || _saves == null) return false;

            _pIsMainMenu = _sceneFlowIface.GetProperty("IsMainMenuSceneLoaded");
            _pIsGame = _sceneFlowIface.GetProperty("IsGameSceneLoaded");
            _pIsTransitioning = _sceneFlowIface.GetProperty("IsTransitioning");
            CoopLogger.Info($"Game refs resolved: NM={nmType.FullName}, SceneFlow={_sceneFlow.GetType().Name}, Saves={_saves.GetType().Name}");
            return true;
        }

        private static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = asm.GetType(fullName, false);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        private static MethodInfo FindResolveMethod(Type resolverType)
        {
            foreach (var m in resolverType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "Resolve" || m.IsGenericMethod) continue;
                var ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(Type)) return m;
            }
            foreach (var iface in resolverType.GetInterfaces())
            {
                var m = iface.GetMethod("Resolve", new[] { typeof(Type) });
                if (m != null) return m;
            }
            return null;
        }

        private bool GetBool(PropertyInfo prop, object target)
        {
            try { return prop != null && target != null && (bool)prop.GetValue(target, null); }
            catch { return false; }
        }

        private bool InSession() => NetworkServer.active || NetworkClient.active;

        // ------------------------------------------------------------------ Transport Configuration

        private bool ConfigureTransport(string transportName, int port, int tickRate, int maxPlayers)
        {
            if (_nm == null) return false;
            try
            {
                bool useTelepathy = transportName.Equals("Telepathy", StringComparison.OrdinalIgnoreCase);
                string enumName = useTelepathy ? "Telepathy" : "KCP";

                // 1) Set MirrorNetworkManager.activeTransportType so IsLocalTestMode == true (bypasses EOS Lobby)
                var tf = _nm.GetType().GetField("activeTransportType", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                if (tf != null && tf.FieldType.IsEnum)
                {
                    tf.SetValue(_nm, Enum.Parse(tf.FieldType, enumName));
                }

                // 2) Locate target transport component on NetworkManager GameObject
                var go = _nm.gameObject;
                Transport target = null;
                foreach (var t in go.GetComponents<Transport>())
                {
                    if (t == null) continue;
                    string n = t.GetType().Name;
                    bool isMatch = useTelepathy ? n == "TelepathyTransport" : n == "KcpTransport";
                    if (isMatch) target = t;
                    t.enabled = isMatch;
                }

                if (target == null)
                {
                    SetError($"未在 NetworkManager 上找到 {enumName} 传输组件。");
                    return false;
                }

                // 3) Tune transport settings for low-latency LAN/VLAN play
                if (!useTelepathy)
                {
                    SetFieldIfExists(target, "port", (ushort)port);
                    SetFieldIfExists(target, "NoDelay", true);
                    SetFieldIfExists(target, "Interval", (uint)_cfg.kcpIntervalMs);
                    SetFieldIfExists(target, "FastResend", 2);
                    SetFieldIfExists(target, "Timeout", _cfg.kcpTimeoutMs);
                    SetFieldIfExists(target, "DualMode", true);
                    SetFieldIfExists(target, "MaximizeSocketBuffers", true);
                }
                else
                {
                    SetFieldIfExists(target, "port", (ushort)port);
                    SetFieldIfExists(target, "NoDelay", true);
                    SetFieldIfExists(target, "SendTimeout", _cfg.kcpTimeoutMs);
                    SetFieldIfExists(target, "ReceiveTimeout", _cfg.kcpTimeoutMs);
                }

                // 4) Call MirrorNetworkManager.SetActiveTransport(target) if present, and set Transport.active
                var setActive = _nm.GetType().GetMethod("SetActiveTransport", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (setActive != null)
                {
                    setActive.Invoke(_nm, new object[] { target });
                }
                else
                {
                    _nm.transport = target;
                }
                Transport.active = target;
                AttachTransportDiagnostics(target);

                // 5) Configure Mirror tick rate & maxConnections
                _nm.sendRate = tickRate;
                _nm.maxConnections = Math.Max(maxPlayers, 2);

                _activeTransport = enumName;
                _activeTickRate = tickRate;
                CoopLogger.Info($"Transport configured: {enumName}, port={port}, tickRate={tickRate}Hz, maxConnections={_nm.maxConnections}");
                return true;
            }
            catch (Exception ex)
            {
                SetError("配置网络传输层失败: " + ex.Message);
                CoopLogger.Error("ConfigureTransport error: " + ex);
                return false;
            }
        }

        private Transport _hookedTransport;

        private void AttachTransportDiagnostics(Transport target)
        {
            if (target == null || target == _hookedTransport) return;
            _hookedTransport = target;
            try
            {
                target.OnClientError += NotifyClientError;
                target.OnClientDisconnected += NotifyClientDisconnected;
                target.OnServerError += (connId, err, reason) =>
                {
                    CoopLogger.Warn($"Server transport error (connId={connId}): {err} - {reason}");
                };
                CoopLogger.Info("Attached Mirror Transport native diagnostics callbacks.");
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("AttachTransportDiagnostics warning: " + ex.Message);
            }
        }

        private static void SetFieldIfExists(object target, string name, object value)
        {
            var f = target.GetType().GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null && f.FieldType.IsInstanceOfType(value)) f.SetValue(target, value);
        }

        // ------------------------------------------------------------------ Host / Join Actions

        public void StartHostFromUi(string source = "UI")
        {
            if (!ResolveGameRefs()) { SetError("游戏尚未初始化完成，请稍候进入主菜单再试。"); return; }
            if (InSession()) { SetError("当前已在联机会话中，请先断开。"); return; }
            if (_phase != Phase.Idle) return;

            int port = ParseInt(_uiHostPort, 7777, 1024, 65534);
            int maxP = ParseInt(_uiMaxPlayers, 2, 2, 8);
            int tick = ParseInt(_uiTickRate, 30, 15, 60);
            int seed = ParseInt(_uiSeed, 0, 0, 99999999);
            string world = string.IsNullOrWhiteSpace(_uiWorldName) ? "Nomad Coop V1" : _uiWorldName.Trim();

            _cfg.hostBindPort = port;
            _cfg.maxPlayers = maxP;
            _cfg.tickRate = tick;
            _cfg.worldName = world;
            _cfg.worldSeed = seed;
            _cfg.transport = _uiTransport;
            _cfg.roomPassword = _uiPassword ?? "";
            _cfg.continueSlotId = _selectedSlotId ?? "";
            CoopConfig.Save(_cfg);

            _lastError = "";
            _intentionalDisconnect = false;
            _activeWorldName = world;
            _activeMaxPlayers = maxP;

            if (!ConfigureTransport(_uiTransport, port, tick, maxP)) return;

            try
            {
                // Start UDP Handshake Beacon on port+1
                _beacon.Start(port, Application.version, _cfg.roomPassword, () => new HandshakeResponse
                {
                    transport = _activeTransport,
                    gamePort = port,
                    tickRate = _activeTickRate,
                    currentPlayers = NetworkServer.active ? NetworkServer.connections.Count : 1,
                    maxPlayers = _activeMaxPlayers,
                    worldName = _activeWorldName
                });

                // Prepare save slot (Continue Sandbox Slot OR New World)
                if (!string.IsNullOrWhiteSpace(_selectedSlotId))
                {
                    var selMethod = _savesIface.GetMethod("SelectSlotForContinue");
                    if (selMethod != null)
                    {
                        var res = selMethod.Invoke(_saves, new object[] { _selectedSlotId });
                        CoopLogger.Info($"Selected sandbox slot '{_selectedSlotId}' for continue: {res}");
                    }
                }
                else
                {
                    _savesIface.GetMethod("MarkNewGame")?.Invoke(_saves, new object[] { world });
                    var optType = FindType("EvilCore.Networking.LobbyCreateOptions");
                    if (optType != null)
                    {
                        object opt = Activator.CreateInstance(optType);
                        SetFieldIfExists(opt, "LobbyName", world);
                        SetFieldIfExists(opt, "MaxPlayers", (uint)maxP);
                        SetFieldIfExists(opt, "IsPublic", false);
                        SetFieldIfExists(opt, "Password", null);
                        SetFieldIfExists(opt, "Seed", seed);
                        _lobby.GetType().GetMethod("SetPendingWorldOptions", BindingFlags.Public | BindingFlags.Instance)
                            ?.Invoke(_lobby, new object[] { opt });
                    }
                }

                _sceneFlowIface.GetMethod("LoadGameSceneAsync")?.Invoke(_sceneFlow, null);
                _phase = Phase.HostLoading;
                _phaseStartedAt = Time.unscaledTime;
                _status = $"主机建房中 ({_activeTransport} :{port}, {tick}Hz)... 正在加载世界";
                CoopLogger.Info($"StartHost({source}): transport={_activeTransport}, port={port}, max={maxP}, tick={tick}, slot='{_selectedSlotId}', world='{world}'");
            }
            catch (Exception ex)
            {
                _beacon.Stop();
                SetError("创建主机失败: " + ex.Message);
                CoopLogger.Error("StartHost error: " + ex);
            }
        }

        public void StartProbeOnly()
        {
            BeginJoinFlow(connectAfterProbe: false, source: "Probe");
        }

        public void StartJoinFromUi(string source = "UI")
        {
            BeginJoinFlow(connectAfterProbe: true, source: source);
        }

        private void BeginJoinFlow(bool connectAfterProbe, string source)
        {
            if (!ResolveGameRefs()) { SetError("游戏尚未初始化完成，请稍候进入主菜单再试。"); return; }
            if (connectAfterProbe && InSession()) { SetError("当前已在联机会话中，请先断开。"); return; }
            if (_phase != Phase.Idle && _phase != Phase.ReconnectWait) return;

            CoopConfig.ParseHostAndPort(_uiJoinAddr, _cfg.joinPort, out string host, out int port);
            if (string.IsNullOrWhiteSpace(host))
            {
                SetError("请输入主机地址，例如 192.168.1.10:7777 或 127.0.0.1:7777");
                return;
            }

            _activeJoinHost = host;
            _activeJoinPort = port;
            _cfg.joinAddress = host;
            _cfg.joinPort = port;
            _cfg.transport = _uiTransport;
            _cfg.roomPassword = _uiPassword ?? "";
            _cfg.enablePreflightProbe = _uiPreflight;
            _cfg.autoReconnect = _uiAutoReconnect;
            CoopConfig.Save(_cfg);

            _lastError = "";
            _intentionalDisconnect = false;

            if (_uiPreflight || !connectAfterProbe)
            {
                _probeDone = false;
                _probeResult = null;
                _probeConnectAfter = connectAfterProbe;
                _phase = Phase.JoinProbing;
                _phaseStartedAt = Time.unscaledTime;
                _status = $"正在探测主机 {host}:{port} (UDP 握手端口 {port + 1})...";

                string gameVer = Application.version;
                string pwd = _cfg.roomPassword;
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    var r = CoopNetworkDiagnostics.ProbeHost(host, port, gameVer, pwd, 2500);
                    _probeResult = r;
                    _probeDone = true;
                });
                CoopLogger.Info($"ProbeHost({source}) started: {host}:{port}");
            }
            else
            {
                ContinueJoinLoadScene(_uiTransport, _cfg.tickRate);
            }
        }

        private void ContinueJoinLoadScene(string transportName, int tickRate)
        {
            if (!ConfigureTransport(transportName, _activeJoinPort, tickRate, _cfg.maxPlayers))
            {
                _phase = Phase.Idle;
                return;
            }

            try
            {
                _nm.networkAddress = _activeJoinHost;
                _sceneFlowIface.GetMethod("LoadGameSceneAsync")?.Invoke(_sceneFlow, null);
                _phase = Phase.JoinLoading;
                _phaseStartedAt = Time.unscaledTime;
                _status = $"正在加载场景并连接 {_activeJoinHost}:{_activeJoinPort} ({transportName})...";
                CoopLogger.Info($"Join loading scene: {_activeJoinHost}:{_activeJoinPort} ({transportName})");
            }
            catch (Exception ex)
            {
                SetError("加入房间失败: " + ex.Message);
                CoopLogger.Error("ContinueJoinLoadScene error: " + ex);
                _phase = Phase.Idle;
            }
        }

        public void DisconnectSession()
        {
            _intentionalDisconnect = true;
            _wasConnectedAsClient = false;
            _reconnectAttempt = 0;
            _phase = Phase.Idle;
            _beacon.Stop();

            try
            {
                if (_nm != null)
                {
                    var m = _nm.GetType().GetMethod("Disconnect", BindingFlags.Public | BindingFlags.Instance);
                    if (m != null) m.Invoke(_nm, null);
                    else if (NetworkServer.active) _nm.StopHost();
                    else if (NetworkClient.active) _nm.StopClient();
                }
                _status = "已主动断开连接";
                CoopLogger.Info("Session disconnected by user.");
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("Disconnect error: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ Diagnostics & Reconnect

        public void NotifyClientError(TransportError error, string reason)
        {
            string friendly = TranslateTransportError(error, reason);
            SetError(friendly);
            CoopLogger.Error($"Mirror ClientError [{error}]: {reason} -> {friendly}");
        }

        public void NotifyClientDisconnected()
        {
            if (_intentionalDisconnect)
            {
                CoopLogger.Info("Client disconnected intentionally.");
                return;
            }

            if (string.IsNullOrEmpty(_lastError))
            {
                SetError(_wasConnectedAsClient
                    ? "与主机断开连接（可能主机关闭房间、网络波动或超时）。"
                    : $"无法连接到 {_activeJoinHost}:{_activeJoinPort}（主机未开房、端口错误或防火墙拦截）。");
            }

            if (_cfg.autoReconnect && _wasConnectedAsClient && _reconnectAttempt < _cfg.reconnectMaxAttempts)
            {
                _reconnectAttempt++;
                float delay = _cfg.reconnectBaseDelaySec * Mathf.Pow(1.8f, _reconnectAttempt - 1);
                delay = Mathf.Min(delay, 30f);
                _nextReconnectAt = Time.unscaledTime + delay;
                _phase = Phase.ReconnectWait;
                _status = $"连接中断，{delay:F0}秒后自动重连 (第 {_reconnectAttempt}/{_cfg.reconnectMaxAttempts} 次)...";
                CoopLogger.Warn(_status);
            }
            else
            {
                _phase = Phase.Idle;
            }
        }

        private static string TranslateTransportError(TransportError error, string reason)
        {
            switch (error)
            {
                case TransportError.DnsResolve:
                    return $"DNS 解析失败: 无法解析目标地址 ({reason})";
                case TransportError.Refused:
                    return $"连接被拒绝: 主机未监听该端口或服务未启动 ({reason})";
                case TransportError.Timeout:
                    return $"连接超时: 超过 {_timeoutHint(reason)} 未收到响应，请检查主机防火墙 UDP/TCP 端口或网络延迟。";
                case TransportError.Congestion:
                    return $"网络拥塞: 发送队列满，建议降低 TickRate 或检查带宽 ({reason})";
                case TransportError.InvalidReceive:
                case TransportError.InvalidSend:
                    return $"协议/数据包异常 ({error}): 请确认双方游戏与 Mod 版本一致 ({reason})";
                default:
                    return $"传输错误 [{error}]: {reason}";
            }
        }

        private static string _timeoutHint(string reason) => string.IsNullOrEmpty(reason) ? "超时阈值" : reason;

        private void SetError(string msg)
        {
            _lastError = msg;
            _status = "错误: " + msg;
            CoopLogger.Warn("Status Error: " + msg);
        }

        // ------------------------------------------------------------------ Update Loop

        private void Update()
        {
            if (Input.GetKeyDown(_toggleKey)) _showUi = !_showUi;
            if (Time.unscaledTime >= _nextIpRefresh) RefreshLocalIps();

            if (!ResolveGameRefs()) return;

            bool isMenu = GetBool(_pIsMainMenu, _sceneFlow);
            bool isGame = GetBool(_pIsGame, _sceneFlow);
            bool isTrans = GetBool(_pIsTransitioning, _sceneFlow);

            if (NetworkClient.isConnected && !NetworkServer.active)
            {
                _wasConnectedAsClient = true;
                _reconnectAttempt = 0;
            }

            string sig = $"S={NetworkServer.active} C={NetworkClient.active}/{NetworkClient.isConnected} M={isMenu} G={isGame} T={isTrans} P={_phase}";
            if (sig != _lastStateSig)
            {
                _lastStateSig = sig;
                CoopLogger.Info("State: " + sig);
            }

            // Telemetry refresh every 1s while in session
            if (InSession() && Time.unscaledTime >= _nextTelemetryRefresh)
            {
                _nextTelemetryRefresh = Time.unscaledTime + 1f;
                try
                {
                    _cachedPlayerCount = _playerType != null ? FindObjectsOfType(_playerType).Length : 0;
                    _cachedVehicleCount = _vehicleType != null ? FindObjectsOfType(_vehicleType).Length : 0;
                }
                catch { }
            }

            // Auto-start from launcher config/args when main menu is ready
            if (_autoStartPending && _phase == Phase.Idle && isMenu && !isTrans && !InSession())
            {
                if (_menuReadyAt < 0f) _menuReadyAt = Time.unscaledTime;
                if (Time.unscaledTime - _menuReadyAt >= 2.0f)
                {
                    _autoStartPending = false;
                    if (_cfg.mode == "host") StartHostFromUi("AutoLauncher");
                    else if (_cfg.mode == "join") StartJoinFromUi("AutoLauncher");
                }
            }

            // Phase state machine
            switch (_phase)
            {
                case Phase.HostLoading:
                    if (isGame && !isTrans)
                    {
                        _phase = Phase.HostWaitingStart;
                        _phaseStartedAt = Time.unscaledTime;
                        _status = "世界已加载，正在启动主机服务...";
                    }
                    else if (Time.unscaledTime - _phaseStartedAt > 90f)
                    {
                        _beacon.Stop();
                        SetError("加载游戏场景超时 (90s)");
                        _phase = Phase.Idle;
                    }
                    break;

                case Phase.HostWaitingStart:
                    if (Time.unscaledTime - _phaseStartedAt >= 0.5f)
                    {
                        _phase = Phase.Idle;
                        try
                        {
                            _nm.StartHost();
                            _status = $"主机已运行 ({_activeTransport} :{_cfg.hostBindPort}, {_activeTickRate}Hz)";
                            CoopLogger.Info("Mirror StartHost() invoked successfully.");
                        }
                        catch (Exception ex)
                        {
                            _beacon.Stop();
                            SetError("StartHost 失败: " + ex.Message);
                        }
                    }
                    break;

                case Phase.JoinProbing:
                    if (_probeDone)
                    {
                        var pr = _probeResult;
                        _phase = Phase.Idle;
                        if (pr == null)
                        {
                            SetError("握手探测失败（空结果）。");
                        }
                        else if (!pr.Accepted)
                        {
                            SetError(pr.DiagnosticMessage);
                        }
                        else
                        {
                            _status = pr.DiagnosticMessage;
                            CoopLogger.Info("Probe OK: " + pr.DiagnosticMessage);
                            if (_probeConnectAfter)
                            {
                                string hostTransport = pr.Response != null && !string.IsNullOrEmpty(pr.Response.transport)
                                    ? pr.Response.transport
                                    : _uiTransport;
                                int hostTick = pr.Response != null && pr.Response.tickRate >= 15
                                    ? pr.Response.tickRate
                                    : _cfg.tickRate;
                                ContinueJoinLoadScene(hostTransport, hostTick);
                            }
                        }
                    }
                    break;

                case Phase.JoinLoading:
                    if (isGame && !isTrans)
                    {
                        _phase = Phase.JoinWaitingStart;
                        _phaseStartedAt = Time.unscaledTime;
                        _status = $"场景已加载，正在握手连接 {_activeJoinHost}:{_activeJoinPort}...";
                    }
                    else if (Time.unscaledTime - _phaseStartedAt > 90f)
                    {
                        SetError("加载场景超时 (90s)");
                        _phase = Phase.Idle;
                    }
                    break;

                case Phase.JoinWaitingStart:
                    if (Time.unscaledTime - _phaseStartedAt >= 0.5f)
                    {
                        _phase = Phase.Idle;
                        try
                        {
                            _nm.networkAddress = _activeJoinHost;
                            _nm.StartClient();
                            _status = $"正在连接主机 {_activeJoinHost}:{_activeJoinPort}...";
                            CoopLogger.Info($"Mirror StartClient() invoked -> {_activeJoinHost}:{_activeJoinPort}");
                        }
                        catch (Exception ex)
                        {
                            SetError("StartClient 失败: " + ex.Message);
                        }
                    }
                    break;

                case Phase.ReconnectWait:
                    if (Time.unscaledTime >= _nextReconnectAt)
                    {
                        _status = $"正在执行第 {_reconnectAttempt} 次自动重连...";
                        if (isGame && !isTrans)
                        {
                            _phase = Phase.JoinWaitingStart;
                            _phaseStartedAt = Time.unscaledTime;
                        }
                        else
                        {
                            _phase = Phase.Idle;
                            BeginJoinFlow(connectAfterProbe: true, source: "AutoReconnect");
                        }
                    }
                    break;
            }
        }

        // ------------------------------------------------------------------ IMGUI Overlay

        private void OnGUI()
        {
            if (!_showUi) return;

            _winRect = GUI.Window(94021, _winRect, DrawWindow, $"Nomad Drive 双人联机工具 v{CoopConfig.ModVersion} [F8隐藏]");
        }

        private void DrawWindow(int id)
        {
            GUILayout.BeginVertical();

            // Sandbox & Session Banner
            string sandboxBadge = CoopPatches.SandboxActive ? "存档保护: 沙盒副本隔离中 (原存档只读)" : "存档保护: 关闭 (使用原目录)";
            GUILayout.Box(sandboxBadge);

            string role = NetworkServer.active ? "HOST 主机" : (NetworkClient.isConnected ? "CLIENT 已连接" : (NetworkClient.active ? "CLIENT 连接中" : "未联机"));
            double rttMs = NetworkClient.isConnected ? Math.Round(NetworkTime.rtt * 1000.0, 1) : 0.0;
            int connCount = NetworkServer.active ? NetworkServer.connections.Count : (NetworkClient.isConnected ? _cachedPlayerCount : 0);
            GUILayout.Label($"状态: {role} | 协议: {_activeTransport} | Tick: {_activeTickRate}Hz | RTT: {rttMs}ms");
            if (InSession())
            {
                GUILayout.Label($"同步实体: 玩家={Math.Max(connCount, _cachedPlayerCount)}  载具={_cachedVehicleCount}");
            }
            GUILayout.Label($"提示: {_status}");

            if (!string.IsNullOrEmpty(_lastError))
            {
                var prev = GUI.color;
                GUI.color = new Color(1f, 0.45f, 0.45f);
                GUILayout.Box("诊断错误: " + _lastError);
                GUI.color = prev;
            }

            GUILayout.Space(4);
            _tab = GUILayout.Toolbar(_tab, new[] { "主机建房 (Host)", "加入房间 (Join)", "日志与诊断" });
            GUILayout.Space(6);

            if (_tab == 0) DrawHostTab();
            else if (_tab == 1) DrawJoinTab();
            else DrawLogTab();

            GUILayout.FlexibleSpace();

            GUILayout.BeginHorizontal();
            if (InSession() || _phase == Phase.ReconnectWait)
            {
                if (GUILayout.Button("断开连接 / 取消重连", GUILayout.Height(28))) DisconnectSession();
            }
            if (GUILayout.Button("保存配置", GUILayout.Height(28)))
            {
                _cfg.transport = _uiTransport;
                _cfg.hostBindPort = ParseInt(_uiHostPort, 7777, 1024, 65534);
                _cfg.tickRate = ParseInt(_uiTickRate, 30, 15, 60);
                _cfg.maxPlayers = ParseInt(_uiMaxPlayers, 2, 2, 8);
                _cfg.roomPassword = _uiPassword ?? "";
                _cfg.enablePreflightProbe = _uiPreflight;
                _cfg.autoReconnect = _uiAutoReconnect;
                CoopConfig.Save(_cfg);
                _status = "配置已保存到 NomadCoopTool/config.json";
            }
            GUILayout.EndHorizontal();

            GUILayout.EndVertical();
            GUI.DragWindow(new Rect(0, 0, 10000, 24));
        }

        private void DrawHostTab()
        {
            GUILayout.Label("本机局域网/虚拟局域网 IP (发给好友):");
            GUILayout.TextField(_localIps);

            GUILayout.BeginHorizontal();
            GUILayout.Label("传输协议:", GUILayout.Width(75));
            if (GUILayout.Toggle(_uiTransport == "KCP", "KCP (UDP 低延迟)")) _uiTransport = "KCP";
            if (GUILayout.Toggle(_uiTransport == "Telepathy", "Telepathy (TCP)")) _uiTransport = "Telepathy";
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("监听端口:", GUILayout.Width(75));
            _uiHostPort = GUILayout.TextField(_uiHostPort, GUILayout.Width(70));
            GUILayout.Label("人数上限:", GUILayout.Width(65));
            _uiMaxPlayers = GUILayout.TextField(_uiMaxPlayers, GUILayout.Width(40));
            GUILayout.Label("Tick(Hz):", GUILayout.Width(60));
            _uiTickRate = GUILayout.TextField(_uiTickRate, GUILayout.Width(45));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("世界名称:", GUILayout.Width(75));
            _uiWorldName = GUILayout.TextField(_uiWorldName);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("随机种子:", GUILayout.Width(75));
            _uiSeed = GUILayout.TextField(_uiSeed, GUILayout.Width(110));
            GUILayout.Label("房间密码:", GUILayout.Width(65));
            _uiPassword = GUILayout.TextField(_uiPassword);
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"沙盒存档选择 (当前: {(string.IsNullOrEmpty(_selectedSlotId) ? "新建世界" : _selectedSlotId)})");
            if (GUILayout.Button("刷新", GUILayout.Width(50))) RefreshSandboxSlots();
            GUILayout.EndHorizontal();

            if (GUILayout.Toggle(string.IsNullOrEmpty(_selectedSlotId), "  [新建联机世界]"))
                _selectedSlotId = "";

            int shown = 0;
            foreach (var s in _sandboxSlots)
            {
                if (shown++ >= 4) break;
                bool picked = _selectedSlotId == s.SlotId;
                if (GUILayout.Toggle(picked, $"  {s.DisplayName} ({s.LastSaved})"))
                    _selectedSlotId = s.SlotId;
            }

            GUILayout.Space(8);
            GUI.enabled = !InSession() && _phase == Phase.Idle;
            if (GUILayout.Button("创建房间 (Host)", GUILayout.Height(34))) StartHostFromUi("UI");
            GUI.enabled = true;
        }

        private void DrawJoinTab()
        {
            GUILayout.Label("主机地址 (支持 IP 或 IP:端口，如 192.168.1.10:7777):");
            _uiJoinAddr = GUILayout.TextField(_uiJoinAddr);

            GUILayout.BeginHorizontal();
            GUILayout.Label("房间密码:", GUILayout.Width(75));
            _uiPassword = GUILayout.TextField(_uiPassword);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("默认协议:", GUILayout.Width(75));
            if (GUILayout.Toggle(_uiTransport == "KCP", "KCP (UDP)")) _uiTransport = "KCP";
            if (GUILayout.Toggle(_uiTransport == "Telepathy", "Telepathy (TCP)")) _uiTransport = "Telepathy";
            GUILayout.EndHorizontal();

            _uiPreflight = GUILayout.Toggle(_uiPreflight, " 连接前先做 UDP 握手探测与版本一致性校验 (端口+1)");
            _uiAutoReconnect = GUILayout.Toggle(_uiAutoReconnect, " 意外掉线时自动重连 (指数退避)");

            GUILayout.Space(8);
            GUI.enabled = !InSession() && _phase == Phase.Idle;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("探测主机 (Probe)", GUILayout.Height(34))) StartProbeOnly();
            if (GUILayout.Button("加入房间 (Join)", GUILayout.Height(34))) StartJoinFromUi("UI");
            GUILayout.EndHorizontal();
            GUI.enabled = true;
        }

        private void DrawLogTab()
        {
            GUILayout.Label($"日志文件: {CoopLogger.LogPath}");
            GUILayout.Label($"沙盒路径: {_cfg.sandboxSaveDir}");
            GUILayout.Label($"游戏版本: {Application.version} | Mod版本: {CoopConfig.ModVersion} | 协议: P{CoopConfig.ProtocolVersion}");
            GUILayout.Space(4);
            foreach (string line in CoopLogger.GetRecentLines())
            {
                GUILayout.Label(line);
            }
        }

        private static int ParseInt(string raw, int fallback, int min, int max)
        {
            if (!int.TryParse((raw ?? "").Trim(), out int v)) v = fallback;
            if (v < min) v = min;
            if (v > max) v = max;
            return v;
        }
    }
}
