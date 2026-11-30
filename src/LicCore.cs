using System;
using System.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace YzuNetLogin
{
    // 机器指纹：注册表 MachineGuid + 系统盘卷序列号，不涉及个人信息
    static class MachineInfo
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        static extern bool GetVolumeInformation(string root, StringBuilder volName, int volNameSize,
            out uint serial, out uint maxComponent, out uint flags, StringBuilder fsName, int fsNameSize);

        public static string RawId()
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
                {
                    object v = (k == null) ? null : k.GetValue("MachineGuid");
                    if (v != null) sb.Append(v.ToString());
                }
            }
            catch { }
            try
            {
                string sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
                string root = (sys != null && sys.Length >= 2) ? sys.Substring(0, 3) : "C:\\";
                uint serial, mx, fl;
                if (GetVolumeInformation(root, null, 0, out serial, out mx, out fl, null, 0))
                    sb.Append("|" + serial.ToString("X8"));
            }
            catch { }
            if (sb.Length == 0)
            {
                try { sb.Append(Environment.MachineName); } catch { sb.Append("unknown"); }
            }
            return sb.ToString();
        }

        internal const string AL = "ABCDEFGHJKMNPQRSTUVWXYZ023456789";

        internal static string Base32(byte[] data)
        {
            StringBuilder sb = new StringBuilder();
            int bits = 0, val = 0;
            foreach (byte b in data)
            {
                val = (val << 8) | b; bits += 8;
                while (bits >= 5) { sb.Append(AL[(val >> (bits - 5)) & 31]); bits -= 5; }
            }
            if (bits > 0) sb.Append(AL[(val << (5 - bits)) & 31]);
            return sb.ToString();
        }

        internal static byte[] FromBase32(string s)
        {
            System.Collections.Generic.List<byte> bytes = new System.Collections.Generic.List<byte>();
            int bits = 0, val = 0;
            foreach (char ch in s)
            {
                int idx = AL.IndexOf(ch);
                if (idx < 0) continue;
                val = (val << 5) | idx; bits += 5;
                while (bits >= 8) { bytes.Add((byte)((val >> (bits - 8)) & 255)); bits -= 8; }
            }
            return bytes.ToArray();
        }

        internal static string Group(string s, int size, int groups)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (i > 0 && (i % size) == 0 && (i / size) < groups) sb.Append((char)45);
                sb.Append(s[i]);
            }
            return sb.ToString();
        }

        public static string ApplyCode()
        {
            byte[] h = new SHA256Managed().ComputeHash(Encoding.UTF8.GetBytes("YZU-APPLY|" + RawId()));
            byte[] part = new byte[10];
            Array.Copy(h, part, 10);
            return Group(Base32(part), 4, 4);
        }
    }

    // 授权校验：非对称签名（ECC P-256）。主程序只内置公钥、只做验证；
    // 私钥只存在于发码侧（LicPrivate.cs，仅编入 Keygen 与发码台账），反编译主程序无法伪造激活码。
    static class Lic
    {
        const string PublicKeyB64 = "RUNTMSAAAAAoJYKe0/FP9T7eaDdReY/6GH8B055m8vSHL+ujyTXELMUVbdAVio6zSIjFHbbycZhrgkYsIWvgohd/rxiIA/IG";

        public static string Normalize(string s)
        {
            if (s == null) return "";
            StringBuilder sb = new StringBuilder();
            string u = s.ToUpperInvariant();
            foreach (char ch in u)
            {
                if ((ch >= 48 && ch <= 57) || (ch >= 65 && ch <= 90)) sb.Append(ch);
            }
            return sb.ToString();
        }

        public static bool VerifyForApply(string apply, string code)
        {
            try
            {
                string a = Normalize(apply);
                string c = Normalize(code);
                if (a.Length == 0 || c.Length == 0) return false;
                byte[] sig = MachineInfo.FromBase32(c);
                if (sig.Length != 64) return false;
                using (CngKey key = CngKey.Import(Convert.FromBase64String(PublicKeyB64), CngKeyBlobFormat.EccPublicBlob))
                using (ECDsaCng dsa = new ECDsaCng(key))
                {
                    return dsa.VerifyData(Encoding.UTF8.GetBytes("YZU-LIC|" + a), sig, HashAlgorithmName.SHA256);
                }
            }
            catch { return false; }
        }

        public static bool ValidateForThisMachine(string code)
        {
            try { return VerifyForApply(MachineInfo.ApplyCode(), code); }
            catch { return false; }
        }
    }
}