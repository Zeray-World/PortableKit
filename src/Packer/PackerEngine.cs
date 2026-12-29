using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using PortableKit.Analyzer;
using PortableKit.Common;
using PortableKit.Launcher;

namespace PortableKit.Packer
{
    /// <summary>打包参数。全部由 UI 传入，不读任何全局状态。</summary>
    public class PackOptions
    {
        public string InstallerPath;
        public string OutputRoot;            // 输出父目录
        public string AppName;               // 便携包名，空则自动推断

        public bool DoUnpack = true;
        public bool GenerateLauncher = true;
        public bool GenerateReg = true;
        public bool GenerateReadme = true;

        /// <summary>附加注册表项（用户在 UI 里填的，或解包后自动提取的）。</summary>
        public List<LauncherConfig.RegOp> ExtraRegOps = new List<LauncherConfig.RegOp>();

        /// <summary>强制指定主程序（相对 App 目录）。空则自动挑选。</summary>
        public string ForcedMainExe = "";

        /// <summary>是否把工具目录一起带走（便于在别的机器上重复使用）。</summary>
        public bool IncludeTools = false;
    }

    public class PackResult
    {
        public bool Success;
        public string OutputDir = "";
        public string Error = "";
        public AnalysisResult PreAnalysis;
        public AnalysisResult PostAnalysis;
        public Unpacker.Result Unpack;
        public List<string> GeneratedFiles = new List<string>();
        public List<string> Warnings = new List<string>();
        public string MainExe = "";
        public string Log = "";
    }

    /// <summary>
    /// 打包流水线：
    ///   分析 → 解包 → 二次分析 → 选主程序 → 生成启动器 → 生成 .reg → 生成说明 → 校验
    /// </summary>
    public class PackerEngine
    {
        readonly Action<string> _log;
        readonly string _toolDir;
        readonly string _launcherTemplate;

        public PackerEngine(string toolDir, string launcherTemplatePath, Action<string> log = null)
        {
            _toolDir = toolDir;
            _launcherTemplate = launcherTemplatePath;
            _log = log ?? (s => { });
        }

        public PackResult Run(PackOptions opt)
        {
            var res = new PackResult();
            var sb = new StringBuilder();
            int step = 0;
            Action<string> log = m => { sb.AppendLine(m); _log(m); };

            try
            {
                if (!File.Exists(opt.InstallerPath))
                    return Fail(res, "安装包不存在：" + opt.InstallerPath);

                string appName = string.IsNullOrWhiteSpace(opt.AppName)
                    ? SafeName(Path.GetFileNameWithoutExtension(opt.InstallerPath))
                    : SafeName(opt.AppName);
                if (string.IsNullOrEmpty(appName)) appName = "PortableApp";

                string outRoot = string.IsNullOrWhiteSpace(opt.OutputRoot)
                    ? Path.Combine(Path.GetDirectoryName(opt.InstallerPath), appName + "_便携版")
                    : Path.Combine(opt.OutputRoot, appName + "_便携版");

                if (Directory.Exists(outRoot))
                {
                    // 不静默覆盖用户数据
                    string bak = outRoot + "_旧_" + DateTime.Now.ToString("MMddHHmmss");
                    try { Directory.Move(outRoot, bak); log("已存在同名输出，旧目录移至：" + Path.GetFileName(bak)); }
                    catch (Exception ex) { return Fail(res, "无法处理已存在的输出目录：" + ex.Message); }
                }
                Directory.CreateDirectory(outRoot);
                res.OutputDir = outRoot;

                // ── 1. 打包前分析
                log("[1/" + (opt.DoUnpack ? 7 : 4) + "] 分析安装包结构…");
                var pre = Analyzer.Analyzer.Analyze(opt.InstallerPath, m => log("    " + m));
                res.PreAnalysis = pre;
                log("    类型：" + pre.InstallerType + "（置信度 " + pre.Confidence + "%）");
                log("    评分：" + pre.Score + "/100，" + pre.VerdictText);

                if (pre.HasBlocker)
                    log("    ⚠ 检测到结构性障碍，仍会继续生成，但成品大概率不可用。");

                // ── 2. 解包
                string appDir = Path.Combine(outRoot, "App");
                Directory.CreateDirectory(appDir);

                if (opt.DoUnpack)
                {
                    log("[2/7] 解包…");
                    var up = new Unpacker(_toolDir, m => log("    " + m));
                    var ur = up.Unpack(opt.InstallerPath, appDir, pre.InstallerType);
                    res.Unpack = ur;
                    if (!ur.Success)
                    {
                        log("    ✗ 自动解包失败，目录将留空，可手工放入程序文件后重新生成启动器。");
                        res.Warnings.Add("自动解包失败：" + pre.InstallerType + " 未能识别，请手工放置文件。");
                    }
                    else
                    {
                        log("    ✓ " + ur.Method + "，共 " + ur.FileCount + " 个文件，" +
                            FormatSize(ur.TotalBytes));
                    }

                    // 把 innoextract 抽出的注册表脚本一并转换
                    TryExtractRegFromInno(appDir, opt, log);
                }

                // ── 3. 解包后深度分析
                log("[3/7] 分析主程序结构…");
                var post = Analyzer.Analyzer.AnalyzeUnpacked(appDir, post_init(pre));
                res.PostAnalysis = post;
                log("    评分：" + post.Score + "/100，" + post.VerdictText);

                // ── 4. 选主程序
                log("[4/7] 选择主程序…");
                string mainExe = PickMainExe(appDir, opt.ForcedMainExe);
                res.MainExe = mainExe;
                if (string.IsNullOrEmpty(mainExe))
                {
                    log("    ✗ 未找到可执行文件。");
                    res.Warnings.Add("App 目录里没有 exe，无法生成可用启动器。");

                    // 解包产物全是 0 字节文件 → 典型下载器壳（内嵌空 zip 占位）
                    try
                    {
                        var allFiles = Directory.GetFiles(appDir, "*", SearchOption.AllDirectories);
                        if (allFiles.Length > 0)
                        {
                            bool allEmpty = true;
                            foreach (var f in allFiles)
                                if (new FileInfo(f).Length > 0) { allEmpty = false; break; }
                            if (allEmpty)
                            {
                                log("    ⚠ 解包产物全部为空文件——这是\"下载器壳\"安装包的典型特征。");
                                log("      程序本体不包含在包内，需联网由安装器下载，无法解包便携化。");
                                log("      正确做法：正常安装一次，再把安装目录（如 %LOCALAPPDATA% 下）拷入 App\\。");
                                res.Warnings.Add("疑似下载器壳：解包产物全为空文件，无程序本体可便携。");
                            }
                        }
                    }
                    catch { }
                }
                else
                {
                    log("    选定：" + mainExe);
                    // 壳安装包识别：解出来的全是辅助组件时，明说可疑，别让用户拿更新器当主程序
                    string picked = Path.GetFileName(mainExe).ToLowerInvariant();
                    bool onlyNoise = Directory.GetFiles(appDir, "*.exe", SearchOption.AllDirectories)
                        .All(f => {
                            string n = Path.GetFileName(f).ToLowerInvariant();
                            return n.Contains("update") || n.Contains("unins") || n.Contains("uninst")
                                || n.Contains("setup") || n.Contains("crashpad") || n.Contains("helper")
                                || n.Contains("googleupdate") || n.Contains("elevate") || n.Contains("regist");
                        });
                    if (onlyNoise && (picked.Contains("update") || picked.Contains("unins") || picked.Contains("setup")))
                    {
                        log("    ⚠ 包内只有更新器/卸载器类组件，没有主程序本体——");
                        log("      这很可能是\"下载器壳\"安装包（如浏览器在线安装器），先由更新器联网下载真正的程序。");
                        log("      便携化它没有意义，请改用完整离线安装包。");
                        res.Warnings.Add("疑似下载器壳安装包：包内无主程序本体，只有 updater/uninstall 等辅助组件。");
                    }
                }

                // ── 5. 生成启动器
                bool launcherOk = !opt.GenerateLauncher;
                if (opt.GenerateLauncher)
                {
                    log("[5/7] 生成启动器…");
                    launcherOk = WriteLauncher(outRoot, appName, mainExe, opt, log, res);
                }

                // ── 6. 生成 .reg
                if (opt.GenerateReg)
                {
                    log("[6/7] 处理注册表…");
                    WriteRegFiles(outRoot, appName, opt, log, res);
                }

                // ── 7. 说明文档
                if (opt.GenerateReadme)
                {
                    log("[7/7] 生成使用说明…");
                    WriteReadme(outRoot, appName, res, opt, log);
                }

                // 只要要求生成启动器，启动器复制成功就是打包成功的前提（避免缺入口 EXE 却报完成）
                res.Success = (!string.IsNullOrEmpty(mainExe) || !opt.DoUnpack) && launcherOk;
                if (!res.Success && string.IsNullOrEmpty(res.Error))
                    res.Error = launcherOk ? "未能定位主程序，输出不完整。"
                                          : "启动器生成失败，便携目录缺少入口 EXE。";
                log(res.Success ? "✓ 完成：" + outRoot : "✗ 结束（不完整）");
            }
            catch (Exception ex)
            {
                res.Success = false;
                res.Error = ex.Message;
                log("异常：" + ex);
            }

            res.Log = sb.ToString();
            return res;
        }

        static AnalysisResult post_init(AnalysisResult pre)
        {
            // 二次分析需要继承安装器阶段已排除的项，但不继承 block 判定，避免误伤
            var r = new AnalysisResult
            {
                TargetPath = pre.TargetPath,
                InstallerType = pre.InstallerType,
                InstallerTypeDetail = pre.InstallerTypeDetail,
                Confidence = pre.Confidence,
                EstimatedSize = pre.EstimatedSize,
                Score = pre.Score,
                Verdict = pre.Verdict,
                VerdictText = pre.VerdictText,
                NotAnalyzed = pre.NotAnalyzed,
                NotAnalyzedReason = pre.NotAnalyzedReason
            };
            r.Positives.AddRange(pre.Positives);
            foreach (var s in pre.Signals)
                if (!s.Id.StartsWith("inst_")) r.Signals.Add(s);
            r.Notes.AddRange(pre.Notes);
            return r;
        }

        // ════════════════ 主程序挑选 ════════════════

        static string PickMainExe(string appDir, string forced)
        {
            if (!Directory.Exists(appDir)) return "";

            if (!string.IsNullOrEmpty(forced))
            {
                string f = Path.Combine(appDir, forced);
                if (File.Exists(f)) return f;
            }

            // 从 inno 的 install_script.iss 里读，最准
            string iss = Path.Combine(appDir, "install_script.iss");
            if (File.Exists(iss))
            {
                try
                {
                    foreach (var line in File.ReadAllLines(iss, Encoding.UTF8))
                    {
                        var t = line.Trim();
                        if (t.StartsWith("Filename:", StringComparison.OrdinalIgnoreCase))
                        {
                            var q = ExtractQuoted(t);
                            if (q != null && q.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            {
                                string rel = q.Replace("{app}", "").Replace("{APP}", "").TrimStart('\\', '/');
                                string cand = Path.Combine(appDir, rel.Replace('\\', Path.DirectorySeparatorChar));
                                if (File.Exists(cand)) return cand;
                            }
                        }
                    }
                }
                catch { }
            }

            var exes = new List<string>();
            try { exes.AddRange(Directory.GetFiles(appDir, "*.exe", SearchOption.AllDirectories)); }
            catch { }
            if (exes.Count == 0) return "";

            // 排除明显是辅助/卸载/更新组件的
            var noise = new[] { "unins", "uninst", "setup", "update", "updater", "vcredist",
                                "dxsetup", "helper", "crashpad", "elevate", "regist", "remove" };
            var filtered = exes.Where(f =>
            {
                string n = Path.GetFileName(f).ToLowerInvariant();
                return !noise.Any(x => n.Contains(x));
            }).ToList();
            if (filtered.Count == 0) filtered = exes;

            // 优先：层级最浅 + 体积最大
            return filtered
                .OrderBy(f => f.Substring(appDir.Length).Count(c => c == Path.DirectorySeparatorChar))
                .ThenByDescending(f => { try { return new FileInfo(f).Length; } catch { return 0; } })
                .First();
        }

        static string ExtractQuoted(string s)
        {
            int a = s.IndexOf('"');
            if (a < 0) return null;
            int b = s.IndexOf('"', a + 1);
            if (b < 0) return null;
            return s.Substring(a + 1, b - a - 1);
        }

        // ════════════════ 启动器 ════════════════

        bool WriteLauncher(string outRoot, string appName, string mainExe,
                           PackOptions opt, Action<string> log, PackResult res)
        {
            // 复制启动器模板
            string cfgPath = Path.Combine(outRoot, "portable.ini");
            var cfg = new LauncherConfig
            {
                AppName = appName,
                AppExe = string.IsNullOrEmpty(mainExe)
                    ? ""
                    : Relative(outRoot, mainExe),
                WorkingDir = "",
                RedirectProfile = true,
                RedirectTemp = true,
                UseRegistryJournal = true
            };

            // portable.ini 只放 HKCU 项；HKLM/HKCR 项由 .reg 补丁处理，避免启动器越权写系统区
            List<LauncherConfig.RegOp> hkcuForIni, otherForReg;
            RegGenerator.Split(opt.ExtraRegOps, out hkcuForIni, out otherForReg);
            foreach (var op in hkcuForIni) cfg.RegistryOps.Add(op);
            cfg.Save(cfgPath);
            res.GeneratedFiles.Add(cfgPath);

            if (File.Exists(_launcherTemplate))
            {
                string dest = Path.Combine(outRoot, appName + ".exe");
                try
                {
                    File.Copy(_launcherTemplate, dest, true);
                    res.GeneratedFiles.Add(dest);
                    log("    启动器：" + Path.GetFileName(dest));
                    return true;
                }
                catch (Exception ex)
                {
                    log("    复制启动器失败：" + ex.Message);
                    res.Warnings.Add("复制启动器失败：" + ex.Message);
                    res.Error = "复制启动器失败：" + ex.Message;
                    return false;
                }
            }
            else
            {
                log("    ⚠ 缺少启动器模板，只生成了配置。");
                res.Warnings.Add("启动器模板缺失，便携目录里没有入口 exe。");
                res.Error = "启动器模板缺失，便携目录里没有入口 exe。";
                return false;
            }
        }

        // ════════════════ 注册表 ════════════════

        void WriteRegFiles(string outRoot, string appName, PackOptions opt, Action<string> log, PackResult res)
        {
            List<LauncherConfig.RegOp> hkcu, hklm;
            RegGenerator.Split(opt.ExtraRegOps, out hkcu, out hklm);

            // HKCU 项写进启动器配置，由启动器事务处理（可回滚，不污染）
            string cfgPath = Path.Combine(outRoot, "portable.ini");
            if (File.Exists(cfgPath))
            {
                var cfg = LauncherConfig.Load(cfgPath);
                cfg.RegistryOps.Clear();
                foreach (var op in hkcu) cfg.RegistryOps.Add(op);
                cfg.Save(cfgPath);
                if (hkcu.Count > 0) log("    写入启动器事务：" + hkcu.Count + " 条用户级注册表项");
            }

            if (hklm.Count > 0)
            {
                // 静态 .reg 无法运行时展开 {ROOT}，导入前替换为本次实际输出目录（搬移目录后用户可按注释核对）
                var hklmResolved = new List<LauncherConfig.RegOp>();
                foreach (var op in hklm)
                    hklmResolved.Add(new LauncherConfig.RegOp
                    {
                        Hive = op.Hive,
                        SubKey = op.SubKey,
                        Name = op.Name,
                        Kind = op.Kind,
                        Data = (op.Data ?? "")
                            .Replace("{ROOT}", outRoot).Replace("{root}", outRoot)
                            .Replace("{DATA}", Path.Combine(outRoot, "Data"))
                            .Replace("{APP}", Path.Combine(outRoot, "App"))
                    });
                string reg = Path.Combine(outRoot, "注册表补丁.reg");
                File.WriteAllText(reg, RegGenerator.BuildPatchReg(hklmResolved, appName + " 系统级注册表补丁（当前根目录：" + outRoot + "）"),
                    new UnicodeEncoding(false, true)); // reg import 需要 UTF-16 LE 带 BOM
                res.GeneratedFiles.Add(reg);

                string bat = Path.Combine(outRoot, "导入注册表.bat");
                File.WriteAllText(bat, RegGenerator.BuildImportBat("注册表补丁.reg", appName + " 导入注册表"),
                    Encoding.GetEncoding(936));
                res.GeneratedFiles.Add(bat);
                log("    生成 .reg 补丁：" + hklm.Count + " 条系统级项");
            }

            if (opt.ExtraRegOps.Count > 0)
            {
                string clean = Path.Combine(outRoot, "清理注册表.reg");
                File.WriteAllText(clean, RegGenerator.BuildCleanupReg(hklm, hkcu, appName + " 残留清理"),
                    new UnicodeEncoding(false, true));
                res.GeneratedFiles.Add(clean);
            }

            if (opt.ExtraRegOps.Count == 0)
                log("    未提供注册表项，跳过 .reg（多数软件可先试运行验证）");
        }

        /// <summary>
        /// innoextract 会产出 install_script.iss，里面有原安装脚本；
        /// 从中抽取 [Registry] 段的项，转成我们的格式。这是"自动发现注册表需求"的主力。
        /// </summary>
        void TryExtractRegFromInno(string appDir, PackOptions opt, Action<string> log)
        {
            string iss = Path.Combine(appDir, "install_script.iss");
            if (!File.Exists(iss)) return;

            try
            {
                var lines = File.ReadAllLines(iss, Encoding.UTF8);
                bool inReg = false;
                int found = 0;

                foreach (var raw in lines)
                {
                    var line = raw.Trim();
                    if (line.StartsWith("["))
                    {
                        inReg = line.Equals("[Registry]", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    if (!inReg || line.Length == 0 || line.StartsWith(";")) continue;

                    // Root: HKCU; Subkey: "Software\X"; ValueType: string; ValueName: "Y"; ValueData: "Z"
                    var kv = ParseIssLine(line);
                    if (kv == null) continue;

                    string hive, sub, vname, vtype, vdata;
                    if (!kv.TryGetValue("Root", out hive)) continue;
                    if (!kv.TryGetValue("Subkey", out sub)) continue;

                    // 跳过 Uninstall 自身的键，那是安装记录，便携版不需要
                    if (sub.IndexOf("Uninstall", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                    kv.TryGetValue("ValueName", out vname);
                    kv.TryGetValue("ValueType", out vtype);
                    kv.TryGetValue("ValueData", out vdata);

                    if (vdata != null)
                        vdata = Regex.Replace(vdata, @"\{(app|pf)\}", "{ROOT}\\App", RegexOptions.IgnoreCase);

                    hive = (hive ?? "").Trim().ToUpperInvariant();
                    if (hive.StartsWith("HKCU")) hive = "HKCU";
                    else if (hive.StartsWith("HKLM")) hive = "HKLM";
                    else if (hive.StartsWith("HKCR")) hive = "HKCR";
                    else if (hive.StartsWith("HKU")) hive = "HKU";
                    else hive = "HKCU";

                    opt.ExtraRegOps.Add(new LauncherConfig.RegOp
                    {
                        Hive = hive,
                        SubKey = sub,
                        Name = vname ?? "",
                        Kind = MapIssType(vtype),
                        Data = CleanData(vdata ?? "")
                    });
                    found++;
                }

                if (found > 0) log("    从安装脚本提取到 " + found + " 条注册表项");
            }
            catch (Exception ex) { log("    解析安装脚本失败：" + ex.Message); }
        }

        static Dictionary<string, string> ParseIssLine(string line)
        {
            // 按分号分段，但忽略引号内的分号
            var parts = new List<string>();
            var sb = new StringBuilder();
            bool inQ = false;
            foreach (char c in line)
            {
                if (c == '"') inQ = !inQ;
                if (c == ';' && !inQ) { parts.Add(sb.ToString()); sb.Length = 0; }
                else sb.Append(c);
            }
            if (sb.Length > 0) parts.Add(sb.ToString());

            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in parts)
            {
                int i = p.IndexOf(':');
                if (i <= 0) continue;
                string k = p.Substring(0, i).Trim();
                string v = p.Substring(i + 1).Trim();
                if (v.Length >= 2 && v[0] == '"' && v[v.Length - 1] == '"') v = v.Substring(1, v.Length - 2);
                if (!d.ContainsKey(k)) d[k] = v;
            }
            return d;
        }

        static string MapIssType(string t)
        {
            if (t == null) return "REG_SZ";
            switch (t.Trim().ToLowerInvariant())
            {
                case "dword": return "REG_DWORD";
                case "qword": return "REG_QWORD";
                case "binary": return "REG_BINARY";
                case "expandsz": return "REG_EXPAND_SZ";
                case "multisz": return "REG_MULTI_SZ";
                default: return "REG_SZ";
            }
        }

        static string CleanData(string s)
        {
            // Inno 的字符串常量会带引号残留
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"') return s.Substring(1, s.Length - 2);
            return s;
        }

        // ════════════════ 说明文档 ════════════════

        void WriteReadme(string outRoot, string appName, PackResult res, PackOptions opt, Action<string> log)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# " + appName + " 便携版");
            sb.AppendLine();
            sb.AppendLine("由 PortableKit 生成于 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine();

            var a = res.PostAnalysis ?? res.PreAnalysis;
            if (a != null)
            {
                sb.AppendLine("## 可行性评估");
                sb.AppendLine();
                sb.AppendLine("| 项目 | 结果 |");
                sb.AppendLine("|---|---|");
                sb.AppendLine("| 安装器类型 | " + a.InstallerType + "（置信度 " + a.Confidence + "%） |");
                sb.AppendLine("| 评分 | " + a.Score + " / 100 |");
                sb.AppendLine("| 结论 | " + a.VerdictText + " |");
                sb.AppendLine();

                if (a.Signals.Count > 0)
                {
                    sb.AppendLine("### 检测到的特征");
                    sb.AppendLine();
                    sb.AppendLine("| 严重度 | 特征 | 说明 |");
                    sb.AppendLine("|---|---|---|");
                    foreach (var s in a.Signals.OrderByDescending(x => (int)x.Severity))
                    {
                        sb.AppendLine("| " + SevName(s.Severity) + " | " + s.Title + " | " +
                                      s.Detail.Replace("\n", " ") + " |");
                    }
                    sb.AppendLine();
                }
            }

            sb.AppendLine("## 怎么用");
            sb.AppendLine();
            sb.AppendLine("1. 双击 `" + appName + ".exe` 启动程序。");
            sb.AppendLine("2. 首次运行会自动创建 `Data` 目录，所有配置、缓存都写在这里。");
            sb.AppendLine("3. 整个目录拷到 U 盘或别的电脑，直接能用。");
            sb.AppendLine();

            if (File.Exists(Path.Combine(outRoot, "注册表补丁.reg")))
            {
                sb.AppendLine("### 关于注册表补丁");
                sb.AppendLine();
                sb.AppendLine("这个程序有一部分功能依赖系统级注册表项（HKLM），必须先导入补丁：");
                sb.AppendLine();
                sb.AppendLine("1. 右键 `导入注册表.bat`，选择「以管理员身份运行」。");
                sb.AppendLine("2. 确认后补丁会写入系统。");
                sb.AppendLine("3. 不想用了，双击 `清理注册表.reg` 可以清掉。");
                sb.AppendLine();
                sb.AppendLine("用户级配置项（HKCU）**不需要**手动导入，启动器会自动写入并在退出时回滚，不留痕迹。");
                sb.AppendLine();
            }

            sb.AppendLine("## 目录结构");
            sb.AppendLine();
            sb.AppendLine("```");
            sb.AppendLine(appName + "_便携版/");
            sb.AppendLine("├─ App/            程序本体");
            sb.AppendLine("├─ Data/           便携数据（配置、缓存，首次运行后出现）");
            sb.AppendLine("├─ " + appName + ".exe      便携启动器，双击这个");
            sb.AppendLine("├─ portable.ini    启动配置，可手工改");
            if (File.Exists(Path.Combine(outRoot, "注册表补丁.reg")))
            {
                sb.AppendLine("├─ 注册表补丁.reg   系统级注册表补丁");
                sb.AppendLine("├─ 导入注册表.bat   一键提权导入");
            }
            if (File.Exists(Path.Combine(outRoot, "清理注册表.reg")))
                sb.AppendLine("├─ 清理注册表.reg   卸载清理");
            sb.AppendLine("└─ 说明.md          本文件");
            sb.AppendLine("```");
            sb.AppendLine();

            if (res.Warnings.Count > 0)
            {
                sb.AppendLine("## 注意事项");
                sb.AppendLine();
                foreach (var w in res.Warnings) sb.AppendLine("- " + w);
                sb.AppendLine();
            }

            sb.AppendLine("## 已知限制");
            sb.AppendLine();
            sb.AppendLine("- 需要安装系统服务的程序无法真正便携，只能保留为可选步骤。");
            sb.AppendLine("- 部分程序会检测自身路径，若启动异常，请检查 portable.ini 里的 WorkingDir。");
            sb.AppendLine("- 32 位程序写入 HKLM 时会被系统重定向到 WOW6432Node，补丁里的路径可能需手工调整。");
            sb.AppendLine();

            string path = Path.Combine(outRoot, "说明.md");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            res.GeneratedFiles.Add(path);
        }

        static string SevName(Severity s)
        {
            switch (s)
            {
                case Severity.Blocker: return "阻断";
                case Severity.Severe: return "严重";
                case Severity.Moderate: return "中等";
                case Severity.Minor: return "轻微";
                default: return "提示";
            }
        }

        // ════════════════ 辅助 ════════════════

        static PackResult Fail(PackResult r, string msg)
        {
            r.Success = false;
            r.Error = msg;
            return r;
        }

        static string Relative(string root, string full)
        {
            try
            {
                var uri = new Uri(root.EndsWith("\\") ? root : root + "\\");
                var rel = uri.MakeRelativeUri(new Uri(full)).ToString();
                return Uri.UnescapeDataString(rel).Replace('/', '\\');
            }
            catch { return Path.GetFileName(full); }
        }

        static string SafeName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder();
            var invalid = Path.GetInvalidFileNameChars();
            foreach (char c in s)
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            string r = sb.ToString().Trim().Trim('.');
            return r.Length > 80 ? r.Substring(0, 80) : r;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.0") + " MB";
            return (bytes / 1024.0 / 1024 / 1024).ToString("0.00") + " GB";
        }
    }
}
