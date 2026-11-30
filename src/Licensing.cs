using System;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace YzuNetLogin
{
    // 授权状态与试用管理。离线授权：激活码与本机指纹绑定，靠算法重算比对，复制授权文件到别的电脑无效
    static class License
    {
        static string LicFile { get { return Path.Combine(AppPaths.Dir, "license.dat"); } }
        public static bool Activated
        {
            get
            {
                try
                {
                    if (!File.Exists(LicFile)) return false;
                    string code = File.ReadAllText(LicFile).Trim();
                    int bar = code.IndexOf('|');
                    if (bar >= 0) code = code.Substring(0, bar);
                    return Lic.ValidateForThisMachine(code);
                }
                catch { return false; }
            }
        }

        public static bool Expired()
        {
            return !Activated;   // 取消试用期：未激活即不可用，激活后永久有效
        }

        public static string StatusText()
        {
            if (Activated) return "已激活（本机，永久有效）";
            return "未激活，激活后才能使用";
        }

        public static bool Activate(string code, out string msg)
        {
            if (Lic.ValidateForThisMachine(code))
            {
                try
                {
                    Atomic.WriteAllText(LicFile, Lic.Normalize(code) + "|" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Encoding.UTF8);
                    msg = "激活成功，本机已授权。";
                    return true;
                }
                catch (Exception ex)
                {
                    msg = "激活失败，无法写入授权文件：" + ex.Message;
                    return false;
                }
            }
            msg = "这个激活码不对，或者不是这台电脑的（激活码只对申请码对应的那一台有效）。";
            return false;
        }

        public static bool AllowNow(bool warn)
        {
            if (!Expired()) return true;
            if (warn)
            {
                MessageBox.Show("本程序需要激活后才能使用。\r\n\r\n本机申请码：\r\n" + MachineInfo.ApplyCode() + "\r\n\r\n点主界面的“授权 / 激活”粘贴激活码。", "需要激活");
            }
            return false;
        }

        public static void ResumeIfActivated(Worker w)
        {
            if (!Expired()) { try { w.Resume(); } catch { } }
        }
    }

    // 一键导出诊断包（zip）：日志 + 自检报告 + 配置 + 环境信息；绝不包含 secret.dat
    static class DiagPack
    {
        public static string Export(AppConfig cfg)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string stage = Path.Combine(Path.GetTempPath(), "yzudiag-" + stamp);
            Directory.CreateDirectory(stage);
            try
            {
                try
                {
                    string rep = Diagnostics.Run(cfg);
                    if (rep != null && File.Exists(rep)) File.Copy(rep, Path.Combine(stage, "自检报告.txt"), true);
                }
                catch { }
                try
                {
                    if (Directory.Exists(AppPaths.LogDir))
                    {
                        Directory.CreateDirectory(Path.Combine(stage, "logs"));
                        string[] fs = Directory.GetFiles(AppPaths.LogDir, "*.log");
                        Array.Sort(fs);
                        int take = Math.Min(3, fs.Length);
                        for (int i = fs.Length - take; i < fs.Length; i++)
                            File.Copy(fs[i], Path.Combine(stage, "logs", Path.GetFileName(fs[i])), true);
                    }
                }
                catch { }
                try { if (File.Exists(AppPaths.ConfigFile)) File.Copy(AppPaths.ConfigFile, Path.Combine(stage, "配置.txt"), true); } catch { }
                try { File.WriteAllText(Path.Combine(stage, "环境信息.txt"), EnvInfo(), Encoding.UTF8); } catch { }

                string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(desk) || !Directory.Exists(desk)) desk = AppPaths.Dir;
                string zip = Path.Combine(desk, "YzuNetLogin诊断包-" + stamp + ".zip");
                ZipFile.CreateFromDirectory(stage, zip, CompressionLevel.Optimal, false);
                return zip;
            }
            finally
            {
                try { Directory.Delete(stage, true); } catch { }
            }
        }

        static string EnvInfo()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("扬大校园网自动认证 · 诊断环境信息");
            sb.AppendLine("生成时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("程序版本：" + typeof(License).Assembly.GetName().Version);
            sb.AppendLine("程序位置：" + (System.Reflection.Assembly.GetEntryAssembly() == null ? "?" : System.Reflection.Assembly.GetEntryAssembly().Location));
            sb.AppendLine("数据目录：" + AppPaths.Dir);
            sb.AppendLine("系统版本：" + Environment.OSVersion.VersionString + "（64 位进程：" + Environment.Is64BitProcess + "）");
            sb.AppendLine(".NET 版本：" + Environment.Version);
            sb.AppendLine("授权状态：" + License.StatusText());
            sb.AppendLine("本机申请码：" + MachineInfo.ApplyCode());
            sb.AppendLine("自动开机启动：" + (AutoStart.IsOn() ? "已开启" : "未开启"));
            sb.AppendLine();
            sb.AppendLine("说明：本诊断包不含密码。包含配置、最近三天的日志、自检报告和本页环境信息。");
            return sb.ToString();
        }
    }
}
