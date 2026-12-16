using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace NomadCoopTool
{
    public sealed class HandshakeRequest
    {
        public string magic = "NOMAD_COOP_V1";
        public string modVersion = CoopConfig.ModVersion;
        public int protocolVersion = CoopConfig.ProtocolVersion;
        public string gameVersion = "";
        public string passwordHash = "";
    }

    public sealed class HandshakeResponse
    {
        public bool ok;
        public string code = "OK";
        public string message = "";
        public string modVersion = CoopConfig.ModVersion;
        public int protocolVersion = CoopConfig.ProtocolVersion;
        public string gameVersion = "";
        public string transport = "KCP";
        public int gamePort = 7777;
        public int tickRate = 30;
        public int currentPlayers;
        public int maxPlayers = 2;
        public string worldName = "";
    }

    public sealed class ProbeResult
    {
        public bool Reachable;
        public bool Accepted;
        public string DiagnosticMessage;
        public HandshakeResponse Response;
        public long RttMs;
    }

    public sealed class HostHandshakeBeacon : IDisposable
    {
        private Socket _sock;
        private Thread _thread;
        private volatile bool _running;
        private Func<HandshakeResponse> _statusProvider;
        private string _expectedPasswordHash = "";
        private string _gameVersion = "";
        public int ProbePort { get; private set; }

        public void Start(int gamePort, string gameVersion, string roomPassword, Func<HandshakeResponse> statusProvider)
        {
            Stop();
            ProbePort = gamePort + 1;
            _gameVersion = gameVersion ?? "";
            _expectedPasswordHash = HashPassword(roomPassword);
            _statusProvider = statusProvider;

            try
            {
                _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                _sock.ReceiveTimeout = 500;
                _sock.Bind(new IPEndPoint(IPAddress.Any, ProbePort));
                _running = true;
                _thread = new Thread(ListenLoop)
                {
                    IsBackground = true,
                    Name = "NomadCoopHandshakeBeacon"
                };
                _thread.Start();
                CoopLogger.Info($"Handshake beacon listening on UDP {ProbePort} (for game port {gamePort})");
            }
            catch (Exception ex)
            {
                CoopLogger.Warn($"Handshake beacon failed to bind UDP {ProbePort}: {ex.Message}");
                Stop();
            }
        }

        private void ListenLoop()
        {
            byte[] buf = new byte[4096];
            while (_running)
            {
                try
                {
                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    int n = _sock.ReceiveFrom(buf, 0, buf.Length, SocketFlags.None, ref remote);
                    if (n <= 0) continue;
                    string text = Encoding.UTF8.GetString(buf, 0, n);
                    var req = JsonConvert.DeserializeObject<HandshakeRequest>(text);
                    if (req == null || req.magic != "NOMAD_COOP_V1") continue;

                    var resp = BuildResponse(req);
                    byte[] outBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(resp));
                    _sock.SendTo(outBytes, outBytes.Length, SocketFlags.None, remote);
                }
                catch (SocketException se) when (se.SocketErrorCode == SocketError.TimedOut)
                {
                    // normal poll timeout
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_running) CoopLogger.Warn("Handshake beacon error: " + ex.Message);
                }
            }
        }

        private HandshakeResponse BuildResponse(HandshakeRequest req)
        {
            var resp = _statusProvider != null ? _statusProvider() : new HandshakeResponse();
            resp.modVersion = CoopConfig.ModVersion;
            resp.protocolVersion = CoopConfig.ProtocolVersion;
            resp.gameVersion = _gameVersion;

            if (req.protocolVersion != CoopConfig.ProtocolVersion)
            {
                resp.ok = false;
                resp.code = "PROTOCOL_MISMATCH";
                resp.message = $"协议版本不一致: 主机 P{CoopConfig.ProtocolVersion}，客户端 P{req.protocolVersion}";
                return resp;
            }
            if (!string.Equals(req.modVersion, CoopConfig.ModVersion, StringComparison.OrdinalIgnoreCase))
            {
                resp.ok = false;
                resp.code = "VERSION_MISMATCH";
                resp.message = $"Mod 版本不一致: 主机 v{CoopConfig.ModVersion}，客户端 v{req.modVersion}";
                return resp;
            }
            if (!string.IsNullOrEmpty(_gameVersion) && !string.IsNullOrEmpty(req.gameVersion) &&
                !string.Equals(req.gameVersion, _gameVersion, StringComparison.OrdinalIgnoreCase))
            {
                resp.ok = false;
                resp.code = "GAME_VERSION_MISMATCH";
                resp.message = $"游戏版本不一致: 主机 {_gameVersion}，客户端 {req.gameVersion}";
                return resp;
            }
            if (!string.IsNullOrEmpty(_expectedPasswordHash) &&
                !string.Equals(req.passwordHash ?? "", _expectedPasswordHash, StringComparison.Ordinal))
            {
                resp.ok = false;
                resp.code = "BAD_PASSWORD";
                resp.message = "房间密码错误";
                return resp;
            }
            if (resp.currentPlayers >= resp.maxPlayers)
            {
                resp.ok = false;
                resp.code = "ROOM_FULL";
                resp.message = $"房间已满 ({resp.currentPlayers}/{resp.maxPlayers})";
                return resp;
            }

            resp.ok = true;
            resp.code = "OK";
            resp.message = $"主机在线 ({resp.transport}, {resp.tickRate}Hz, {resp.currentPlayers}/{resp.maxPlayers}人)";
            return resp;
        }

        public void Stop()
        {
            _running = false;
            try { _sock?.Close(); } catch { }
            _sock = null;
        }

        public void Dispose() => Stop();

        public static string HashPassword(string password)
        {
            if (string.IsNullOrEmpty(password)) return "";
            using (var sha = SHA256.Create())
            {
                byte[] b = sha.ComputeHash(Encoding.UTF8.GetBytes("nomad_coop:" + password));
                var sb = new StringBuilder(b.Length * 2);
                for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }

    public static class CoopNetworkDiagnostics
    {
        public static ProbeResult ProbeHost(string host, int gamePort, string gameVersion, string roomPassword, int timeoutMs = 2500)
        {
            var result = new ProbeResult();
            if (string.IsNullOrWhiteSpace(host))
            {
                result.DiagnosticMessage = "主机地址为空，请输入局域网/虚拟局域网 IP（如 192.168.1.10 或 26.x.x.x:7777）。";
                return result;
            }

            IPAddress targetIp;
            if (!IPAddress.TryParse(host.Trim(), out targetIp))
            {
                try
                {
                    var addrs = Dns.GetHostAddresses(host.Trim());
                    targetIp = null;
                    foreach (var a in addrs)
                    {
                        if (a.AddressFamily == AddressFamily.InterNetwork) { targetIp = a; break; }
                    }
                    if (targetIp == null && addrs.Length > 0) targetIp = addrs[0];
                    if (targetIp == null)
                    {
                        result.DiagnosticMessage = $"无法解析主机名 '{host}'，请直接使用 IPv4 地址。";
                        return result;
                    }
                }
                catch (Exception ex)
                {
                    result.DiagnosticMessage = $"DNS 解析失败 ({host}): {ex.Message}";
                    return result;
                }
            }

            int probePort = gamePort + 1;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using (var sock = new Socket(targetIp.AddressFamily, SocketType.Dgram, ProtocolType.Udp))
                {
                    sock.ReceiveTimeout = timeoutMs;
                    var ep = new IPEndPoint(targetIp, probePort);
                    var req = new HandshakeRequest
                    {
                        gameVersion = gameVersion ?? "",
                        passwordHash = HostHandshakeBeacon.HashPassword(roomPassword)
                    };
                    byte[] payload = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(req));
                    sock.SendTo(payload, payload.Length, SocketFlags.None, ep);

                    byte[] recvBuf = new byte[4096];
                    EndPoint recvEp = new IPEndPoint(IPAddress.Any, 0);
                    int n = sock.ReceiveFrom(recvBuf, 0, recvBuf.Length, SocketFlags.None, ref recvEp);
                    sw.Stop();

                    var resp = JsonConvert.DeserializeObject<HandshakeResponse>(Encoding.UTF8.GetString(recvBuf, 0, n));
                    if (resp == null)
                    {
                        result.DiagnosticMessage = $"主机 {targetIp}:{probePort} 返回了无法解析的握手数据。";
                        return result;
                    }

                    result.Reachable = true;
                    result.Accepted = resp.ok;
                    result.Response = resp;
                    result.RttMs = sw.ElapsedMilliseconds;
                    result.DiagnosticMessage = resp.ok
                        ? $"握手通过 ({result.RttMs}ms): {resp.message}"
                        : $"主机拒绝连接 [{resp.code}]: {resp.message}";
                    return result;
                }
            }
            catch (SocketException se)
            {
                sw.Stop();
                if (se.SocketErrorCode == SocketError.TimedOut)
                {
                    result.DiagnosticMessage =
                        $"连接超时 ({timeoutMs}ms): 无法收到 {targetIp}:{probePort} 握手回应。" +
                        $"请检查：1) 主机已点击“创建房间”；2) 主机防火墙放行 UDP {gamePort} 与 {probePort}；3) 双方在同一局域网或虚拟局域网。";
                }
                else if (se.SocketErrorCode == SocketError.ConnectionReset)
                {
                    result.DiagnosticMessage =
                        $"端口不可达 (ICMP Port Unreachable): 目标主机 {targetIp} 可达，但未监听 UDP {probePort}（主机尚未建房或端口不一致）。";
                }
                else
                {
                    result.DiagnosticMessage = $"网络套接字错误 [{se.SocketErrorCode}]: {se.Message}";
                }
                return result;
            }
            catch (Exception ex)
            {
                result.DiagnosticMessage = $"探测异常: {ex.Message}";
                return result;
            }
        }

        public static string GetLocalIpSummary()
        {
            var ips = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.")) continue;
                        string tag = "";
                        if (ip.StartsWith("26.") || ip.StartsWith("100.")) tag = "[VLAN]";
                        else if (ip.StartsWith("192.168.") || ip.StartsWith("10.") || ip.StartsWith("172.")) tag = "[LAN]";
                        ips.Add($"{tag}{ip}");
                    }
                }
            }
            catch { }
            return ips.Count > 0 ? string.Join("  ", ips) : "127.0.0.1";
        }
    }
}
