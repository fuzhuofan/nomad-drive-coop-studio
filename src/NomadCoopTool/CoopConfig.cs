using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace NomadCoopTool
{
    public sealed class CoopConfig
    {
        public const string ModVersion = "1.0.0";
        public const int ProtocolVersion = 1;

        public string mode = "manual"; // manual | host | join
        public string transport = "KCP"; // KCP | Telepathy
        public int hostBindPort = 7777;
        public string joinAddress = "127.0.0.1";
        public int joinPort = 7777;
        public int maxPlayers = 2;
        public int tickRate = 30;
        public int kcpIntervalMs = 10;
        public int kcpTimeoutMs = 15000;
        public string worldName = "Nomad Coop V1";
        public int worldSeed = 0;
        public string continueSlotId = "";
        public string roomPassword = "";
        public bool enablePreflightProbe = true;
        public bool autoReconnect = true;
        public int reconnectMaxAttempts = 5;
        public float reconnectBaseDelaySec = 3.0f;
        public bool useSaveSandbox = true;
        public string sandboxSaveDir = @"D:\NomadDrive_CoopBackups\sandbox_saves\EvilSave";
        public string overlayToggleKey = "F8";
        public bool showOverlayOnStart = false;

        public static string ToolRoot => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NomadCoopTool");
        public static string ConfigPath => Path.Combine(ToolRoot, "config.json");

        public static CoopConfig Load()
        {
            var cfg = new CoopConfig();
            try
            {
                if (File.Exists(ConfigPath))
                {
                    string json = Encoding.UTF8.GetString(File.ReadAllBytes(ConfigPath)).TrimStart('\uFEFF');
                    JsonConvert.PopulateObject(json, cfg);
                }
                else
                {
                    Save(cfg);
                }
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("Config load failed, using defaults: " + ex.Message);
            }

            ApplyCommandLineOverrides(cfg);
            Sanitize(cfg);
            return cfg;
        }

        public static void Save(CoopConfig cfg)
        {
            try
            {
                Directory.CreateDirectory(ToolRoot);
                string json = JsonConvert.SerializeObject(cfg, Formatting.Indented);
                File.WriteAllBytes(ConfigPath, Encoding.UTF8.GetBytes(json));
            }
            catch (Exception ex)
            {
                CoopLogger.Warn("Config save failed: " + ex.Message);
            }
        }

        public static void ParseHostAndPort(string raw, int defaultPort, out string host, out int port)
        {
            host = (raw ?? "").Trim();
            port = defaultPort;
            if (string.IsNullOrEmpty(host)) return;

            // Handle IPv4:port or hostname:port (skip bare IPv6 without brackets)
            int lastColon = host.LastIndexOf(':');
            if (lastColon > 0 && host.IndexOf(':') == lastColon)
            {
                string portPart = host.Substring(lastColon + 1).Trim();
                if (int.TryParse(portPart, out int parsed) && parsed >= 1 && parsed <= 65535)
                {
                    host = host.Substring(0, lastColon).Trim();
                    port = parsed;
                }
            }
            else if (host.StartsWith("["))
            {
                int close = host.IndexOf(']');
                if (close > 1)
                {
                    string ipv6 = host.Substring(1, close - 1);
                    if (close + 2 <= host.Length && host[close + 1] == ':')
                    {
                        if (int.TryParse(host.Substring(close + 2), out int parsed) && parsed >= 1 && parsed <= 65535)
                        {
                            host = ipv6;
                            port = parsed;
                        }
                    }
                    else
                    {
                        host = ipv6;
                    }
                }
            }
        }

        private static void ApplyCommandLineOverrides(CoopConfig cfg)
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i] ?? "";
                    if (TryReadArg(args, ref i, "--coop-mode", out string v)) cfg.mode = v.ToLowerInvariant();
                    else if (TryReadArg(args, ref i, "--coop-transport", out v)) cfg.transport = v;
                    else if (TryReadArg(args, ref i, "--coop-ip", out v))
                    {
                        ParseHostAndPort(v, cfg.joinPort, out string h, out int p);
                        cfg.joinAddress = h;
                        cfg.joinPort = p;
                    }
                    else if (TryReadArg(args, ref i, "--coop-port", out v) && int.TryParse(v, out int p))
                    {
                        cfg.hostBindPort = p;
                        cfg.joinPort = p;
                    }
                    else if (TryReadArg(args, ref i, "--coop-max", out v) && int.TryParse(v, out int m)) cfg.maxPlayers = m;
                    else if (TryReadArg(args, ref i, "--coop-tickrate", out v) && int.TryParse(v, out int tr)) cfg.tickRate = tr;
                    else if (TryReadArg(args, ref i, "--coop-world", out v)) cfg.worldName = v;
                    else if (TryReadArg(args, ref i, "--coop-seed", out v) && int.TryParse(v, out int sd)) cfg.worldSeed = sd;
                    else if (TryReadArg(args, ref i, "--coop-slot", out v)) cfg.continueSlotId = v;
                    else if (TryReadArg(args, ref i, "--coop-password", out v)) cfg.roomPassword = v;
                    else if (TryReadArg(args, ref i, "--coop-sandbox", out v) && bool.TryParse(v, out bool sb)) cfg.useSaveSandbox = sb;
                    else if (TryReadArg(args, ref i, "--coop-sandbox-dir", out v)) cfg.sandboxSaveDir = v;
                }
            }
            catch { }
        }

        private static bool TryReadArg(string[] args, ref int idx, string flag, out string value)
        {
            string cur = args[idx] ?? "";
            if (cur.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
            {
                value = cur.Substring(flag.Length + 1);
                return true;
            }
            if (cur.Equals(flag, StringComparison.OrdinalIgnoreCase) && idx + 1 < args.Length)
            {
                value = args[++idx];
                return true;
            }
            value = null;
            return false;
        }

        private static void Sanitize(CoopConfig cfg)
        {
            if (string.IsNullOrWhiteSpace(cfg.transport)) cfg.transport = "KCP";
            cfg.transport = cfg.transport.Equals("Telepathy", StringComparison.OrdinalIgnoreCase) ? "Telepathy" : "KCP";
            cfg.hostBindPort = Clamp(cfg.hostBindPort, 1024, 65534);
            cfg.joinPort = Clamp(cfg.joinPort, 1, 65534);
            cfg.maxPlayers = Clamp(cfg.maxPlayers, 2, 8);
            cfg.tickRate = Clamp(cfg.tickRate, 15, 60);
            cfg.kcpIntervalMs = Clamp(cfg.kcpIntervalMs, 5, 50);
            cfg.kcpTimeoutMs = Clamp(cfg.kcpTimeoutMs, 5000, 60000);
            cfg.reconnectMaxAttempts = Clamp(cfg.reconnectMaxAttempts, 1, 20);
            if (cfg.reconnectBaseDelaySec < 1f) cfg.reconnectBaseDelaySec = 1f;
            if (string.IsNullOrWhiteSpace(cfg.worldName)) cfg.worldName = "Nomad Coop V1";
            if (string.IsNullOrWhiteSpace(cfg.sandboxSaveDir))
                cfg.sandboxSaveDir = @"D:\NomadDrive_CoopBackups\sandbox_saves\EvilSave";
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
