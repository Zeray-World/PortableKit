using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using PortableKit.Common;

namespace PortableKit.Analyzer
{
    /// <summary>
    /// 分析调度器：把文件 → PE 解析 → 结构信号 → 加权评分 → 结论 串起来。
    /// 无状态，可并发调用。
    /// </summary>
    public static class Analyzer
    {
        public static AnalysisResult Analyze(string path, Action<string> progress = null)
        {
            var sw = Stopwatch.StartNew();
            var r = new AnalysisResult();
            r.TargetPath = path;

            if (!File.Exists(path))
            {
                r.Verdict = Verdict.NotPortable;
                r.VerdictText = "文件不存在或无法访问";
                r.Score = 0;
                r.IsError = true;
                r.ErrorMessage = "文件不存在：" + path;
                return r;
            }

            var fi = new FileInfo(path);
            r.EstimatedSize = fi.Length;
            Report(progress, "读取文件信息…");

            string ext = fi.Extension.ToLowerInvariant();

            // ── 1. 安装器类型识别
            PeInfo installPe = null;
            if (ext == ".exe" || ext == ".dll" || ext == ".scr" || ext == ".ocx")
            {
                Report(progress, "解析 PE 结构…");
                installPe = PeInfo.Parse(path);
                r.InstallerPe = installPe;
            }

            Report(progress, "识别安装器类型…");
            var t = SignalRules.DetectInstallerType(installPe, path);
            r.InstallerType = t.Item1;
            r.InstallerTypeDetail = t.Item2;
            r.Confidence = t.Item3;

            Report(progress, "提取结构特征…");
            var signals = new List<Signal>();

            if (installPe != null)
                signals.AddRange(SignalRules.EvaluateInstaller(installPe, path));

            // ── 2. 尝试预览内部主程序（不实际解包，只看安装器里能读到的线索）
            Report(progress, "寻找主程序线索…");
            var exeHints = GuessMainExes(installPe, path);
            r.MainExeCandidates = exeHints;

            // 若是纯 exe 程序（非安装器），直接把自身当主程序分析
            bool looksLikeInstaller = r.Confidence >= 60 &&
                (r.InstallerType != "未知安装器" && r.InstallerType != "非 PE 文件");

            if (!looksLikeInstaller && installPe != null)
            {
                Report(progress, "分析主程序结构…");
                r.MainExePe = installPe;
                signals.AddRange(SignalRules.EvaluateMainExe(installPe, path));
                r.Notes.Add("目标看起来是可直接运行的程序，按主程序分析。");
            }
            else
            {
                r.Notes.Add("目标看起来是安装包，已分析安装器本体；主程序将在解包后深度分析。");
            }

            // ── 3. 汇总
            r.Signals = signals.OrderByDescending(s => (int)s.Severity).ThenBy(s => s.ScoreImpact).ToList();
            SyncPositives(r);

            int score = 100;
            foreach (var s in r.Signals) score += s.ScoreImpact;

            // 【关键】什么都没分析到（非 PE、无信号）时，100 分是假象。
            // 这种情况不给分数，标记为"未分析"，让 UI 显示为未知而不是满分。
            // 但要区分两种情况：容器型安装包（MSI 等）是"分析方式不适用"，
            // 损坏的 exe 才是"解析失败"——措辞不能混为一谈。
            bool peUnreadable = installPe != null && !installPe.IsValid;
            bool noPeAtAll = installPe == null;   // 非 exe/dll 后缀，根本没解析
            if ((peUnreadable || noPeAtAll) && r.Signals.Count == 0)
            {
                r.Score = 0;
                r.NotAnalyzed = true;

                bool typeKnown = r.Confidence >= 60 &&
                    r.InstallerType != "未知安装器" && r.InstallerType != "非 PE 文件";

                if (noPeAtAll && typeKnown)
                {
                    r.NotAnalyzedReason = "已识别为 " + r.InstallerType + " 容器；容器本身不是可执行文件，" +
                        "PE 结构分析不适用——便携可行性取决于解包后的主程序本体，建议直接去打包页实测。";
                    r.Notes.Add(r.InstallerType + " 安装容器不做 PE 分析；解包后将对主程序本体做深度分析。");
                }
                else
                {
                    r.Notes.Add(noPeAtAll
                        ? "该文件不是可执行程序，未做 PE 结构分析。"
                        : "无法解析该文件结构：" + (installPe.Error ?? "未知原因"));
                }
            }
            else
            {
                r.Score = Math.Max(0, Math.Min(100, score));
            }

            Report(progress, "生成结论…");
            ComputeVerdict(r);

            sw.Stop();
            r.Elapsed = sw.Elapsed;
            Report(progress, "完成");
            return r;
        }

        /// <summary>
        /// 打包完成后的二次分析：此时已经解包，能拿到真实主程序，结论最准。
        /// </summary>
        public static AnalysisResult AnalyzeUnpacked(string unpackedDir, AnalysisResult baseResult)
        {
            var r = baseResult ?? new AnalysisResult();
            var sw = Stopwatch.StartNew();

            var exes = new List<string>();
            try
            {
                foreach (var f in Directory.GetFiles(unpackedDir, "*.exe", SearchOption.AllDirectories))
                {
                    if (f.Length > 0) exes.Add(f);
                }
            }
            catch { }

            if (exes.Count == 0)
            {
                r.Notes.Add("解包目录中未找到 exe。");
                sw.Stop(); r.Elapsed = sw.Elapsed; return r;
            }

            // 选体积最大的几个作为主程序候选，逐个分析取最差结论
            var ordered = exes.OrderByDescending(f => new FileInfo(f).Length).Take(6).ToList();
            r.MainExeCandidates = ordered;

            var all = new List<Signal>();
            foreach (var s in r.Signals)
                if (!s.Category.Equals("安装器", StringComparison.OrdinalIgnoreCase)) all.Add(s);

            PeInfo best = null;
            string bestPath = null;
            foreach (var exe in ordered)
            {
                var pe = PeInfo.Parse(exe);
                if (!pe.IsValid) continue;
                if (best == null || pe.FileSize > best.FileSize) { best = pe; bestPath = exe; }
                all.AddRange(SignalRules.EvaluateMainExe(pe, exe));
            }

            r.MainExePe = best;
            if (best != null)
            {
                // 已从容器解出并解析了有效主程序 PE，不再是“未分析”状态
                r.NotAnalyzed = false;
                r.NotAnalyzedReason = "";
            }
            if (bestPath != null)
            {
                r.Notes.Add("主程序候选：" + Path.GetFileName(bestPath));
                r.RecommendedUnpackMethod = bestPath;
            }

            // 去重
            var dedup = new Dictionary<string, Signal>();
            foreach (var s in all)
            {
                if (!dedup.ContainsKey(s.Id)) dedup[s.Id] = s;
                else if (s.Evidence.Count > dedup[s.Id].Evidence.Count) dedup[s.Id] = s;
            }
            r.Signals = dedup.Values.OrderByDescending(s => (int)s.Severity).ThenBy(s => s.ScoreImpact).ToList();
            SyncPositives(r);

            int score = 100;
            foreach (var s in r.Signals) score += s.ScoreImpact;
            r.Score = Math.Max(0, Math.Min(100, score));
            ComputeVerdict(r);

            sw.Stop();
            r.Elapsed = sw.Elapsed;
            return r;
        }

        static void SyncPositives(AnalysisResult r)
        {
            r.Positives.Clear();
            foreach (var s in r.Signals)
            {
                if (s.ScoreImpact <= 0) continue;
                r.Positives.Add(s.Title + (s.Evidence.Count > 0 ? "（" + string.Join("；", s.Evidence.ToArray()) + "）" : ""));
            }
        }

        static void ComputeVerdict(AnalysisResult r)
        {
            if (r.IsError)
            {
                r.Verdict = Verdict.NotPortable;
                r.VerdictText = r.ErrorMessage;
                return;
            }

            if (r.NotAnalyzed)
            {
                r.Verdict = Verdict.PortableWithReg;
                r.VerdictText = string.IsNullOrEmpty(r.NotAnalyzedReason)
                    ? "文件结构无法解析，无法给出判断（仍可尝试解包）"
                    : r.NotAnalyzedReason;
                return;
            }

            if (r.HasBlocker)
            {
                r.Verdict = Verdict.NotPortable;
                var b = r.Signals.First(s => s.Severity == Severity.Blocker);
                r.VerdictText = "存在结构性障碍：" + b.Title;
                return;
            }

            int severe = r.Signals.Count(s => s.Severity == Severity.Severe);
            int moderate = r.Signals.Count(s => s.Severity == Severity.Moderate);

            // 【关键】没找到证据 ≠ 能行。
            // 只有确实观察到"有利于便携"的正面特征，才允许给最高档结论；
            // 否则最多给"待验证"，避免出现"什么都没查到就给 100 分"的假结论。
            bool hasPositive = r.Signals.Any(s => s.ScoreImpact > 0);

            // 【关键】都不知道目标是什么，就没资格下"能行"的结论。
            // 置信度低时把结论锁死在"待验证"，同时说清楚为什么。
            bool unknownTarget = r.Confidence < 50;

            if (unknownTarget)
            {
                r.Verdict = severe > 0 ? Verdict.Risky : Verdict.PortableWithReg;
                r.VerdictText = "未能确认目标类型（" + r.InstallerType + "），结论只能作为参考";
                return;
            }

            if (r.Score >= 78 && severe == 0 && moderate == 0 && hasPositive)
            {
                r.Verdict = Verdict.Portable;
                r.VerdictText = "结构上适合便携化";
            }
            else if (r.Score >= 78 && severe == 0 && moderate == 0 && !hasPositive)
            {
                r.Verdict = Verdict.PortableWithReg;
                r.VerdictText = "未发现明显障碍，建议解包后实测确认";
            }
            else if (r.Score >= 58 && severe == 0)
            {
                r.Verdict = Verdict.PortableWithReg;
                r.VerdictText = "适合便携化，建议附带注册表补丁";
            }
            else if (r.Score >= 33)
            {
                r.Verdict = Verdict.Risky;
                r.VerdictText = severe > 0
                    ? "可以尝试，但有 " + severe + " 项严重系统集成，功能可能不全"
                    : "可以尝试，但会留下系统痕迹";
            }
            else
            {
                r.Verdict = Verdict.NotPortable;
                r.VerdictText = "不适合便携化";
            }
        }

        /// <summary>
        /// 从安装器里猜测主程序名。只看可读字符串里的 xxx.exe 候选并做合理性过滤。
        /// 纯启发式，不依赖任何具体软件名。
        /// </summary>
        static List<string> GuessMainExes(PeInfo pe, string installerPath)
        {
            var result = new List<string>();
            if (pe == null || !pe.IsValid) return result;

            var rx = new Regex(@"([A-Za-z0-9_\-\u4e00-\u9fa5\. ]{2,60}\.exe)", RegexOptions.IgnoreCase);
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var s in pe.Strings)
            {
                if (s.Length > 260) continue;
                foreach (Match m in rx.Matches(s))
                {
                    string name = m.Groups[1].Value.Trim();
                    // 过滤明显是安装器自身/系统组件的
                    if (name.IndexOf("setup", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (name.IndexOf("unins", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (name.IndexOf("vcredist", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (name.IndexOf("dotnet", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (name.Length < 5) continue;
                    if (!counts.ContainsKey(name)) counts[name] = 0;
                    counts[name]++;
                }
            }

            foreach (var kv in counts.OrderByDescending(k => k.Value).Take(8))
                result.Add(kv.Key);

            return result;
        }

        static void Report(Action<string> cb, string msg)
        {
            if (cb != null) { try { cb(msg); } catch { } }
        }
    }
}

