using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace YzuNetLogin
{
    static class AppPaths
    {
        public static readonly string Dir =
            ResolveDir();

        static string ExeDir()
        {
            try
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.GetEntryAssembly();
                if (asm != null)
                {
                    string loc = asm.Location;
                    if (!string.IsNullOrEmpty(loc)) return Path.GetDirectoryName(loc);
                }
            }
            catch { }
            try { return Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath); } catch { }
            return Environment.CurrentDirectory;
        }

        static bool IsWritable(string d)
        {
            string probe = null;
            try
            {
                if (string.IsNullOrEmpty(d) || !Directory.Exists(d)) return false;
                probe = Path.Combine(d, ".wprobe-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                using (FileStream fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write)) { fs.WriteByte(0); }
                return true;
            }
            catch { return false; }
            finally { try { if (probe != null && File.Exists(probe)) File.Delete(probe); } catch { } }
        }

        // 数据目录解析顺序：
        // 1) 便携模式：exe 同目录存在 config.ini 或 portable.txt 且可写，则数据与日志均存放于该目录
        // 2) 旧安装位置 D:\YzuNetLogin 已存在则沿用，老用户无感
        // 3) 兜底：%LOCALAPPDATA%\YzuNetLogin，普通用户权限即可写入
        static string ResolveDir()
        {
            try
            {
                string ed = ExeDir();
                if (!string.IsNullOrEmpty(ed) &&
                    (File.Exists(Path.Combine(ed, "portable.txt")) || File.Exists(Path.Combine(ed, "config.ini"))) &&
                    IsWritable(ed))
                    return ed;
            }
            catch { }

            string legacy = @"D:\YzuNetLogin";
            try
            {
                if (Directory.Exists(legacy)) return legacy;
                Directory.CreateDirectory(legacy);
                return legacy;
            }
            catch { }

            string fb = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YzuNetLogin");
            try { Directory.CreateDirectory(fb); } catch { }
            return fb;
        }

        public static string ConfigFile { get { return Path.Combine(Dir, "config.ini"); } }
        public static string SecretFile { get { return Path.Combine(Dir, "secret.dat"); } }
        public static string PauseFile { get { return Path.Combine(Dir, "pause.txt"); } }
        public static string LogDir { get { return Path.Combine(Dir, "logs"); } }

        public static void EnsureDir()
        {
            try { Directory.CreateDirectory(Dir); } catch { }
            try { Directory.CreateDirectory(LogDir); } catch { }
        }
    }

    class AppConfig
    {
        Dictionary<string, string> map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public AppConfig()
        {
            SetDefault("probe_url", "http://connect.rom.miui.com/generate_204");
            // 取自 2026-11-10 诊断包中已返回 HTTP 204 的地址；可清空禁用或按实测更新。
            SetDefault("probe_fallback_ipv4", "111.13.213.69");
            SetDefault("portal_host", "10.245.2.19");
            SetDefault("auth_host", "sso.yzu.edu.cn");
            // 扬大统一身份认证实测 IPv4；仅当 DNS 失败或全返回代理 Fake-IP 时作为兜底，
            // 请求仍强制校验证书链且证书必须签发给 auth_host；可清空禁用。
            SetDefault("auth_fallback_ipv4", "58.192.134.46");
            SetDefault("username", "");
            SetDefault("interval_online_ms", "15000");
            SetDefault("interval_offline_ms", "3000");
            SetDefault("interval_unknown_ms", "300000");
            SetDefault("timeout_ms", "15000");
            SetDefault("max_failures", "3");
            SetDefault("log_keep_days", "14");
            SetDefault("notify", "1");
            SetDefault("auto_start", "1");
            SetDefault("service", "");
            SetDefault("service_learned", "");
        }

        void SetDefault(string k, string v) { if (!map.ContainsKey(k)) map[k] = v; }

        public string GetS(string k, string d)
        {
            string v;
            if (map.TryGetValue(k, out v) && v != null) return v;
            return d;
        }

        public int GetI(string k, int d)
        {
            int r;
            if (int.TryParse(GetS(k, ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out r)) return r;
            return d;
        }

        public bool GetB(string k, bool d)
        {
            string v = GetS(k, d ? "1" : "0").Trim();
            return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        public void Set(string k, string v) { map[k] = v == null ? "" : v; }

        public void Load()
        {
            try
            {
                if (!File.Exists(AppPaths.ConfigFile)) return;
                string[] lines = File.ReadAllLines(AppPaths.ConfigFile, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++)
                {
                    string ln = lines[i].Trim();
                    if (ln.Length == 0 || ln.StartsWith("#")) continue;
                    int p = ln.IndexOf('=');
                    if (p <= 0) continue;
                    map[ln.Substring(0, p).Trim()] = ln.Substring(p + 1).Trim();
                }
            }
            catch (Exception ex) { Logger.Warn("读取配置失败：" + ex.Message); }
        }

        public void Save()
        {
            try
            {
                AppPaths.EnsureDir();
                List<string> keys = new List<string>(map.Keys);
                keys.Sort(StringComparer.OrdinalIgnoreCase);
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("# 扬大校园网自动认证 配置文件");
                for (int i = 0; i < keys.Count; i++)
                    sb.AppendLine(keys[i] + "=" + map[keys[i]]);
                Atomic.WriteAllText(AppPaths.ConfigFile, sb.ToString(), new UTF8Encoding(true));
            }
            catch (Exception ex) { Logger.Warn("保存配置失败：" + ex.Message); }
        }
    }

    // 原子写入：先写临时文件再替换，避免写到一半崩溃或被安全软件中断导致配置/凭据文件损坏
    static class Atomic
    {
        public static void WriteAllBytes(string path, byte[] data)
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, data);
            Swap(tmp, path);
        }

        public static void WriteAllText(string path, string text, Encoding enc)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, enc);
            Swap(tmp, path);
        }

        static void Swap(string tmp, string path)
        {
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); return; }
                catch { }
            }
            try { File.Move(tmp, path); return; }
            catch { }
            File.Copy(tmp, path, true);
            try { File.Delete(tmp); } catch { }
        }
    }

    static class Logger
    {
        static readonly object gate = new object();
        static readonly List<string> recent = new List<string>();
        public static event Action<string> LineAdded;

        public static void Write(string level, string msg)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " [" + level + "] " + msg;
            lock (gate)
            {
                recent.Add(line);
                if (recent.Count > 800) recent.RemoveRange(0, recent.Count - 800);
                try
                {
                    AppPaths.EnsureDir();
                    File.AppendAllText(Path.Combine(AppPaths.LogDir, DateTime.Now.ToString("yyyy-MM-dd") + ".log"),
                        line + "\r\n", new UTF8Encoding(false));
                }
                catch { }
            }
            Action<string> h = LineAdded;
            if (h != null) { try { h(line); } catch { } }
        }

        public static void Info(string m) { Write("信息", m); }
        public static void Ok(string m) { Write("成功", m); }
        public static void Warn(string m) { Write("提示", m); }
        public static void Error(string m) { Write("错误", m); }
        public static void Diag(string m) { Write("诊断", m); }

        public static string[] Snapshot()
        {
            lock (gate) { return recent.ToArray(); }
        }

        public static void Cleanup(int days)
        {
            try
            {
                if (days < 1) days = 1;
                DateTime limit = DateTime.Now.Date.AddDays(-days);
                string[] files = Directory.GetFiles(AppPaths.LogDir, "*.log");
                for (int i = 0; i < files.Length; i++)
                {
                    string name = Path.GetFileNameWithoutExtension(files[i]);
                    DateTime d;
                    if (DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out d) && d < limit)
                        File.Delete(files[i]);
                }
            }
            catch { }
        }
    }

    static class Secrets
    {
        public static bool Exists()
        {
            try { return File.Exists(AppPaths.SecretFile) && new FileInfo(AppPaths.SecretFile).Length > 0; }
            catch { return false; }
        }

        public static void Save(string user, string pass)
        {
            AppPaths.EnsureDir();
            byte[] raw = Encoding.UTF8.GetBytes(user + "\n" + pass);
            byte[] enc = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            Atomic.WriteAllBytes(AppPaths.SecretFile, enc);
        }

        public static bool Load(out string user, out string pass)
        {
            user = ""; pass = "";
            try
            {
                if (!File.Exists(AppPaths.SecretFile)) return false;
                byte[] enc = File.ReadAllBytes(AppPaths.SecretFile);
                byte[] raw = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
                string s = Encoding.UTF8.GetString(raw);
                int p = s.IndexOf('\n');
                if (p < 0) { user = s.Trim(); return user.Length > 0; }
                user = s.Substring(0, p).Trim();
                pass = s.Substring(p + 1);
                return user.Length > 0;
            }
            catch (Exception ex) { Logger.Warn("读取已保存凭据失败：" + ex.Message); return false; }
        }

        public static void Delete()
        {
            try { if (File.Exists(AppPaths.SecretFile)) File.Delete(AppPaths.SecretFile); } catch { }
        }
    }

    class HttpResult
    {
        public int Status;
        public string Location = "";
        public string Body = "";
        public string ContentType = "";
        public string Url = "";
        public string Error = "";
    }

    class HttpLite
    {
        public CookieContainer Cookies = new CookieContainer();

        public void ClearCookies(out string detail)
        {
            int n = Cookies.Count;
            Cookies = new CookieContainer();
            detail = n + " 个 Cookie";
        }
        public int TimeoutMs = InitTimeout();

        static int InitTimeout()
        {
            try
            {
                string v = Environment.GetEnvironmentVariable("YZU_TIMEOUT_MS");
                int n;
                if (v != null && int.TryParse(v, out n) && n > 100) return n;
            }
            catch { }
            return 8000;
        }
        public string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36 Edg/124.0.0.0";

        static Dictionary<string, string> Pinned = new Dictionary<string, string>();
        public Dictionary<string, string> FallbackIpv4 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static void ClearPinned()
        {
            lock (Pinned) { Pinned.Clear(); }
        }

        // 识别 Clash/Mihomo/Sing-box Fake-IP（198.18.0.0/15）等不可作为真实直连/缓存目标的虚拟地址
        internal static bool IsFakeOrUnusableIp(IPAddress ip)
        {
            if (ip == null) return true;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b.Length == 4)
                {
                    if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true; // RFC 2544 / TUN Fake-IP
                    if (b[0] == 0) return true;                                  // 0.0.0.0/8
                    if (b[0] == 169 && b[1] == 254) return true;                 // APIPA
                }
                return false;
            }
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                byte[] b = ip.GetAddressBytes();
                if (b.Length == 16 && (b[0] & 0xFE) == 0xFC) return true;        // fc00::/7 虚拟/私网地址
            }
            return false;
        }

        protected virtual IPAddress[] ResolveHost(string host)
        {
            return Dns.GetHostAddresses(host);
        }

        protected virtual HttpResult SendOnce(string method, string url, string body, string contentType, string forcedHost, int timeoutMs = 0)
        {
            return RequestOnce(method, url, body, contentType, forcedHost, timeoutMs);
        }

        bool TryFallbackIpv4(string host, string method, string url, string body, string contentType, out HttpResult result)
        {
            result = null;
            string fb;
            IPAddress fbIp;
            if (!FallbackIpv4.TryGetValue(host, out fb) || string.IsNullOrEmpty(fb) ||
                !IPAddress.TryParse(fb, out fbIp) ||
                fbIp.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                IsFakeOrUnusableIp(fbIp))
                return false;
            Logger.Warn("尝试使用备用直连地址访问 " + host + " → " + fbIp + "（保留严格证书与主机名校验）");
            HttpResult rFb = SendOnce(method, ReplaceHost(url, fbIp), body, contentType, host);
            Logger.Warn("  备用直连 " + fbIp + " 结果：" + (rFb.Error.Length > 0 ? rFb.Error : ("HTTP " + rFb.Status)));
            if (rFb.Error.Length == 0 && rFb.Status > 0)
            {
                rFb.Url = url;
                result = rFb;
                return true;
            }
            return false;
        }

        public virtual HttpResult Request(string method, string url, string body, string contentType)
        {
            string host = null;
            try { host = new Uri(url).Host; } catch { }
            IPAddress lit = null;
            if (host == null || IPAddress.TryParse(host, out lit))
                return SendOnce(method, url, body, contentType, null);

            string pin = null;
            lock (Pinned) { Pinned.TryGetValue(host, out pin); }
            if (pin != null)
            {
                IPAddress pinIp;
                if (!IPAddress.TryParse(pin, out pinIp) || IsFakeOrUnusableIp(pinIp))
                {
                    lock (Pinned) { Pinned.Remove(host); }
                }
                else
                {
                    HttpResult rp = SendOnce(method, ReplaceHost(url, pinIp), body, contentType, host);
                    if (rp.Error.Length == 0 && rp.Status > 0) { rp.Url = url; return rp; }
                    // 缓存地址一旦失效立即清除，避免后续反复撞死地址
                    lock (Pinned) { Pinned.Remove(host); }
                }
            }

            IPAddress[] addrs = null;
            try { addrs = ResolveHost(host); } catch { }
            List<IPAddress> realV4 = new List<IPAddress>();
            List<IPAddress> realV6 = new List<IPAddress>();
            string fakeSample = null;
            if (addrs != null)
            {
                foreach (IPAddress a in addrs)
                {
                    if (IsFakeOrUnusableIp(a))
                    {
                        if (fakeSample == null) fakeSample = a.ToString();
                        continue;
                    }
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) realV4.Add(a);
                    else realV6.Add(a);
                }
            }

            // 1) DNS 解析全部返回代理 Fake-IP（例如 Clash TUN 劫持未放行该域名）
            if (fakeSample != null && realV4.Count == 0 && realV6.Count == 0)
            {
                Logger.Warn("检测到 " + host + " 被解析为代理虚拟地址（" + fakeSample + "），已跳过该虚拟地址");
                HttpResult rFb;
                if (TryFallbackIpv4(host, method, url, body, contentType, out rFb)) return rFb;
                if (SupportsProbeAddress(url))
                    return new HttpResult { Url = url, Error = "域名被代理虚拟地址接管（" + fakeSample + "）" };
                // 其他自定义域名允许正常尝试一次，但绝不写入 Pinned 缓存
                return SendOnce(method, url, body, contentType, null);
            }

            // 2) 双栈主机同时存在真实 IPv4 与 IPv6（如 sso.yzu.edu.cn）：优先尝试 IPv4，避免未认证时 IPv6 干等超时
            if (realV4.Count > 0 && realV6.Count > 0)
            {
                foreach (IPAddress a in realV4)
                {
                    HttpResult r4 = SendOnce(method, ReplaceHost(url, a), body, contentType, host);
                    if (r4.Error.Length == 0 && r4.Status > 0)
                    {
                        lock (Pinned) { Pinned[host] = a.ToString(); }
                        r4.Url = url;
                        return r4;
                    }
                }
            }

            HttpResult r = SendOnce(method, url, body, contentType, null);
            if (r.Status > 0 || r.Error.Length == 0) return r;

            // 3) 常规请求失败后的逐地址重试与备用 IPv4 兜底
            if (realV4.Count == 0 && realV6.Count == 0)
            {
                HttpResult rFb;
                if (TryFallbackIpv4(host, method, url, body, contentType, out rFb)) return rFb;
                return r;
            }

            Logger.Warn("请求失败（" + r.Error + "），改用逐地址直连重试：" + url);
            List<IPAddress> ordered = new List<IPAddress>();
            ordered.AddRange(realV4);
            ordered.AddRange(realV6);
            foreach (IPAddress a in ordered)
            {
                HttpResult r2 = SendOnce(method, ReplaceHost(url, a), body, contentType, host);
                Logger.Warn("  直连 " + a + " 结果：" + (r2.Error.Length > 0 ? r2.Error : ("HTTP " + r2.Status)));
                if (r2.Error.Length == 0 && r2.Status > 0)
                {
                    lock (Pinned) { Pinned[host] = a.ToString(); }
                    Logger.Warn("已记住 " + host + " 可用地址：" + a);
                    r2.Url = url;
                    return r2;
                }
            }
            HttpResult rFb2;
            if (TryFallbackIpv4(host, method, url, body, contentType, out rFb2)) return rFb2;
            return r;
        }

        internal static bool SupportsProbeAddress(string url)
        {
            Uri u;
            return Uri.TryCreate(url, UriKind.Absolute, out u) && u.Scheme == "http" &&
                u.Port == 80 && u.UserInfo.Length == 0 &&
                string.Equals(u.Host, "connect.rom.miui.com", StringComparison.OrdinalIgnoreCase) &&
                u.AbsolutePath == "/generate_204" && u.Query.Length == 0 && u.Fragment.Length == 0;
        }

        // 仅用于无凭据的 HTTP 连通性探测，保留原 Host；不影响认证请求和证书校验。
        public virtual HttpResult RequestProbeAtAddress(string url, string address)
        {
            IPAddress ip;
            if (!SupportsProbeAddress(url) || !IPAddress.TryParse(address, out ip) ||
                ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
                IsFakeOrUnusableIp(ip))
                return new HttpResult { Error = "备用探测地址不适用" };
            HttpResult r = SendOnce("GET", ReplaceHost(url, ip), null, null, new Uri(url).Host,
                Math.Min(TimeoutMs, 5000));
            r.Url = url;
            return r;
        }

        static string ReplaceHost(string url, IPAddress ip)
        {
            Uri u = new Uri(url);
            string h = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + ip + "]" : ip.ToString();
            string port = u.IsDefaultPort ? "" : (":" + u.Port);
            return u.Scheme + "://" + h + port + u.PathAndQuery;
        }

// 证书校验：仅在“证书链有效、仅与被访问的 IP 不匹配”这一种情形下，
// 改为核对证书是否确实签发给目标主机名；其余任何证书错误一律拒绝。
static bool CertOk(string host, System.Security.Cryptography.X509Certificates.X509Certificate cert,
                   System.Security.Cryptography.X509Certificates.X509Chain chain, System.Net.Security.SslPolicyErrors errors)
{
    if (errors == System.Net.Security.SslPolicyErrors.None) return true;
    if (cert == null || errors != System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch) return false;
    if (string.IsNullOrEmpty(host)) return false;
    try
    {
        System.Security.Cryptography.X509Certificates.X509Certificate2 c2 = new System.Security.Cryptography.X509Certificates.X509Certificate2(cert);
        foreach (System.Security.Cryptography.X509Certificates.X509Extension ex in c2.Extensions)
        {
            if (ex.Oid == null || ex.Oid.Value != "2.5.29.17") continue;
            foreach (string name in DnsNames(ex.Format(false)))
                if (HostMatch(name, host)) return true;
        }
        string cn = c2.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
        if (!string.IsNullOrEmpty(cn) && HostMatch(cn, host)) return true;
    }
    catch { }
    return false;
}

// 从证书 SAN 的格式化文本中取出 DNS 名称项
static IEnumerable<string> DnsNames(string formatted)
{
    if (formatted == null) yield break;
    foreach (string part in formatted.Split(','))
    {
        string item = part.Trim();
        if (item.StartsWith("DNS Name=", StringComparison.OrdinalIgnoreCase))
            yield return item.Substring(9).Trim();
    }
}

// 主机名匹配：完全一致，或 *.example.com 只覆盖一层标签
static bool HostMatch(string certName, string host)
{
    if (string.IsNullOrEmpty(certName) || string.IsNullOrEmpty(host)) return false;
    if (string.Equals(certName, host, StringComparison.OrdinalIgnoreCase)) return true;
    if (certName.StartsWith("*.", StringComparison.Ordinal))
    {
        string suffix = certName.Substring(1);
        if (host.Length > suffix.Length && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            string label = host.Substring(0, host.Length - suffix.Length);
            return label.Length > 0 && label.IndexOf(".") < 0;
        }
    }
    return false;
}

        HttpResult RequestOnce(string method, string url, string body, string contentType, string forcedHost, int timeoutMs = 0)
        {
            HttpResult r = new HttpResult();
            r.Url = url;
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.AllowAutoRedirect = false;
                req.Timeout = timeoutMs > 0 ? timeoutMs : TimeoutMs;
                req.ReadWriteTimeout = timeoutMs > 0 ? timeoutMs : TimeoutMs;
                req.CookieContainer = Cookies;
                req.UserAgent = UserAgent;
                req.KeepAlive = false;
                req.Proxy = null;   // 直连访问，不受本机代理设置影响，确保探测结果反映校园网真实状态
                req.ServicePoint.Expect100Continue = false;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                req.Accept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
                req.Headers["Accept-Language"] = "zh-CN,zh;q=0.9";
                if (forcedHost != null)
                {
                    req.Host = forcedHost;
                    // 以 IP 直连访问时，仍要求服务器证书确实签发给目标主机名；回调仅作用于本请求，不修改进程级设置
                    string wantHost = forcedHost;
                    req.ServerCertificateValidationCallback = delegate(object certSender, System.Security.Cryptography.X509Certificates.X509Certificate cert, System.Security.Cryptography.X509Certificates.X509Chain chain, System.Net.Security.SslPolicyErrors certErrors)
                    {
                        return CertOk(wantHost, cert, chain, certErrors);
                    };
                }
                if (method == "POST")
                {
                    req.ContentType = contentType == null ? "application/x-www-form-urlencoded" : contentType;
                    byte[] data = Encoding.UTF8.GetBytes(body == null ? "" : body);   // 纯 ASCII 时字节完全相同，非 ASCII 不再被静默替换
                    req.ContentLength = data.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    Fill(r, resp);
                }
            }
            catch (WebException we)
            {
                if (we.Response != null)
                {
                    try { Fill(r, (HttpWebResponse)we.Response); }
                    catch { r.Error = we.Message; }
                    finally { try { we.Response.Close(); } catch { } }
                }
                else r.Error = we.Message;
            }
            catch (Exception ex) { r.Error = ex.Message; }
            return r;
        }


        void Fill(HttpResult r, HttpWebResponse resp)
        {
            r.Status = (int)resp.StatusCode;
            r.ContentType = resp.ContentType == null ? "" : resp.ContentType;
            string loc = resp.Headers["Location"];
            r.Location = loc == null ? "" : loc;
            byte[] buf;
            using (Stream s = resp.GetResponseStream())
            {
                MemoryStream ms = new MemoryStream();
                byte[] tmp = new byte[8192];
                int n;
                while ((n = s.Read(tmp, 0, tmp.Length)) > 0) ms.Write(tmp, 0, n);
                buf = ms.ToArray();
            }
            r.Body = Decode(buf, resp.CharacterSet);
        }

        static string Decode(byte[] buf, string charset)
        {
            string cs = charset == null ? "" : charset.Trim('"', '\'', ' ').ToLowerInvariant();
            // 关键修复：服务器不声明字符集时 .NET 默认按 latin1 解码，UTF-8 中文会变成「æ—...」乱码；只有明确非 latin1 才直接采用
            if (cs.Length > 0 && cs != "iso-8859-1" && cs != "latin1")
            {
                try { return Encoding.GetEncoding(cs).GetString(buf); } catch { }
            }
            try { return (new UTF8Encoding(false, true)).GetString(buf); } catch { }
            try { return Encoding.GetEncoding(936).GetString(buf); } catch { }
            return Encoding.UTF8.GetString(buf);
        }
    }

    static class CryptoHelper
    {
        public static string EncryptPassword(string plain, string croyptoBase64)
        {
            byte[] key = Convert.FromBase64String(croyptoBase64.Trim());
            if (key.Length != 16 && key.Length != 24 && key.Length != 32)
                throw new Exception("密钥长度异常：" + key.Length + " 字节");
            using (Aes aes = Aes.Create())
            {
                aes.Key = key;
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.PKCS7;
                byte[] pt = Encoding.UTF8.GetBytes(plain);
                using (ICryptoTransform t = aes.CreateEncryptor())
                {
                    byte[] ct = t.TransformFinalBlock(pt, 0, pt.Length);
                    return Convert.ToBase64String(ct);
                }
            }
        }
    }
}

namespace YzuNetLogin
{
    enum NetState { Unknown, Online, Offline }

    class ProbeResult
    {
        public NetState State = NetState.Unknown;
        public string PortalUrl = "";
        public string Detail = "";
    }

    class AuthResult
    {
        public bool Ok;
        public bool NeedHuman;
        public string Message = "";
    }

    class CasResult
    {
        public bool Ok;
        public bool Captcha;
        public string Message = "";
        public string LandingUrl = "";
        public string LandingHtml = "";
    }

    class AuthFlow
    {
        readonly AppConfig cfg;
        public readonly HttpLite Http;

        public AuthFlow(AppConfig c) : this(c, new HttpLite()) { }

        internal AuthFlow(AppConfig c, HttpLite http)
        {
            cfg = c;
            Http = http;
            Http.TimeoutMs = c.GetI("timeout_ms", 15000);
            string authHost = c.GetS("auth_host", "sso.yzu.edu.cn").Trim();
            string authFb = c.GetS("auth_fallback_ipv4", "58.192.134.46").Trim();
            IPAddress fbIp;
            // 仅对默认扬大统一身份认证主机启用默认 IPv4 兜底，避免错发到无关主机
            if (string.Equals(authHost, "sso.yzu.edu.cn", StringComparison.OrdinalIgnoreCase) &&
                authFb.Length > 0 && IPAddress.TryParse(authFb, out fbIp) &&
                fbIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                !HttpLite.IsFakeOrUnusableIp(fbIp))
            {
                Http.FallbackIpv4[authHost] = fbIp.ToString();
            }
        }

        public static string Abs(string baseUrl, string loc)
        {
            try { return new Uri(new Uri(baseUrl), loc).ToString(); }
            catch { return loc; }
        }

        static bool SameHost(string a, string b)
        {
            try { return string.Equals(new Uri(a).Host, new Uri(b).Host, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        static string Esc(string s) { return Uri.EscapeDataString(s == null ? "" : s); }
        static string Esc2(string s) { return Uri.EscapeDataString(Uri.EscapeDataString(s == null ? "" : s)); }

        static string Clip(string s, int n)
        {
            if (s == null) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= n ? s : s.Substring(0, n) + "...";
        }

        public ProbeResult Probe()
        {
            ProbeResult pr = new ProbeResult();
            string url = cfg.GetS("probe_url", "http://connect.rom.miui.com/generate_204");
            bool directProbe = false;
            string fallbackAddress = cfg.GetS("probe_fallback_ipv4", "111.13.213.69").Trim();
            for (int hop = 0; hop < 4; hop++)
            {
                HttpResult r = directProbe ? Http.RequestProbeAtAddress(url, fallbackAddress) :
                    Http.Request("GET", url, null, null);
                if (hop == 0 && !string.IsNullOrEmpty(r.Error) &&
                    fallbackAddress.Length > 0 && HttpLite.SupportsProbeAddress(url))
                {
                    Logger.Warn("主探测失败（" + r.Error + "），尝试不依赖 DNS 的备用探测：" + fallbackAddress);
                    directProbe = true;
                    r = Http.RequestProbeAtAddress(url, fallbackAddress);
                    Logger.Diag("备用探测结果：" + (!string.IsNullOrEmpty(r.Error) ? r.Error : "HTTP " + r.Status));
                }
                if (r.Error != null && r.Error.Length > 0)
                {
                    pr.State = NetState.Unknown;
                    pr.Detail = "探测请求失败：" + r.Error;
                    return pr;
                }
                if (r.Status == 204)
                {
                    pr.State = NetState.Online;
                    pr.Detail = "HTTP 204";
                    return pr;
                }
                if (r.Status >= 300 && r.Status < 400 && r.Location.Length > 0)
                {
                    string next = Abs(url, r.Location);
                    if (next.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        pr.State = NetState.Unknown;
                        pr.Detail = "探测被重定向到登出页，已忽略";
                        return pr;
                    }
                    if (SameHost(next, url)) { url = next; continue; }
                    if (directProbe && !IsSchoolProbePortal(next))
                    {
                        pr.Detail = "备用探测被重定向到非学校门户，无法确认网络状态";
                        return pr;
                    }
                    pr.State = NetState.Offline;
                    pr.PortalUrl = next;
                    pr.Detail = "被重定向到门户";
                    return pr;
                }
                if (r.Status == 200)
                {
                    string p = FindPortalUrl(r.Body);
                    if (p != null && (!directProbe || IsSchoolProbePortal(p)))
                    {
                        pr.State = NetState.Offline;
                        pr.PortalUrl = p;
                        pr.Detail = "未认证（已被校园网门户拦截跳转）";
                        return pr;
                    }
                    if (directProbe)
                    {
                        pr.Detail = "备用探测未返回 204 或学校门户，无法确认网络状态";
                        return pr;
                    }
                    pr.State = NetState.Online;
                    pr.Detail = "HTTP 200（非门户拦截）";
                    return pr;
                }
                pr.State = NetState.Unknown;
                pr.Detail = "HTTP " + r.Status;
                return pr;
            }
            pr.State = NetState.Unknown;
            pr.Detail = "重定向次数过多";
            return pr;
        }

        static string FindPortalUrl(string body)
        {
            if (string.IsNullOrEmpty(body)) return null;
            Match m = Regex.Match(body, "https?://[^\\s\"'<>]*eportal[^\\s\"'<>]*", RegexOptions.IgnoreCase);
            if (m.Success) return m.Value;
            return null;
        }

        bool IsSchoolProbePortal(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) ||
                (u.Scheme != "http" && u.Scheme != "https") || u.UserInfo.Length > 0)
                return false;
            bool gateway = u.Host == "10.245.2.19" || u.Host == "10.245.2.20" ||
                SameHost(url, "http://" + cfg.GetS("portal_host", "10.245.2.19"));
            if (gateway && u.AbsolutePath.StartsWith("/eportal/", StringComparison.OrdinalIgnoreCase)) return true;
            return string.Equals(u.Host, cfg.GetS("auth_host", "sso.yzu.edu.cn"), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(u.AbsolutePath, "/login", StringComparison.OrdinalIgnoreCase);
        }

        public AuthResult Authenticate(string portalUrl)
        {
            AuthResult ar = new AuthResult();
            string pageUrl = portalUrl;
            string html = null;

            if (string.IsNullOrEmpty(pageUrl))
            {
                ProbeResult p0 = Probe();
                if (p0.State == NetState.Online) { ar.Ok = true; ar.Message = "网络已认证"; return ar; }
                pageUrl = p0.PortalUrl;
            }
            if (string.IsNullOrEmpty(pageUrl)) { ar.Message = "没有拿到门户地址，无法认证"; return ar; }

            Logger.Info("开始认证流程，门户地址已获取");
            int pq = pageUrl.IndexOf('?');
            PortalQuery = (pq >= 0 && pq < pageUrl.Length - 1) ? pageUrl.Substring(pq + 1) : "";
            for (int hop = 0; hop < 8; hop++)
            {
                HttpResult r = Http.Request("GET", pageUrl, null, null);
                if (r.Error != null && r.Error.Length > 0) { Logger.Warn("访问门户失败：" + r.Error + "（地址 " + pageUrl + "）"); ar.Message = "访问门户失败：" + r.Error + "（地址 " + pageUrl + "）"; return ar; }
                Logger.Diag("门户响应 " + r.Status + " ← " + pageUrl);
                if (r.Status >= 300 && r.Status < 400 && r.Location.Length > 0)
                {
                    pageUrl = Abs(pageUrl, r.Location);
                    Logger.Diag("重定向目标 → " + pageUrl);
                    if (pageUrl.IndexOf("sso.", StringComparison.OrdinalIgnoreCase) >= 0)
                        Logger.Info("门户已把请求导向统一身份认证");
                    if (pageUrl.IndexOf("service=http", StringComparison.OrdinalIgnoreCase) >= 0 && pageUrl.IndexOf("&") >= 0)
                    {
                        int sp = pageUrl.IndexOf("service=", StringComparison.OrdinalIgnoreCase) + 8;
                        if (sp > 8)
                        {
                            string svcUrl = pageUrl.Substring(sp);
                            if (svcUrl.IndexOf("&") >= 0)
                            {
                                pageUrl = pageUrl.Substring(0, sp) + Esc(svcUrl);
                                Logger.Diag("cas service encoded=" + Clip(Mask(pageUrl), 240));
                            }
                        }
                    }
                    if (pageUrl.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        string ckd;
                        Http.ClearCookies(out ckd);
                        Logger.Info("统一身份认证会话已存在（被导向登出页），已清空本地会话（" + ckd + "）后重新开始");
                        pageUrl = portalUrl;
                        continue;
                    }
                    continue;
                }
                html = r.Body;
                break;
            }
            if (html == null) { ar.Message = "门户跳转过多，未取到页面"; return ar; }

            if (html.IndexOf("login-page-flowkey", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Logger.Info("已到达统一身份认证登录页");
                CasResult cr = DoCasLogin(pageUrl, html);
                if (!cr.Ok)
                {
                    ar.Message = cr.Message;
                    ar.NeedHuman = cr.Captcha;
                    return ar;
                }
                Logger.Ok("统一身份认证已通过，已拿到票据");
                ProbeResult p1 = Probe();
                if (p1.State == NetState.Online) { ar.Ok = true; ar.Message = "统一身份认证后网络已恢复"; return ar; }
                Logger.Info("票据已回跳，门户仍要求完成授权，改用门户接口");
                portalUrl = cr.LandingUrl.Length > 0 ? cr.LandingUrl : portalUrl;
            }
            else if (html.IndexOf("eportal", StringComparison.OrdinalIgnoreCase) < 0)
            {
                if (logoutResets < 2 && !string.IsNullOrEmpty(pageUrl)
                    && pageUrl.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string ckd2;
                    logoutResets++;
                    Http.ClearCookies(out ckd2);
                    Logger.Info("统一身份认证会话已存在（取到登出页），已清空本地会话（" + ckd2 + "）后重新开始认证");
                    ProbeResult prr = Probe();
                    if (prr.State == NetState.Online) { ar.Ok = true; ar.Message = "网络已认证"; return ar; }
                    return Authenticate(prr.PortalUrl.Length > 0 ? prr.PortalUrl : portalUrl);
                }
                ar.Message = "取到的页面既不是认证页也不是门户页，已停止（避免盲目重试）";
                ar.NeedHuman = true;
                return ar;
            }

            string pageUrl2 = portalUrl;
            string html2 = html;
            for (int hop2 = 0; hop2 < 3; hop2++)
            {
                string nxt = "";
                if (nxt.Length == 0) break;
                pageUrl2 = Abs(pageUrl2, nxt);
                Logger.Diag("门户页要求跳转 → " + pageUrl2);
                HttpResult r3 = Http.Request("GET", pageUrl2, null, null);
                if (r3.Error != null && r3.Error.Length > 0) { ar.Message = "门户跳转失败：" + r3.Error; return ar; }
                html2 = r3.Body;
                if (r3.Status >= 300 && r3.Status < 400 && r3.Location.Length > 0)
                {
                    pageUrl2 = Abs(pageUrl2, r3.Location);
                    Logger.Diag("重定向目标 → " + pageUrl2);
                }
            }
            for (int hop = 0; hop < 8; hop++)
            {
                if (pageUrl2.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) >= 0) { Logger.Warn("门户地址指向登出页，已拒绝访问"); break; }
                HttpResult r = Http.Request("GET", pageUrl2, null, null);
                if (r.Error != null && r.Error.Length > 0) break;
                if (r.Status >= 300 && r.Status < 400 && r.Location.Length > 0) { pageUrl2 = Abs(pageUrl2, r.Location); continue; }
                html2 = r.Body;
                break;
            }

            Logger.Diag("landing=" + Clip(Mask(pageUrl2), 260));
            for (int hop3 = 0; hop3 < 4; hop3++)
            {
                if (html2 == null) break;
                if (html2.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) >= 0) break;
                bool real = html2.IndexOf("net_access_type", StringComparison.OrdinalIgnoreCase) >= 0 || html2.IndexOf("userId", StringComparison.OrdinalIgnoreCase) >= 0 || html2.Length > 2000;
                string nx = RedirectOf(html2);
                if (nx.Length == 0 || real) break;
                pageUrl2 = Abs(pageUrl2, nx);
                if (pageUrl2.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) >= 0) break;
                Logger.Diag("portal jump=" + Clip(Mask(pageUrl2), 200));
                HttpResult rh = Http.Request("GET", pageUrl2, null, null);
                if (rh.Error != null && rh.Error.Length > 0) break;
                if (rh.Status >= 300 && rh.Status < 400 && rh.Location.Length > 0)
                {
                    pageUrl2 = Abs(pageUrl2, rh.Location);
                    HttpResult rj = Http.Request("GET", pageUrl2, null, null);
                    if (rj.Error == null || rj.Error.Length == 0) html2 = rj.Body;
                }
                else html2 = rh.Body;
            }

            bool real9 = html2 != null && (html2.IndexOf("net_access_type", StringComparison.OrdinalIgnoreCase) >= 0 || html2.IndexOf("userId", StringComparison.OrdinalIgnoreCase) >= 0 || html2.Length > 2000);
            if (!real9 && portalUrl != null && portalUrl.Length > 0)
            {
                HttpResult rf = Http.Request("GET", portalUrl, null, null);
                if (rf.Error == null || rf.Error.Length == 0)
                {
                    int fl = rf.Body == null ? 0 : rf.Body.Length;
                    Logger.Diag("portal refetch=" + rf.Status + " " + fl);
                    if (fl > 300) { html2 = rf.Body; pageUrl2 = portalUrl; }
                }
            }
            string err;
            bool fatalSvc;
            if (!PortalLoginOfCas(pageUrl2, html2, out err, out fatalSvc))
            {
                ar.Message = "门户授权失败：" + err;
                ar.NeedHuman = fatalSvc;
                return ar;
            }
            Logger.Ok("门户已返回授权成功");

            ProbeResult p2 = Probe();
            if (p2.State == NetState.Online) { ar.Ok = true; ar.Message = "认证成功"; return ar; }
            ar.Message = "门户返回成功，但复检仍未联网（" + p2.Detail + "）";
            return ar;
        }

        public CasResult DoCasLogin(string pageUrl, string html)
        {
            CasResult cr = new CasResult();

            string flow = ElementText(html, "login-page-flowkey");
            string croy = ElementText(html, "login-croypto");
            string ltype = ElementText(html, "current-login-type");
            string captchaUrl = ElementText(html, "captcha-url");

            if (!string.IsNullOrEmpty(captchaUrl))
            {
                cr.Captcha = true;
                cr.Message = "认证页要求输入验证码，已停止自动登录，请手动登录一次";
                return cr;
            }
            if (string.IsNullOrEmpty(flow) || string.IsNullOrEmpty(croy))
            {
                cr.Message = "认证页结构异常：缺少 " + (string.IsNullOrEmpty(flow) ? "login-page-flowkey" : "login-croypto");
                return cr;
            }
            if (string.IsNullOrEmpty(ltype)) ltype = "UsernamePassword";
            Logger.Diag("认证页解析：flowkey " + flow.Length + " 字符，croypto " + croy.Length + " 字符，类型 " + ltype);

            string user, pass;
            if (!Secrets.Load(out user, out pass) || pass.Length == 0)
            {
                cr.Message = "尚未保存账号密码，请先在界面里保存";
                return cr;
            }

            string cipher;
            try { cipher = CryptoHelper.EncryptPassword(pass, croy); }
            catch (Exception ex) { cr.Message = "密码加密失败：" + ex.Message; return cr; }
            Logger.Diag("密码已加密：密文 " + cipher.Length + " 字符（Base64）");

            string action = pageUrl;
            StringBuilder sb = new StringBuilder();
            sb.Append("username=").Append(Esc(user));
            sb.Append("&type=").Append(Esc(ltype));
            sb.Append("&_eventId=submit");
            sb.Append("&geolocation=");
            sb.Append("&execution=").Append(Esc(flow));
            sb.Append("&captcha_code=");
            sb.Append("&croypto=").Append(Esc(croy));
            sb.Append("&password=").Append(Esc(cipher));
            sb.Append("&captcha_payload=").Append(Esc(CryptoHelper.EncryptPassword("", croy)));

            HttpResult r = Http.Request("POST", action, sb.ToString(), "application/x-www-form-urlencoded");
            if (r.Error != null && r.Error.Length > 0) { cr.Message = "提交认证失败：" + r.Error; return cr; }

            if (r.Status >= 300 && r.Status < 400 && r.Location.Length > 0)
            {
                string next = Abs(action, r.Location);
                bool ticket = next.IndexOf("ticket=", StringComparison.OrdinalIgnoreCase) >= 0;
                Logger.Info(ticket ? "已收到认证票据" : "认证已受理，正在跳转");
                if (next.IndexOf("/logout", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    cr.Message = "票据回跳被导向登出页，已拒绝访问";
                    return cr;
                }
                for (int hop = 0; hop < 8; hop++)
                {
                    HttpResult r2 = Http.Request("GET", next, null, null);
                    if (r2.Error != null && r2.Error.Length > 0) { cr.Message = "票据回跳失败：" + r2.Error; return cr; }
                    if (r2.Status >= 300 && r2.Status < 400 && r2.Location.Length > 0)
                    {
                        next = Abs(next, r2.Location);
                        continue;
                    }
                    cr.Ok = true;
                    cr.LandingUrl = next;
                    cr.LandingHtml = r2.Body;
                    return cr;
                }
                cr.Message = "票据回跳次数过多"; return cr;
            }

            string ecode = ElementText(r.Body, "login-error-code");
            string emsg = ElementText(r.Body, "login-error-msg");
            string cap = ElementText(r.Body, "captcha-url");
            if (!string.IsNullOrEmpty(cap))
            {
                cr.Captcha = true;
                cr.Message = "统一身份认证未通过，且页面要求验证码，请手动登录";
                return cr;
            }
            cr.Message = "统一身份认证未通过（HTTP " + r.Status + "）"
                + (string.IsNullOrEmpty(ecode) ? "" : "，错误码 " + ecode)
                + (string.IsNullOrEmpty(emsg) ? "" : "，" + Clip(emsg, 80));
            return cr;
        }

        static int logoutResets = 0;
        static string PortalQuery = "";

        internal static string PortalApiBase(string pageUrl, string configuredHost)
        {
            Uri portal;
            // 沿用当次门户的协议、主机和端口，避免 CAS 回跳到 .20 后仍向 .19 授权。
            if (Uri.TryCreate(pageUrl, UriKind.Absolute, out portal)
                && (portal.Scheme == Uri.UriSchemeHttp || portal.Scheme == Uri.UriSchemeHttps)
                && portal.UserInfo.Length == 0
                && portal.AbsolutePath.StartsWith("/eportal/", StringComparison.OrdinalIgnoreCase))
                return portal.GetLeftPart(UriPartial.Authority) + "/eportal/InterFace.do?method=";

            // 未取得有效门户页面时，才使用旧配置的备用主机；不接受路径或凭据。
            if (!Uri.TryCreate("http://" + configuredHost, UriKind.Absolute, out portal)
                || portal.Scheme != Uri.UriSchemeHttp || portal.Host.Length == 0
                || portal.UserInfo.Length != 0 || portal.AbsolutePath != "/"
                || portal.Query.Length != 0 || portal.Fragment.Length != 0)
                throw new ArgumentException("门户备用地址无效，请检查 portal_host 配置");
            return portal.GetLeftPart(UriPartial.Authority) + "/eportal/InterFace.do?method=";
        }

        public bool PortalLoginOfCas(string pageUrl, string html, out string err, out bool fatalOut)
        {
            err = "";
            fatalOut = false;
            if (string.IsNullOrEmpty(html)) { err = "没有门户页面内容"; return false; }
            Logger.Diag("门户页面 " + html.Length + " 字符；id 清单：" + IdList(html));
            Logger.Diag("门户页面正文摘要：" + Clip(Mask(StripTags(html)), 200));
            Logger.Diag("门户页面原文：" + Clip(Mask(html), 220));

            string user = InputValue(html, "username");
            if (string.IsNullOrEmpty(user)) user = InputValue(html, "userId");
            if (string.IsNullOrEmpty(user)) user = InputValue(html, "userName");
            if (string.IsNullOrEmpty(user))
            {
                string su, sp;
                if (Secrets.Load(out su, out sp)) user = su;
                if (string.IsNullOrEmpty(user)) { err = "门户页面没有账号字段，本地也没有可用账号"; return false; }
                Logger.Diag("门户页面没有账号字段，按统一身份认证已确认的账号继续授权");
            }

            string enc = InputValue(html, "passwordEncrypt");
            string svc = InputValue(html, "net_access_type");
            if (string.IsNullOrEmpty(svc)) svc = InputValue(html, "service");
            if (string.IsNullOrEmpty(svc)) svc = JsVar(html, "service");
            string mem = InputValue(html, "memoryService");
            if (!string.IsNullOrEmpty(mem) && mem != "##memoryService##") svc = mem;
            if (string.IsNullOrEmpty(enc)) enc = "false";

            string qs = PortalQuery;
            if (qs.Length == 0)
            {
                int q = pageUrl.IndexOf('?');
                if (q >= 0 && q < pageUrl.Length - 1) qs = pageUrl.Substring(q + 1);
            }
            if (qs.Length == 0) qs = JsVar(html, "queryString");
            Logger.Diag("门户授权：原始 queryString " + qs.Length + " 字符");

            string api;
            try { api = PortalApiBase(pageUrl, cfg.GetS("portal_host", "10.245.2.19")); }
            catch (ArgumentException ex) { err = ex.Message; return false; }
            Logger.Diag("门户接口地址：" + api);

            if (string.IsNullOrEmpty(svc))
            {
                HttpResult rg = Http.Request("POST", api + "getServices", "queryString=" + Esc2(qs), "application/x-www-form-urlencoded; charset=UTF-8");
                if (rg.Error != null && rg.Error.Length > 0) Logger.Warn("门户 getServices 失败：" + rg.Error);
                else
                {
                    string nb = rg.Body == null ? "" : rg.Body.Replace("\\\"", "\"");
                    svc = InputValue(nb, "net_access_type");
                    if (string.IsNullOrEmpty(svc))
                    {
                        Match mv = Regex.Match(nb, "net_access_type[^>]*value=['\"]([^'\"]+)['\"]", RegexOptions.IgnoreCase);
                        if (mv.Success) svc = mv.Groups[1].Value;
                    }
                    if (string.IsNullOrEmpty(svc))
                    {
                        Match md = Regex.Match(nb, "<div id=\"selectDisname\"[^>]*>([^<]+)</div>", RegexOptions.IgnoreCase);
                        if (md.Success) svc = md.Groups[1].Value.Trim();
                    }
                    Logger.Diag("门户 getServices：服务=" + (svc.Length == 0 ? "(未取到)" : svc) + "，响应 " + Clip(Mask(rg.Body), 160));
                }
            }
            string svcWant = cfg.GetS("service", "").Trim();
            string svcLearned = cfg.GetS("service_learned", "").Trim();
            List<string> cands = new List<string>();
            CollectServices(svc, html, qs, api, cands);
            AddCand(cands, svcWant);
            AddCand(cands, svcLearned);
            AddCand(cands, "学校互联网服务");
            AddCand(cands, "移动互联网服务");
            AddCand(cands, "电信互联网服务");
            AddCand(cands, "联通互联网服务");
            if (cands.Count == 0) cands.Add("学校互联网服务");
            Logger.Diag("门户服务候选=" + string.Join("|", cands.ToArray()));
            string lastErr = "";
            List<string> svcErrs = new List<string>();
            for (int ci = 0; ci < cands.Count; ci++)
            {
                string svcX = cands[ci];
                if (TryLoginService(svcX, user, enc, qs, api, ref lastErr))
                {
                    if (!string.Equals(svcLearned, svcX, StringComparison.Ordinal))
                    {
                        cfg.Set("service_learned", svcX);
                        cfg.Save();
                        Logger.Info("已记住本次登录成功的服务商：" + svcX + "（下次优先尝试）");
                    }
                    return true;
                }
                if (lastErr.Length > 0 && !svcErrs.Contains(lastErr)) svcErrs.Add(lastErr);
                if (FatalPortalMsg(lastErr)) fatalOut = true;
                ProbeResult pq0 = Probe();
                if (pq0.State == NetState.Online) return true;
            }
            err = "已尝试 " + cands.Count + " 个服务名：" + string.Join("；", svcErrs.ToArray());
            if (fatalOut) err = err + "。这是账号侧的问题（套餐时长用完、未绑定运营商或密码错误等），自动重试解决不了：请先缴费/续期，或在校园网自助服务里绑定运营商，再点「立即检测」";
            return false;
        }

        static bool PlaceholderSvc(string s)
        {
            if (string.IsNullOrEmpty(s)) return true;
            string t = s.Trim();
            if (t.Length < 2) return true;
            if (t.IndexOf("选择服务") >= 0) return true;
            if (t.IndexOf("请选择") >= 0) return true;
            if (t.IndexOf("##") >= 0) return true;
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (c >= '\u0080' && c <= '\u00ff') return true;
            }
            return false;
        }

        void CollectServices(string svc, string html, string qs, string api, List<string> cands)
        {
            AddCand(cands, svc);
            CollectFrom(cands, html);
            if (cands.Count == 0)
            {
                HttpResult rg = Http.Request("POST", api + "getServices", "queryString=" + Esc2(qs), "application/x-www-form-urlencoded; charset=UTF-8");
                if (rg.Error != null && rg.Error.Length > 0) Logger.Warn("门户 getServices 失败：" + rg.Error);
                else
                {
                    string nb = rg.Body == null ? "" : rg.Body.Replace("\\\"", "\"");
                    Logger.Diag("门户 getServices 服务候选解析，响应 " + Clip(Mask(nb), 200));
                    CollectFrom(cands, nb);
                    Match md = Regex.Match(nb, "selectDisname[^>]*>([^<]+)</div>", RegexOptions.IgnoreCase);
                    if (md.Success) AddCand(cands, md.Groups[1].Value);
                }
            }
            if (!cands.Contains("学校互联网服务")) cands.Add("学校互联网服务");
            if (!cands.Contains("移动互联网服务")) cands.Add("移动互联网服务");
        }

        static void CollectFrom(List<string> cands, string txt)
        {
            if (string.IsNullOrEmpty(txt)) return;
            string tag = "selectService(";
            int p0 = 0;
            while (p0 < txt.Length)
            {
                int k = txt.IndexOf(tag, p0, StringComparison.OrdinalIgnoreCase);
                if (k < 0) return;
                int q1 = txt.IndexOf('\'', k + tag.Length);
                if (q1 < 0) return;
                int q2 = txt.IndexOf('\'', q1 + 1);
                if (q2 < 0) return;
                AddCand(cands, txt.Substring(q1 + 1, q2 - q1 - 1));
                p0 = q2 + 1;
            }
        }

        static void AddCand(List<string> cands, string s)
        {
            if (s == null) return;
            string t = s.Trim();
            if (PlaceholderSvc(t)) return;
            if (!cands.Contains(t)) cands.Add(t);
        }

        bool TryLoginService(string svc, string user, string enc, string qs, string api, ref string err)
        {
            string body = "userId=" + Esc2(user)
                + "&flag=" + Esc2("casauthofservicecheck")
                + "&service=" + Esc2(svc)

                + "&queryString=" + Esc2(qs)
                + "&operatorPwd=&operatorUserId="
                + "&passwordEncrypt=" + Esc2(enc)
                + "&rememberService=" + Esc2("false");

            string url = api + "loginOfCas";
            Logger.Diag("门户授权提交：service=" + svc + "，passwordEncrypt=" + enc + "，queryString " + qs.Length + " 字符，提交 " + url);

            HttpResult r = Http.Request("POST", url, body, "application/x-www-form-urlencoded; charset=UTF-8");
            if (r.Error != null && r.Error.Length > 0) { err = "门户接口请求失败：" + r.Error; return false; }
            Logger.Diag("门户接口响应 HTTP " + r.Status + "：" + Clip(Mask(r.Body), 300));
            if (!string.IsNullOrEmpty(r.Body) &&
                r.Body.IndexOf("\"result\":\"success\"", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Match mu = Regex.Match(r.Body, "\"userIndex\"\\s*:\\s*\"([^\"]+)\"");
                if (mu.Success)
                {
                    HttpResult rsu = Http.Request("GET", api.Replace("InterFace.do?method=", "success.jsp") + "?userIndex=" + mu.Groups[1].Value + "&keepaliveInterval=0", null, null);
                    Logger.Diag("门户成功页 " + rsu.Status + "：" + Clip(Mask(rsu.Body), 120));
                }
                return true;
            }
            string pj = JsonStr(r.Body, "message");
            err = "服务 " + svc + " 未通过：" + (pj.Length > 0 ? pj : Clip(Mask(r.Body), 160));
            return false;
        }

        // 从 JSON 文本里取字符串字段（门户接口返回的 message 等）
        static string JsonStr(string json, string key)
        {
            if (string.IsNullOrEmpty(json)) return "";
            Match m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return "";
            return m.Groups[1].Value.Trim();
        }

        // 门户返回的“账号侧问题”：重试无意义，需要用户先去缴费/绑定运营商/改密码
        static bool FatalPortalMsg(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return false;
            if (msg.IndexOf("剩余时长") >= 0) return true;
            if (msg.IndexOf("运营商") >= 0 && (msg.IndexOf("绑定") >= 0 || msg.IndexOf("未开通") >= 0)) return true;
            if (msg.IndexOf("密码错误") >= 0 || msg.IndexOf("账号或密码") >= 0) return true;
            if (msg.IndexOf("停机") >= 0 || msg.IndexOf("欠费") >= 0 || msg.IndexOf("余额不足") >= 0) return true;
            return false;
        }

        static string JsVar(string html, string name)
        {
            if (string.IsNullOrEmpty(html)) return "";
            Match m = Regex.Match(html, name + "\\s*[:=]\\s*['\"]([^'\"]*)['\"]", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : "";
        }

        static string IdList(string html)
        {
            if (string.IsNullOrEmpty(html)) return "(空)";
            StringBuilder sb = new StringBuilder();
            MatchCollection ms = Regex.Matches(html, "id\\s*=\\s*[\"']([^\"']{1,40})[\"']", RegexOptions.IgnoreCase);
            int n = 0;
            foreach (Match m in ms)
            {
                string v = m.Groups[1].Value;
                if (sb.ToString().Contains(v)) continue;
                if (n++ > 0) sb.Append(',');
                sb.Append(v);
                if (n >= 40) break;
            }
            return sb.Length == 0 ? "(无)" : sb.ToString();
        }

        static string StripTags(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            string s = Regex.Replace(html, "<script[\\s\\S]*?</script>", " ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, "<[^>]+>", " ");
            s = Regex.Replace(s, "\\s+", " ");
            return s.Trim();
        }

        static string Mask(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = Regex.Replace(s, "(?i)(ticket=)[^&\"'\\s>]+", "$1***");
            s = Regex.Replace(s, "(?i)\\b(ST|TGT|CASTGC)-[A-Za-z0-9._-]+", "$1-***");
            return Regex.Replace(s, "\\d{6,}", "***");
        }

        static string RedirectOf(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            Match m = Regex.Match(html, "(?:location\\.(?:replace|href)\\s*=\\s*|window\\.open\\s*\\(\\s*)['\"]?([^'\"\\s>,)]+)", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[2].Value;
            Match m2 = Regex.Match(html, "http-equiv=['\"]?refresh['\"]?[^>]*content=['\"]?[^;]*;\\s*url=([^'\"\\s>]+)", RegexOptions.IgnoreCase);
            if (m2.Success) return m2.Groups[1].Value;
            return "";
        }

        public static string ElementText(string html, string id)
        {
            if (string.IsNullOrEmpty(html)) return null;
            Match m = Regex.Match(html, "<[a-zA-Z]+[^>]*id=\"" + Regex.Escape(id) + "\"[^>]*>(.*?)</",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return m.Groups[1].Value.Trim();
        }

        public static string InputValue(string html, string id)
        {
            if (string.IsNullOrEmpty(html)) return "";
            Match m = Regex.Match(html, "<input[^>]*id=\"" + Regex.Escape(id) + "\"[^>]*>",
                RegexOptions.IgnoreCase);
            if (!m.Success) return "";
            Match v = Regex.Match(m.Value, "value\\s*=\\s*(\"([^\"]*)\"|'([^']*)'|([^\\s>]+))", RegexOptions.IgnoreCase);
            if (!v.Success) return "";
            if (v.Groups[2].Success) return v.Groups[2].Value;
            if (v.Groups[3].Success) return v.Groups[3].Value;
            if (v.Groups[4].Success) return v.Groups[4].Value;
            return "";
        }
    }
}
