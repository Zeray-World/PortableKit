using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PortableKit.Analyzer
{
    /// <summary>
    /// 把一次分析结果整理成可读的纯文本报告，供"复制分析报告"按钮使用。
    /// 报告回答三个问题：分析了哪些维度、每个维度的结果是什么、为什么这样判断。
    /// </summary>
    public static class AnalysisReport
    {
        public static string Build(AnalysisResult a, string installerPath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("PortableKit 便携可行性分析报告");
            sb.AppendLine("========================================");

            // ── 分析对象
            sb.AppendLine();
            sb.AppendLine("[0] 分析对象");
            sb.AppendLine("  文件：" + (a != null ? a.TargetPath : installerPath));
            try
            {
                string p = a != null && !string.IsNullOrEmpty(a.TargetPath) ? a.TargetPath : installerPath;
                if (File.Exists(p))
                {
                    var fi = new FileInfo(p);
                    sb.AppendLine("  大小：" + (fi.Length / 1024.0 / 1024.0).ToString("0.0") + " MB");
                }
            }
            catch { }
            if (a != null && a.Elapsed.TotalMilliseconds > 0)
                sb.AppendLine("  耗时：" + a.Elapsed.TotalSeconds.ToString("0.0") + " s");

            if (a == null)
            {
                sb.AppendLine("  （尚无分析结果）");
                return sb.ToString();
            }

            if (a.IsError)
            {
                sb.AppendLine("  分析失败：" + a.ErrorMessage);
                return sb.ToString();
            }

            // ── 维度一：安装器类型
            sb.AppendLine();
            sb.AppendLine("[1] 维度：安装器类型识别");
            sb.AppendLine("  结果：" + a.InstallerType + "（置信度 " + a.Confidence + "%）" +
                (string.IsNullOrEmpty(a.InstallerTypeDetail) ? "" : " · " + a.InstallerTypeDetail));
            sb.AppendLine("  为什么这样判断：压缩型安装包（7z SFX / NSIS / Inno / MSI）的正文是压缩流，");
            sb.AppendLine("  直接读 PE 导入表和字符串都会失效。所以识别器优先扫描文件头尾的归档签名");
            sb.AppendLine("  （7z=37 7A BC AF 27 1C、CAB=MSCF、ZIP=PK\\x03\\x04、NSIS/Inno 特征串），");
            sb.AppendLine("  不使用任何文件名白名单/黑名单。置信度低于 50% 时结论会被降级为\"仅供参考\"。");
            if (!string.IsNullOrEmpty(a.RecommendedUnpackMethod))
                sb.AppendLine("  建议解包方式：" + a.RecommendedUnpackMethod);

            // ── 维度二：结构信号
            sb.AppendLine();
            sb.AppendLine("[2] 维度：系统集成结构信号（检测到 " + a.Signals.Count + " 项）");
            if (a.Signals.Count == 0)
            {
                sb.AppendLine("  结果：未检测到系统集成特征。");
                sb.AppendLine("  说明：这类程序通常不往系统目录写东西、不注册服务，便携化阻力最小。");
            }
            else
            {
                foreach (var s in a.Signals)
                {
                    sb.AppendLine("  [" + SevName(s.Severity) + "] " + s.Title +
                        (s.ScoreImpact != 0 ? "（评分影响 " + s.ScoreImpact.ToString("+0;-0;0") + "）" : ""));
                    if (!string.IsNullOrEmpty(s.Detail)) sb.AppendLine("      证据：" + s.Detail);
                    foreach (var ev in s.Evidence) sb.AppendLine("        · " + ev);
                    if (!string.IsNullOrEmpty(s.Category)) sb.AppendLine("      类别：" + s.Category);
                    if (!string.IsNullOrEmpty(s.Advice)) sb.AppendLine("      为什么扣分/建议：" + s.Advice);
                }
            }

            // ── 维度三：正面证据
            sb.AppendLine();
            sb.AppendLine("[3] 维度：正面证据（\"可以便携\"的依据）");
            if (a.Positives.Count == 0)
                sb.AppendLine("  无。注意：没找到证据不等于能行，工具不会仅凭\"没坏消息\"给高分。");
            else
                foreach (var p in a.Positives) sb.AppendLine("  + " + p);
            sb.AppendLine("  为什么这样判断：只有确实观察到正面证据（无管理员要求、不导入服务注册 API、");
            sb.AppendLine("  无外壳扩展、依赖面小等）才给高分，避免给出虚假的\"肯定能行\"。");

            // ── 维度四：中性备注
            if (a.Notes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("[4] 维度：分析过程备注");
                foreach (var n in a.Notes) sb.AppendLine("  · " + n);
            }

            // ── 维度五：主程序候选
            if (a.MainExeCandidates.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("[5] 维度：主程序候选（解包后用于选启动目标）");
                foreach (var e in a.MainExeCandidates) sb.AppendLine("  - " + e);
            }

            // ── 结论
            sb.AppendLine();
            sb.AppendLine("[6] 结论");
            sb.AppendLine("  评分：" + (a.NotAnalyzed
                ? "暂不评分——" + (string.IsNullOrEmpty(a.NotAnalyzedReason) ? "结构无法解析，评分无意义" : a.NotAnalyzedReason)
                : a.Score + " / 100"));
            sb.AppendLine("  判定：" + a.VerdictText);
            sb.AppendLine("  一句话：" + a.OneLine);
            sb.AppendLine("  口径说明：本分数评估的是\"安装包 → 便携版\"的整体可行性；");
            sb.AppendLine("  解包完成后打包页还会对\"主程序本体\"做一次结构评分，两者口径不同，");
            sb.AppendLine("  数字不一致不是矛盾（例如安装包带自动更新集成就扣安装包分，解出的主程序本身可能是干净的）。");

            // ── 方法论
            sb.AppendLine();
            sb.AppendLine("[7] 附录：本工具的判断维度与方法论（全部基于结构特征，无软件名名单）");
            sb.AppendLine("  · 导入内核 API（IoCreateDevice / PsSetCreateProcessNotifyRoutine 等）→ 需要装内核驱动 → 阻断");
            sb.AppendLine("  · 导入 WFP 网络过滤接口（FwpmEngineOpen0 等）→ 网络层属于内核集成 → 阻断");
            sb.AppendLine("  · 导入 NtLoadDriver → 运行时要加载驱动 → 严重");
            sb.AppendLine("  · 导出 DllRegisterServer → 外壳扩展必须写注册表并重启资源管理器 → 严重");
            sb.AppendLine("  · 写入 CurrentVersion\\Run → 开机自启会在宿主机留痕迹 → 中等");
            sb.AppendLine("  · 调用 AddFontResource → 会往系统装字体 → 轻微");
            sb.AppendLine("  · 读取 MachineGuid / BIOS 信息 → 疑似机器码绑定 → 轻微");
            sb.AppendLine("  · 附带说明：换任何同类型软件，同样的结构特征会得到同样的判定。");

            return sb.ToString();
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
    }
}
