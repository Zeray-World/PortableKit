using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using PortableKit.Common;
using Microsoft.Win32;

namespace PortableKit.Launcher
{
    /// <summary>
    /// 便携启动器主体。
    ///
    /// 职责：
    ///   1. 重定向用户目录环境变量到 Data\（可继承，实测有效）
    ///   2. 预写入必要注册表项，并开启事务以便退出回滚
    ///   3. 以正确工作目录 + 参数拉起真实主程序
    ///   4. 等待进程树结束，回滚注册表，清理临时目录
    /// </summary>
    public class Launcher
    {
        public class Options
        {
            public string RootDir;
            public bool DryRun;
            public bool Verbose = true;
        }

        readonly List<IntPtr> _staticRegOpens = new List<IntPtr>();
        RegJournal _journal;
        string _sessionFile;
        bool _sessionRegistered;
        bool _cleanupDone;
        string _realHivePath;
        IntPtr _realHive;

        public int Run(Options opt)
        {
            string root = Path.GetFullPath(opt.RootDir);
            string cfgPath = Path.Combine(root, "portable.ini");

            if (!File.Exists(cfgPath))
            {
                Log("找不到配置 portable.ini：" + cfgPath, true);
                return 2;
            }

            var cfg = LauncherConfig.Load(cfgPath);
            if (string.IsNullOrEmpty(cfg.AppExe))
            {
                Log("配置缺少 [App] Exe 项。", true);
                return 3;
            }

            string appPath = Path.Combine(root, cfg.AppExe);
            if (!File.Exists(appPath))
            {
                Log("主程序不存在：" + appPath, true);
                return 4;
            }

            string dataDir = Path.Combine(root, "Data");
            EnsureDirs(dataDir);

            Log("便携根：" + root);
            Log("主程序：" + appPath);

            Console.CancelKeyPress += (s, e) => { Cleanup(); };
            AppDomain.CurrentDomain.ProcessExit += (s, e) => { Cleanup(); };

            // ── 1. 准备注册表事务
            _journal = new RegJournal();
            _journal.StateFile = Path.Combine(dataDir, ".regjournal");
            _sessionFile = _journal.StateFile + ".session";

            bool useJournal = cfg.UseRegistryJournal && cfg.RegistryOps.Count > 0;

            if (useJournal && !opt.DryRun)
            {
                // 双开协调：同一便携目录共享首个实例建立的原始快照，后续实例不再把临时值 P 当原值备份
                string mutexName = JournalMutexName(_journal.StateFile);
                var mutex = new System.Threading.Mutex(false, mutexName);
                bool locked = false;
                try
                {
                    try { locked = mutex.WaitOne(TimeSpan.FromSeconds(10)); } catch { }
                    if (_journal.LoadPersisted())
                    {
                        Log("复用同目录现有注册表事务快照（双开协调），不重复覆盖。", false);
                    }
                    else
                    {
                        Log("准备注册表项 " + cfg.RegistryOps.Count + " 条…");
                        foreach (var op in cfg.RegistryOps)
                        {
                            string expanded = ExpandVars(op.Data, root);
                            object val = ConvertValue(op.Kind, expanded);
                            var kind = MapKind(op.Kind);
                            bool ok = _journal.SafeSetValue(op.Hive, op.SubKey, op.Name, val, kind);
                            if (!ok) Log("  写入失败：" + op.SubKey + "\\" + op.Name, false);
                        }
                    }
                    // 登记当前实例 PID 到共享会话列表，只有最后一个活跃实例退出才回滚临时配置
                    var pids = ReadAliveSessionPids(_sessionFile);
                    int selfPid = Process.GetCurrentProcess().Id;
                    if (!pids.Contains(selfPid)) pids.Add(selfPid);
                    WriteSessionPids(_sessionFile, pids);
                    _sessionRegistered = true;
                }
                finally
                {
                    if (locked) { try { mutex.ReleaseMutex(); } catch { } }
                    try { mutex.Close(); } catch { }
                }
            }

            // ── 2. 环境变量重定向
            var savedEnv = new Dictionary<string, string>();
            if (cfg.RedirectProfile || cfg.RedirectTemp)
            {
                SetEnv(savedEnv, "PORTABLE_ROOT", root);
                SetEnv(savedEnv, "PORTABLE_DATA", dataDir);

                if (cfg.RedirectProfile)
                {
                    string prof = Path.Combine(dataDir, "profile");
                    EnsureDirs(prof);
                    SetEnv(savedEnv, "APPDATA", Path.Combine(prof, "Roaming"));
                    SetEnv(savedEnv, "LOCALAPPDATA", Path.Combine(prof, "Local"));
                    SetEnv(savedEnv, "USERPROFILE", prof);
                    SetEnv(savedEnv, "HOMEPATH", prof.Substring(Math.Min(2, prof.Length)));
                    EnsureDirs(Path.Combine(prof, "Roaming"));
                    EnsureDirs(Path.Combine(prof, "Local"));
                }
                if (cfg.RedirectTemp)
                {
                    string tmp = Path.Combine(dataDir, "temp");
                    EnsureDirs(tmp);
                    SetEnv(savedEnv, "TEMP", tmp);
                    SetEnv(savedEnv, "TMP", tmp);
                }
            }

            // ── 3. 预拷贝文件（演练模式只校验，不覆盖用户文件）
            if (!opt.DryRun)
            {
                foreach (var spec in cfg.PreCopyFiles)
                {
                    var parts = spec.Split('|');
                    if (parts.Length < 2) continue;
                    try
                    {
                        string src = Path.Combine(root, parts[0].Trim());
                        string dst = Path.Combine(root, parts[1].Trim());
                        if (File.Exists(src))
                        {
                            EnsureDirs(Path.GetDirectoryName(dst));
                            File.Copy(src, dst, true);
                            Log("已恢复文件：" + parts[1].Trim());
                        }
                    }
                    catch (Exception ex) { Log("恢复文件失败：" + ex.Message, false); }
                }
            }

            // ── 4. 拉起主程序
            string workDir = string.IsNullOrEmpty(cfg.WorkingDir)
                ? Path.GetDirectoryName(appPath)
                : Path.Combine(root, cfg.WorkingDir);

            var psi = new ProcessStartInfo(appPath)
            {
                WorkingDirectory = workDir,
                UseShellExecute = false,
                Arguments = ExpandVars(cfg.Args ?? "", root)
            };
            // 把重定向后的环境块传给子进程。
            // 注意：EnvironmentVariables 里出现 null 值会让 Process.Start 直接抛异常，
            // 所以这里只传递"确实有值"的项，避免启动静默失败。
            foreach (var kv in savedEnv)
            {
                string v = null;
                try { v = Environment.GetEnvironmentVariable(kv.Key); }
                catch { }
                if (string.IsNullOrEmpty(v)) continue;
                try { psi.EnvironmentVariables[kv.Key] = v; }
                catch { }
            }

            Log("启动中…");
            if (opt.DryRun)
            {
                Log("[演练模式] 不实际启动。配置解析正常，注册表项已记录 " + _journal.OpCount + " 条。", false);
                Cleanup();
                return 0;
            }

            int exitCode = 0;
            try
            {
                using (var p = Process.Start(psi))
                {
                    if (p == null)
                    {
                        Log("启动失败：系统未能创建进程（返回值 null）。", true);
                        Cleanup();
                        return 5;
                    }
                    p.WaitForExit();
                    exitCode = p.ExitCode;
                    // 等残余子进程（很多程序主进程秒退，真正的窗口在子进程里）
                    WaitForChildren(Path.GetDirectoryName(appPath), cfg.ExitTimeoutMs);
                }
            }
            catch (Exception ex)
            {
                // 不能静默吞掉：把真实的 Win32 原因写给用户
                Log("启动异常：" + ex.GetType().Name + " - " + ex.Message, true);
                Log("  目标：" + appPath, true);
                Log("  工作目录：" + workDir, true);
                if (!Directory.Exists(workDir)) Log("  工作目录不存在！", true);
                if (!File.Exists(appPath)) Log("  主程序文件不存在！", true);
                WriteFailureReport(root, appPath, workDir, ex);
                exitCode = 5;
            }
            finally
            {
                Cleanup();
            }

            Log("已退出，退出码 " + exitCode + "。");
            return exitCode;
        }

        /// <summary>
        /// 启动失败时留一份可读报告，免得用户只看到一闪而过的窗口。
        /// </summary>
        static void WriteFailureReport(string root, string appPath, string workDir, Exception ex)
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine("PortableKit 启动失败报告");
                sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("便携根：" + root);
                sb.AppendLine("目标程序：" + appPath + "（存在：" + File.Exists(appPath) + "）");
                sb.AppendLine("工作目录：" + workDir + "（存在：" + Directory.Exists(workDir) + "）");
                sb.AppendLine();
                sb.AppendLine("异常类型：" + ex.GetType().FullName);
                sb.AppendLine("异常信息：" + ex.Message);
                sb.AppendLine();
                sb.AppendLine("调用栈：");
                sb.AppendLine(ex.StackTrace);
                sb.AppendLine();
                sb.AppendLine("常见原因：");
                sb.AppendLine("1. portable.ini 里的 Exe 路径写错（注意不要带 App\\ 前缀重复）");
                sb.AppendLine("2. 程序需要 Visual C++ 运行库等外部依赖");
                sb.AppendLine("3. 程序是 64 位而当前系统是 32 位");
                sb.AppendLine("4. 目标文件被杀软拦截或已损坏");

                string p = Path.Combine(root, "启动失败.txt");
                File.WriteAllText(p, sb.ToString(), new System.Text.UTF8Encoding(true));
            }
            catch { }
        }

        /// <summary>
        /// 回滚注册表并清理。可重入：只有共享会话中最后一个活跃实例退出时才执行回滚，
        /// 避免双开时先关闭的实例提前撤销另一运行实例仍需要的临时配置。
        /// </summary>
        void Cleanup()
        {
            if (_cleanupDone) return;
            _cleanupDone = true;
            if (_journal != null && _sessionRegistered)
            {
                string mutexName = JournalMutexName(_journal.StateFile);
                var mutex = new System.Threading.Mutex(false, mutexName);
                bool locked = false;
                try
                {
                    try { locked = mutex.WaitOne(TimeSpan.FromSeconds(10)); } catch { }
                    var pids = ReadAliveSessionPids(_sessionFile);
                    int selfPid = Process.GetCurrentProcess().Id;
                    pids.RemoveAll(delegate (int pid) { return pid == selfPid; });
                    if (pids.Count > 0)
                    {
                        WriteSessionPids(_sessionFile, pids);
                        Log("仍有 " + pids.Count + " 个实例在运行，保留临时注册表配置至最后退出。", false);
                    }
                    else
                    {
                        int n = _journal.Rollback();
                        if (n > 0) Log("已回滚注册表项 " + n + " 条。");
                        try { if (File.Exists(_sessionFile)) File.Delete(_sessionFile); } catch { }
                    }
                }
                finally
                {
                    if (locked) { try { mutex.ReleaseMutex(); } catch { } }
                    try { mutex.Close(); } catch { }
                }
            }
            if (_realHive != IntPtr.Zero)
            {
                Native.RegCloseKey(_realHive);
                _realHive = IntPtr.Zero;
            }
        }

        static List<int> ReadAliveSessionPids(string path)
        {
            var result = new List<int>();
            try
            {
                if (!File.Exists(path)) return result;
                foreach (var line in File.ReadAllLines(path))
                {
                    int pid;
                    if (!int.TryParse(line.Trim(), out pid) || pid <= 0) continue;
                    try
                    {
                        using (var p = Process.GetProcessById(pid))
                        {
                            if (!p.HasExited && !result.Contains(pid)) result.Add(pid);
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return result;
        }

        static void WriteSessionPids(string path, List<int> pids)
        {
            try
            {
                var lines = new string[pids.Count];
                for (int i = 0; i < pids.Count; i++) lines[i] = pids[i].ToString();
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>
        /// 等待程序目录下仍在运行的子进程结束（主进程退出后再查 parentPid 永远查不到，因为主进程已退出）。
        /// 按映像路径是否位于主程序目录下来识别，最长等 timeoutMs，避免注册表在窗口还活着时被回滚。
        /// </summary>
        void WaitForChildren(string appDir, int timeoutMs)
        {
            if (string.IsNullOrEmpty(appDir) || timeoutMs <= 0) return;
            string prefix = appDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            // 先给主进程刚派生的子进程一个短暂落盘/启动窗口
            System.Threading.Thread.Sleep(Math.Min(500, timeoutMs));

            while (DateTime.UtcNow < deadline)
            {
                bool alive = false;
                foreach (var p in Process.GetProcesses())
                {
                    try
                    {
                        if (p.Id == Process.GetCurrentProcess().Id) continue;
                        string img = Native.GetProcessImagePath(p.Id);
                        if (!string.IsNullOrEmpty(img) &&
                            img.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            alive = true;
                            break;
                        }
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
                if (!alive) break;
                System.Threading.Thread.Sleep(300);
            }
        }

        static string JournalMutexName(string stateFile)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
            {
                byte[] h = md5.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(stateFile).ToUpperInvariant()));
                var sb = new StringBuilder("Local\\PortableKit.RegJournal.");
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        static void EnsureDirs(string d)
        {
            try { if (!string.IsNullOrEmpty(d) && !Directory.Exists(d)) Directory.CreateDirectory(d); }
            catch { }
        }

        static void SetEnv(Dictionary<string, string> saved, string key, string val)
        {
            if (!saved.ContainsKey(key)) saved[key] = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, val);
        }

        public static string ExpandVars(string s, string root)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            return s.Replace("{ROOT}", root)
                    .Replace("{DATA}", Path.Combine(root, "Data"))
                    .Replace("{APP}", Path.Combine(root, "App"));
        }

        static object ConvertValue(string kind, string data)
        {
            data = data ?? "";
            string t = data.Trim();
            switch ((kind ?? "").ToUpperInvariant())
            {
                case "REG_DWORD":
                {
                    uint u;
                    if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    {
                        if (uint.TryParse(t.Substring(2), System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture, out u))
                            return unchecked((int)u);
                        return 0;
                    }
                    long lv;
                    if (long.TryParse(t, out lv)) return unchecked((int)lv);
                    return 0;
                }
                case "REG_QWORD":
                {
                    ulong ul;
                    if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ulong.TryParse(t.Substring(2), System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture, out ul))
                            return unchecked((long)ul);
                        return 0L;
                    }
                    long l;
                    if (long.TryParse(t, out l)) return l;
                    if (ulong.TryParse(t, out ul)) return unchecked((long)ul);
                    return 0L;
                }
                case "REG_BINARY":
                    try
                    {
                        var clean = data.Replace(",", "").Replace(" ", "");
                        var bytes = new byte[clean.Length / 2];
                        for (int i = 0; i < bytes.Length; i++)
                            bytes[i] = Convert.ToByte(clean.Substring(i * 2, 2), 16);
                        return bytes;
                    }
                    catch { return new byte[0]; }
                case "REG_MULTI_SZ":
                    return data.Split(new[] { "\\0" }, StringSplitOptions.RemoveEmptyEntries);
                default:
                    return data;
            }
        }

        static RegistryValueKind MapKind(string kind)
        {
            switch ((kind ?? "").ToUpperInvariant())
            {
                case "REG_DWORD": return RegistryValueKind.DWord;
                case "REG_QWORD": return RegistryValueKind.QWord;
                case "REG_BINARY": return RegistryValueKind.Binary;
                case "REG_EXPAND_SZ": return RegistryValueKind.ExpandString;
                case "REG_MULTI_SZ": return RegistryValueKind.MultiString;
                default: return RegistryValueKind.String;
            }
        }

        public bool Verbose = true;
        void Log(string msg, bool isError = false)
        {
            if (!Verbose && !isError) return;
            var old = Console.ForegroundColor;
            Console.ForegroundColor = isError ? ConsoleColor.Red : ConsoleColor.Gray;
            Console.WriteLine((isError ? "[错误] " : "") + msg);
            Console.ForegroundColor = old;
        }
    }
}
