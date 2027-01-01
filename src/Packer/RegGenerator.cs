using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using PortableKit.Launcher;

namespace PortableKit.Packer
{
    /// <summary>
    /// .reg 补丁生成器。
    ///
    /// 分流原则（这是本工具跟普通"绿色化工具"的核心区别）：
    ///   HKCU 项 → 交给启动器事务处理，不打 .reg（因为可回滚、不残留）
    ///   HKLM 项 → 必须落 .reg，需要管理员导入
    /// 同时一定要生成反向的"清理.reg"，否则就是在别人机器上留垃圾。
    /// </summary>
    public static class RegGenerator
    {
        public class Options
        {
            public string AppName = "App";
            public List<LauncherConfig.RegOp> Ops = new List<LauncherConfig.RegOp>();
            public string PortableRootVar = "{ROOT}";
        }

        /// <summary>把注册表项按 hive 分流：HKCU 进启动器事务（可回滚），其余（HKLM/HKCR 等）进 .reg。</summary>
        public static void Split(List<LauncherConfig.RegOp> ops,
                                 out List<LauncherConfig.RegOp> hkcu,
                                 out List<LauncherConfig.RegOp> hklm)
        {
            hkcu = new List<LauncherConfig.RegOp>();
            hklm = new List<LauncherConfig.RegOp>();
            foreach (var op in ops)
            {
                if (string.Equals(op.Hive, "HKCU", StringComparison.OrdinalIgnoreCase)) hkcu.Add(op);
                else hklm.Add(op);
            }
        }

        /// <summary>生成需要管理员导入的 .reg（只含 HKLM）。</summary>
        public static string BuildPatchReg(List<LauncherConfig.RegOp> ops, string header)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Windows Registry Editor Version 5.00");
            sb.AppendLine();
            sb.AppendLine("; " + header);
            sb.AppendLine("; 说明：仅包含必须写入系统级的项（HKLM）。");
            sb.AppendLine(";       用户级项已由启动器自动处理，不会污染注册表。");
            sb.AppendLine(";       导入前请确认便携目录路径，必要时手工改成实际路径。");
            sb.AppendLine();

            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in ops)
            {
                string root = string.Equals(op.Hive, "HKLM", StringComparison.OrdinalIgnoreCase)
                    ? "HKEY_LOCAL_MACHINE"
                    : string.Equals(op.Hive, "HKCR", StringComparison.OrdinalIgnoreCase)
                        ? "HKEY_CLASSES_ROOT"
                        : string.Equals(op.Hive, "HKU", StringComparison.OrdinalIgnoreCase)
                            ? "HKEY_USERS" : "HKEY_CURRENT_USER";
                string uniq = root + "\\" + op.SubKey + "|" + (op.Name ?? "");
                if (!emitted.Add(uniq)) continue;
                sb.AppendLine("[" + root + "\\" + op.SubKey + "]");
                if (string.IsNullOrEmpty(op.Name)) sb.AppendLine("@=" + FormatValue(op.Kind, op.Data));
                else sb.AppendLine("\"" + EscapeName(op.Name) + "\"=" + FormatValue(op.Kind, op.Data));
                sb.AppendLine();
            }
            return sb.ToString();
        }

        /// <summary>生成清理用的 .reg（删除这些项）。只清理经补丁写入的系统级项；
        /// HKCU 项由启动器退出回滚恢复原值，绝不能列进清理文件，否则会把用户原设置删掉。</summary>
        public static string BuildCleanupReg(List<LauncherConfig.RegOp> hklm, List<LauncherConfig.RegOp> hkcu, string header)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Windows Registry Editor Version 5.00");
            sb.AppendLine();
            sb.AppendLine("; " + header);
            sb.AppendLine("; 用途：卸载便携版后清除补丁残留。双击导入即可。");
            sb.AppendLine("; 注意：仅删除本次补丁写入的系统级值，用户级 HKCU 由启动器自动回滚，不在此清理。");
            sb.AppendLine();

            AppendDeletes(sb, hklm, null);
            return sb.ToString();
        }

        static void AppendDeletes(StringBuilder sb, List<LauncherConfig.RegOp> ops, string defaultRoot)
        {
            var byKey = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var rootByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var op in ops)
            {
                if (!byKey.ContainsKey(op.SubKey)) byKey[op.SubKey] = new List<string>();
                if (!byKey[op.SubKey].Contains(op.Name)) byKey[op.SubKey].Add(op.Name);
                rootByKey[op.SubKey] = defaultRoot ?? HiveRootName(op.Hive);
            }
            foreach (var kv in byKey)
            {
                sb.AppendLine("[" + rootByKey[kv.Key] + "\\" + kv.Key + "]");
                foreach (var n in kv.Value)
                {
                    if (string.IsNullOrEmpty(n)) sb.AppendLine("@=-");
                    else sb.AppendLine("\"" + EscapeName(n) + "\"=-");
                }
                sb.AppendLine();
            }
        }

        static string EscapeName(string n)
        {
            return (n ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        static string HiveRootName(string hive)
        {
            if (string.Equals(hive, "HKLM", StringComparison.OrdinalIgnoreCase)) return "HKEY_LOCAL_MACHINE";
            if (string.Equals(hive, "HKCR", StringComparison.OrdinalIgnoreCase)) return "HKEY_CLASSES_ROOT";
            if (string.Equals(hive, "HKU", StringComparison.OrdinalIgnoreCase)) return "HKEY_USERS";
            return "HKEY_CURRENT_USER";
        }

        static string FormatValue(string kind, string data)
        {
            string k = (kind ?? "REG_SZ").ToUpperInvariant();
            switch (k)
            {
                case "REG_DWORD":
                    uint u = 0;
                    string ds = (data ?? "0").Trim();
                    if (ds.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        uint.TryParse(ds.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out u);
                    else
                    {
                        long lv;
                        if (long.TryParse(ds, NumberStyles.Integer, CultureInfo.InvariantCulture, out lv))
                            u = unchecked((uint)lv);
                    }
                    return "dword:" + u.ToString("x8");
                case "REG_QWORD":
                    ulong ul;
                    string qs = (data ?? "0").Trim();
                    if (qs.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        ulong.TryParse(qs.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ul);
                    else
                    {
                        long lq;
                        ulong.TryParse(qs, out ul);
                        if (!ulong.TryParse(qs, NumberStyles.Integer, CultureInfo.InvariantCulture, out ul) &&
                            long.TryParse(qs, NumberStyles.Integer, CultureInfo.InvariantCulture, out lq))
                            ul = unchecked((ulong)lq);
                    }
                    return "hex(b):" + ToHexBytesString(BitConverter.GetBytes(ul));
                case "REG_BINARY":
                {
                    string clean = (data ?? "").Replace(" ", "").Replace(",", "").Replace("0x", "").Replace("0X", "");
                    var parts = new List<string>();
                    for (int i = 0; i + 1 < clean.Length; i += 2)
                        parts.Add(clean.Substring(i, 2));
                    return "hex:" + string.Join(",", parts.ToArray());
                }
                case "REG_EXPAND_SZ":
                    return "hex(2):" + ToHexUnicode(data ?? "");
                case "REG_MULTI_SZ":
                {
                    string[] items = (data ?? "").Split(new[] { "\\0", "\0" }, StringSplitOptions.RemoveEmptyEntries);
                    string joined = string.Join("\0", items) + "\0\0";
                    return "hex(7):" + ToHexBytesString(Encoding.Unicode.GetBytes(joined));
                }
                default:
                    return "\"" + (data ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            }
        }

        static string ToHexBytesString(byte[] bytes)
        {
            var parts = new string[bytes.Length];
            for (int i = 0; i < bytes.Length; i++) parts[i] = bytes[i].ToString("x2");
            return string.Join(",", parts);
        }

        static string ToHexUnicode(string s)
        {
            return ToHexBytesString(Encoding.Unicode.GetBytes(s + "\0"));
        }

        /// <summary>生成自动提权导入 bat（GBK 编码，避免中文路径乱码）。</summary>
        public static string BuildImportBat(string regFileName, string title)
        {
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 936 >nul 2>nul");
            sb.AppendLine("setlocal");
            sb.AppendLine("title " + title);
            sb.AppendLine("cd /d \"%~dp0\"");
            sb.AppendLine();
            sb.AppendLine("net session >nul 2>nul");
            sb.AppendLine("if %errorlevel% neq 0 (");
            sb.AppendLine("    echo 需要管理员权限，正在请求提权...");
            sb.AppendLine("    powershell -NoProfile -Command \"Start-Process -FilePath '%~f0' -Verb RunAs\"");
            sb.AppendLine("    exit /b");
            sb.AppendLine(")");
            sb.AppendLine();
            sb.AppendLine("echo 正在导入注册表补丁...");
            sb.AppendLine("reg import \"" + regFileName + "\"");
            sb.AppendLine("if %errorlevel% equ 0 (");
            sb.AppendLine("    echo 导入成功。");
            sb.AppendLine(") else (");
            sb.AppendLine("    echo 导入失败，请检查文件是否完整。");
            sb.AppendLine(")");
            sb.AppendLine("echo.");
            sb.AppendLine("pause");
            return sb.ToString();
        }
    }
}
