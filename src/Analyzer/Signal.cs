using System;
using System.Collections.Generic;

namespace PortableKit.Analyzer
{
    /// <summary>信号严重度。Blocker 表示结构性不可便携，直接否决。</summary>
    public enum Severity
    {
        Info = 0,
        Minor = 1,
        Moderate = 2,
        Severe = 3,
        Blocker = 4
    }

    /// <summary>
    /// 一条可观测事实。注意：这里只记录"结构特征"，不记录任何厂商名。
    /// 例如不写"这是杀软"，而写"导入 PsSetCreateProcessNotifyRoutine（内核进程回调）"。
    /// </summary>
    public class Signal
    {
        public string Id;
        public string Title;
        public string Detail;          // 具体触发证据
        public Severity Severity;
        public int ScoreImpact;        // 负数为扣分
        public string Category;        // 内核/服务/注册表/权限/安装器/其他
        public string Advice;          // 给用户的建议
        public List<string> Evidence = new List<string>();

        public Signal(string id, string title, Severity sev, int impact, string category, string detail, string advice)
        {
            Id = id; Title = title; Severity = sev; ScoreImpact = impact;
            Category = category; Detail = detail; Advice = advice;
        }

        public Signal AddEvidence(string e)
        {
            if (!string.IsNullOrEmpty(e) && Evidence.Count < 12 && !Evidence.Contains(e))
                Evidence.Add(e);
            return this;
        }
    }

    public enum Verdict
    {
        Portable = 0,       // 直接可用
        PortableWithReg = 1,// 需注册表补丁，配置后可用
        Risky = 2,          // 能跑但会污染系统 / 功能受限
        NotPortable = 3     // 结构性不可便携
    }

    /// <summary>完整分析结果，供 UI 与打包器消费。</summary>
    public class AnalysisResult
    {
        public string TargetPath;
        public string InstallerType = "未知";
        public string InstallerTypeDetail = "";
        public int Confidence;           // 安装器类型识别置信度 0-100
        public int Score = 100;
        public Verdict Verdict = Verdict.Portable;
        public string VerdictText = "";
        public List<Signal> Signals = new List<Signal>();
        public List<string> Positives = new List<string>();
        public List<string> Notes = new List<string>();  // 分析过程中的中性说明
        public PeInfo InstallerPe;
        public PeInfo MainExePe;
        public List<string> MainExeCandidates = new List<string>();
        public string RecommendedUnpackMethod = "";
        public long EstimatedSize;
        public TimeSpan Elapsed;

        /// <summary>分析本身失败（文件不存在、读不了等）。此时不应展示评分与结论。</summary>
        public bool IsError;
        public string ErrorMessage = "";

        /// <summary>文件存在但结构完全无法解析（如纯文本、未知二进制）。此时评分无意义。</summary>
        public bool NotAnalyzed;

        /// <summary>进入"未分析"状态的具体原因。容器型安装包（如 MSI）PE 分析不适用时，
        /// 用它向用户说清楚"不适用"和"解析失败"的区别，避免报告自相矛盾。</summary>
        public string NotAnalyzedReason = "";

        public IEnumerable<Signal> BySeverity(Severity s)
        {
            foreach (var x in Signals) if (x.Severity == s) yield return x;
        }

        public bool HasBlocker
        {
            get { foreach (var s in Signals) if (s.Severity == Severity.Blocker) return true; return false; }
        }

        /// <summary>一句话结论，给 UI 顶部卡片用。与 VerdictText 保持同一事实来源。</summary>
        public string OneLine
        {
            get
            {
                if (IsError) return ErrorMessage;
                if (NotAnalyzed)
                {
                    if (!string.IsNullOrEmpty(NotAnalyzedReason)) return NotAnalyzedReason;
                    return "这个文件的结构无法解析，判断不了；可以直接试着解包看看。";
                }

                // 低置信度时不再重复"能/不能"的判断，避免与 VerdictText 自相矛盾
                if (Confidence < 50 && Confidence > 0)
                    return "目标类型未识别，仅供初步参考；建议直接解包后实测。";

                switch (Verdict)
                {
                    case Verdict.Portable: return "可以直接做成便携版，预计双击即用。";
                    case Verdict.PortableWithReg: return "可以做成便携版，但需要附一个注册表补丁。";
                    case Verdict.Risky: return "勉强能做，但会留下系统痕迹，功能也可能不全。";
                    default: return "这个不适合便携化，做出来大概率跑不起来或只是残废版。";
                }
            }
        }
    }
}
