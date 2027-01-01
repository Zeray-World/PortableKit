using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PortableKit.Launcher
{
    /// <summary>
    /// 便携配置。由打包器生成，启动器读取。
    /// 采用简单的 INI 风格，方便用户手工修改，也方便打包器写出。
    /// </summary>
    public class LauncherConfig
    {
        public string AppName = "";
        public string AppExe = "";                     // 相对便携根
        public string WorkingDir = "";                 // 相对便携根，空=exe 所在目录
        public string Args = "";

        public bool RedirectProfile = true;            // 重定向用户目录到 Data
        public bool RedirectTemp = true;
        public bool UseRegistryJournal = true;         // 注册表事务回滚

        /// <summary>需要预写入的注册表项。格式：HKCU|Software\X|ValueName|REG_SZ|data</summary>
        public List<RegOp> RegistryOps = new List<RegOp>();

        /// <summary>需要预先拷贝的文件（相对便携根）。格式：src|dst</summary>
        public List<string> PreCopyFiles = new List<string>();

        public string IconFile = "";
        public bool ShowConsole = false;
        public int ExitTimeoutMs = 15000;

        public class RegOp
        {
            public string Hive;      // HKCU / HKLM
            public string SubKey;
            public string Name;
            public string Kind;      // REG_SZ / REG_DWORD / REG_BINARY / REG_EXPAND_SZ
            public string Data;
        }

        // ════════════════ 读写 ════════════════

        public static LauncherConfig Load(string path)
        {
            var cfg = new LauncherConfig();
            if (!File.Exists(path)) return cfg;

            string section = "";
            foreach (var raw in ReadIniLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;

                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                // 说明文档示例中 Exe/Workdir 行尾允许带 "; 注释"，读取时剥离（Args/Op 不剥，分号可能是合法内容）
                string kl = key.ToLowerInvariant();
                if (kl == "exe" || kl == "workdir" || kl == "icon")
                {
                    int semi = val.IndexOf(';');
                    if (semi >= 0) val = val.Substring(0, semi).Trim();
                }
                val = Unquote(val);

                if (section == "app")
                {
                    switch (key.ToLowerInvariant())
                    {
                        case "name": cfg.AppName = val; break;
                        case "exe": cfg.AppExe = val; break;
                        case "workdir": cfg.WorkingDir = val; break;
                        case "args": cfg.Args = val; break;
                        case "icon": cfg.IconFile = val; break;
                        case "showconsole": cfg.ShowConsole = ParseBool(val, false); break;
                        case "exittimeoutms": { int ms; if (int.TryParse(val, out ms) && ms >= 0) cfg.ExitTimeoutMs = ms; break; }
                    }
                }
                else if (section == "portable")
                {
                    switch (key.ToLowerInvariant())
                    {
                        case "redirectprofile": cfg.RedirectProfile = ParseBool(val, true); break;
                        case "redirecttemp": cfg.RedirectTemp = ParseBool(val, true); break;
                        case "regjournal": cfg.UseRegistryJournal = ParseBool(val, true); break;
                    }
                }
                else if (section == "registry")
                {
                    var op = ParseRegLine(val);
                    if (op != null) cfg.RegistryOps.Add(op);
                }
                else if (section == "files")
                {
                    if (key.Equals("copy", StringComparison.OrdinalIgnoreCase))
                        cfg.PreCopyFiles.Add(val);
                }
            }
            return cfg;
        }

        public void Save(string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine("; PortableKit 便携启动配置");
            sb.AppendLine("; 可手工修改，改完直接运行同名 exe 生效");
            sb.AppendLine();
            sb.AppendLine("[App]");
            sb.AppendLine("Name=" + AppName);
            sb.AppendLine("Exe=" + AppExe);
            if (!string.IsNullOrEmpty(WorkingDir)) sb.AppendLine("Workdir=" + WorkingDir);
            if (!string.IsNullOrEmpty(Args)) sb.AppendLine("Args=" + Args);
            if (!string.IsNullOrEmpty(IconFile)) sb.AppendLine("Icon=" + IconFile);
            sb.AppendLine("ShowConsole=" + (ShowConsole ? "1" : "0"));
            if (ExitTimeoutMs != 15000) sb.AppendLine("ExitTimeoutMs=" + ExitTimeoutMs);
            sb.AppendLine();
            sb.AppendLine("[Portable]");
            sb.AppendLine("RedirectProfile=" + (RedirectProfile ? "1" : "0"));
            sb.AppendLine("RedirectTemp=" + (RedirectTemp ? "1" : "0"));
            sb.AppendLine("RegJournal=" + (UseRegistryJournal ? "1" : "0"));
            sb.AppendLine();
            if (RegistryOps.Count > 0)
            {
                sb.AppendLine("[Registry]");
                foreach (var op in RegistryOps)
                    sb.AppendLine("Op=" + op.Hive + "|" + op.SubKey + "|" + op.Name + "|" + op.Kind + "|" + op.Data);
                sb.AppendLine();
            }
            if (PreCopyFiles.Count > 0)
            {
                sb.AppendLine("[Files]");
                foreach (var f in PreCopyFiles) sb.AppendLine("Copy=" + f);
                sb.AppendLine();
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        static RegOp ParseRegLine(string val)
        {
            var parts = val.Split('|');
            if (parts.Length < 5) return null;
            return new RegOp
            {
                Hive = parts[0].Trim(),
                SubKey = parts[1].Trim(),
                Name = parts[2].Trim(),
                Kind = parts[3].Trim(),
                Data = string.Join("|", parts, 4, parts.Length - 4)
            };
        }

        /// <summary>
        /// 读取 INI 文本：优先按 BOM 判断 UTF-16，否则先试严格 UTF-8；
        /// 用户用中文系统记事本另存为 ANSI（GBK）时退回系统默认编码，避免中文路径变乱码。
        /// </summary>
        static string[] ReadIniLines(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);

            try
            {
                string strict = new UTF8Encoding(false, true).GetString(bytes);
                return strict.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.Default.GetString(bytes).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            }
        }

        static string Unquote(string s)
        {
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"') return s.Substring(1, s.Length - 2);
            return s;
        }

        static bool ParseBool(string s, bool def)
        {
            if (string.IsNullOrEmpty(s)) return def;
            s = s.Trim();
            int semi = s.IndexOf(';');
            if (semi >= 0) s = s.Substring(0, semi).Trim();
            return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                   s.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                   s.Equals("是", StringComparison.OrdinalIgnoreCase);
        }
    }
}
