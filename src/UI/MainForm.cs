using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using PortableKit.Analyzer;
using PortableKit.Launcher;
using PortableKit.Packer;

namespace PortableKit.UI
{
    public class MainForm : Form
    {
        // 布局
        SideNav _nav;
        Panel _content;
        Panel _pageAnalyze, _pagePack, _pageLog, _pageSettings;

        // 分析页
        Panel _dropZone;
        PageHeader _analyzeHeader;
        MetricCard _cardScore, _cardType, _cardSignals, _cardVerdict;
        ScoreRing _ring;
        Panel _signalList;
        Label _lblTarget;
        RoundedButton _btnBrowse, _btnAnalyze, _btnToPack, _btnCopyReport;
        System.Windows.Forms.Timer _copyFeedbackTimer;

        // 打包页
        PageHeader _packHeader;
        Panel _stepList;
        TextBox _txtOutDir;
        RoundedButton _btnOutDir, _btnPack, _btnOpenOut;
        CheckBox _chkUnpack, _chkReg, _chkReadme;
        Label _lblStatus;

        // 日志页
        RichTextBox _logBox;

        // 状态
        AnalysisResult _lastAnalysis;
        PackResult _lastPack;
        string _installerPath = "";
        string _firstMainExe = "";

        public MainForm()
        {
            Text = "便携工坊 · PortableKit";
            Width = 1280;
            Height = 820;
            MinimumSize = new Size(1120, 720);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Bg;
            Font = Theme.FontBody;
            DoubleBuffered = true;
            AllowDrop = true;

            BuildLayout();
            WireDrop(this);

            ThemeResolved();
        }

        void ThemeResolved()
        {
            try { Icon = SystemIcons.Application; } catch { }
        }

        // ════════════════ 布局 ════════════════

        void BuildLayout()
        {
            _nav = new SideNav { Dock = DockStyle.Left };
            _nav.Selected += i => ShowPage(i);
            Controls.Add(_nav);

            var body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(28, 18, 28, 20) };
            Controls.Add(body);
            body.BringToFront();

            _content = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
            body.Controls.Add(_content);

            BuildAnalyzePage();
            BuildPackPage();
            BuildLogPage();
            BuildSettingsPage();

            ShowPage(0);
        }

        void ShowPage(int i)
        {
            _pageAnalyze.Visible = i == 0;
            _pagePack.Visible = i == 1;
            _pageLog.Visible = i == 2;
            _pageSettings.Visible = i == 3;
            // 用静默版：只更新导航外观，不再触发 Selected 事件。
            // 否则 Select → Selected → ShowPage → Select 会无限递归（StackOverflow）。
            _nav.SetSelectedQuiet(i);
        }

        // ════════════════ 分析页 ════════════════

        void BuildAnalyzePage()
        {
            _pageAnalyze = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };

            _analyzeHeader = new PageHeader
            {
                Dock = DockStyle.Top,
                Title = "分析",
                Subtitle = "把一个安装包拖进来，先判断它到底能不能做成便携版。"
            };
            _pageAnalyze.Controls.Add(_analyzeHeader);

            // ── 拖放区
            _dropZone = new Panel
            {
                Dock = DockStyle.Top,
                Height = 116,
                BackColor = Color.Transparent,
                AllowDrop = true
            };
            _dropZone.Paint += DropZonePaint;
            _dropZone.DragEnter += (s, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) { e.Effect = DragDropEffects.Copy; _dropZone.Invalidate(); }
            };
            _dropZone.DragDrop += (s, e) => HandleDrop(e);
            _dropZone.DragLeave += (s, e) => _dropZone.Invalidate();
            _dropZone.MouseClick += (s, e) => BrowseInstaller();
            _pageAnalyze.Controls.Add(_dropZone);

            // ── 指标卡片行
            var metrics = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 112,
                ColumnCount = 2,
                BackColor = Color.Transparent,
                Padding = new Padding(0, 10, 0, 0)
            };
            metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
            metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 67));
            metrics.RowCount = 1;

            var leftCard = new CardPanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 0) };

            // 用 TableLayoutPanel 固定两列，避免 Dock 顺序导致环形图被 Fill 面板遮住
            var inner = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.Transparent,
                Padding = new Padding(8, 6, 8, 6)
            };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            _ring = new ScoreRing { Dock = DockStyle.Fill };
            inner.Controls.Add(_ring, 0, 0);

            var ringInfo = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
            ringInfo.Paint += RingInfoPaint;
            inner.Controls.Add(ringInfo, 1, 0);

            leftCard.Controls.Add(inner);
            metrics.Controls.Add(leftCard, 0, 0);

            var rightRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Color.Transparent };
            rightRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            rightRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            _cardType = new MetricCard { Dock = DockStyle.Fill, Label = "安装器类型", Glyph = "▤", Accent = Theme.Info, Margin = new Padding(0, 0, 8, 0) };
            _cardSignals = new MetricCard { Dock = DockStyle.Fill, Label = "检测到的特征", Glyph = "⚑", Accent = Theme.Warning, Margin = new Padding(8, 0, 0, 0) };
            rightRow.Controls.Add(_cardType, 0, 0);
            rightRow.Controls.Add(_cardSignals, 1, 0);
            metrics.Controls.Add(rightRow, 1, 0);

            _pageAnalyze.Controls.Add(metrics);

            // ── 结论条
            var verdictCard = new CardPanel { Dock = DockStyle.Top, Height = 62, Padding = new Padding(18, 0, 18, 0) };
            verdictCard.Paint += VerdictPaint;
            _pageAnalyze.Controls.Add(verdictCard);

            // 上方的控件被 Dock 顺序反转，需重排
            _pageAnalyze.Controls.SetChildIndex(verdictCard, 0);
            _pageAnalyze.Controls.SetChildIndex(metrics, 1);
            _pageAnalyze.Controls.SetChildIndex(_dropZone, 2);
            _pageAnalyze.Controls.SetChildIndex(_analyzeHeader, 3);

            // ── 按钮条
            var btnBar = new Panel { Dock = DockStyle.Top, Height = 56, BackColor = Color.Transparent, Padding = new Padding(0, 12, 0, 0) };
            _btnBrowse = new RoundedButton { Text = "选择安装包", Width = 130, Dock = DockStyle.Left, Outline = true };
            _btnBrowse.Click += (s, e) => BrowseInstaller();
            btnBar.Controls.Add(_btnBrowse);

            _btnAnalyze = new RoundedButton { Text = "开始分析", Width = 120, Dock = DockStyle.Left, Margin = new Padding(10, 0, 0, 0) };
            _btnAnalyze.Click += (s, e) => RunAnalyze();
            var spacer = new Panel { Dock = DockStyle.Left, Width = 10, BackColor = Color.Transparent };
            btnBar.Controls.Add(_btnAnalyze);
            btnBar.Controls.Add(spacer);
            btnBar.Controls.SetChildIndex(spacer, 0);
            btnBar.Controls.SetChildIndex(_btnAnalyze, 0);
            btnBar.Controls.SetChildIndex(_btnBrowse, 1);

            _btnCopyReport = new RoundedButton { Text = "复制分析报告", Width = 130, Dock = DockStyle.Right, Outline = true, Enabled = false };
            _btnCopyReport.Click += (s, e) => CopyAnalysisReport();
            btnBar.Controls.Add(_btnCopyReport);

            var spacerR = new Panel { Dock = DockStyle.Right, Width = 10, BackColor = Color.Transparent };
            btnBar.Controls.Add(spacerR);

            _btnToPack = new RoundedButton { Text = "去打包 →", Width = 120, Dock = DockStyle.Right, Outline = true, Enabled = false };
            _btnToPack.Click += (s, e) => ShowPage(1);
            btnBar.Controls.Add(_btnToPack);

            _lblTarget = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Theme.TextMuted,
                Font = Theme.FontSmall,
                Text = "尚未选择文件"
            };
            btnBar.Controls.Add(_lblTarget);

            _pageAnalyze.Controls.Add(btnBar);
            _pageAnalyze.Controls.SetChildIndex(btnBar, 0);

            // ── 特征列表（填充剩余）
            _signalList = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.Transparent, Padding = new Padding(0, 8, 0, 0) };
            _pageAnalyze.Controls.Add(_signalList);
            _pageAnalyze.Controls.SetChildIndex(_signalList, 0);

            _content.Controls.Add(_pageAnalyze);
        }

        void DropZonePaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            Theme.EnableSmoothing(g);
            var r = new Rectangle(0, 0, _dropZone.Width - 1, _dropZone.Height - 1);

            bool armed = _dropZone.AllowDrop;
            Theme.FillRounded(g, r, 14, _installerPath.Length > 0 ? Theme.PrimaryLight : Color.White);

            using (var pen = new Pen(_installerPath.Length > 0 ? Theme.Primary : Color.FromArgb(206, 216, 232), 1.6f))
            {
                pen.DashStyle = DashStyle.Dash;
                pen.DashPattern = new float[] { 5f, 4f };
                using (var p = Theme.RoundedRect(r, 14)) g.DrawPath(pen, p);
            }

            string main = _installerPath.Length > 0
                ? Path.GetFileName(_installerPath)
                : "把安装包拖到这里";
            string sub = _installerPath.Length > 0
                ? "点击可重新选择 · 支持 exe / msi / msix"
                : "支持 .exe .msi .msix · 也可以点这里选择文件";

            using (var f = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold))
                TextRenderer.DrawText(g, main, f,
                    new Rectangle(0, 30, r.Width, 28), _installerPath.Length > 0 ? Theme.Primary : Theme.TextPrimary,
                    TextFormatFlags.HorizontalCenter);

            using (var f = Theme.FontSmall)
                TextRenderer.DrawText(g, sub, f,
                    new Rectangle(0, 62, r.Width, 20), Theme.TextMuted,
                    TextFormatFlags.HorizontalCenter);
        }

        void RingInfoPaint(object sender, PaintEventArgs e)
        {
            var p = (Panel)sender;
            var g = e.Graphics;
            Theme.EnableSmoothing(g);

            var a = _lastAnalysis;
            int y = 26;

            using (var f = Theme.FontH3)
                TextRenderer.DrawText(g, "便携可行性", f, new Point(0, y), Theme.TextPrimary);
            y += 26;

            string text = a == null ? "等待分析" : a.OneLine;
            using (var f = Theme.FontSmall)
            {
                var r = new Rectangle(0, y, p.Width - 8, 54);
                TextRenderer.DrawText(g, text, f, r, Theme.TextSecondary,
                    TextFormatFlags.WordBreak | TextFormatFlags.Top);
            }
        }

        void VerdictPaint(object sender, PaintEventArgs e)
        {
            var card = (CardPanel)sender;
            var g = e.Graphics;
            Theme.EnableSmoothing(g);

            var a = _lastAnalysis;
            Color c = a == null ? Theme.TextMuted
                : a.Verdict == Verdict.Portable ? Theme.Success
                : a.Verdict == Verdict.PortableWithReg ? Theme.Primary
                : a.Verdict == Verdict.Risky ? Theme.Warning
                : Theme.Danger;

            var bar = new Rectangle(0, 14, 4, card.Height - 28);
            using (var b = new SolidBrush(c))
                using (var pth = Theme.RoundedRect(bar, 2)) g.FillPath(b, pth);

            string title = a == null ? "还没分析"
                : a.Verdict == Verdict.Portable ? "适合做便携版"
                : a.Verdict == Verdict.PortableWithReg ? "可以做，需要注册表补丁"
                : a.Verdict == Verdict.Risky ? "勉强能做，注意限制"
                : "不适合便携化";

            using (var f = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold))
                TextRenderer.DrawText(g, title, f, new Point(18, 12), c);

            string sub = a == null
                ? "拖入一个安装包开始分析。"
                : a.VerdictText + (a.Elapsed.TotalMilliseconds > 0 ? "　·　耗时 " + a.Elapsed.TotalSeconds.ToString("0.0") + "s" : "");
            using (var f = Theme.FontSmall)
                TextRenderer.DrawText(g, sub, f, new Point(20, 34), Theme.TextSecondary);
        }

        // ════════════════ 打包页 ════════════════

        void BuildPackPage()
        {
            _pagePack = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Visible = false };

            _packHeader = new PageHeader
            {
                Dock = DockStyle.Top,
                Title = "打包",
                Subtitle = "确认输出位置和选项，然后生成便携目录。"
            };
            _pagePack.Controls.Add(_packHeader);

            var optCard = new CardPanel { Dock = DockStyle.Top, Height = 196, Padding = new Padding(20, 16, 20, 16) };
            _pagePack.Controls.Add(optCard);

            var lbl1 = new Label { Text = "输出位置", Font = Theme.FontH3, ForeColor = Theme.TextPrimary, Location = new Point(20, 14), AutoSize = true };
            optCard.Controls.Add(lbl1);

            _txtOutDir = new TextBox
            {
                Location = new Point(20, 40),
                Width = optCard.Width - 200,
                Height = 30,
                Font = Theme.FontBody,
                BorderStyle = BorderStyle.FixedSingle,
                Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "便携化输出")
            };
            optCard.Controls.Add(_txtOutDir);

            _btnOutDir = new RoundedButton { Text = "浏览…", Location = new Point(optCard.Width - 150, 39), Width = 90, Height = 30, Outline = true };
            _btnOutDir.Click += (s, e) => PickOutDir();
            optCard.Controls.Add(_btnOutDir);

            var lbl2 = new Label { Text = "生成选项", Font = Theme.FontH3, ForeColor = Theme.TextPrimary, Location = new Point(20, 82), AutoSize = true };
            optCard.Controls.Add(lbl2);

            _chkUnpack = new CheckBox { Text = "自动解包安装包", Checked = true, Location = new Point(22, 108), AutoSize = true, ForeColor = Theme.TextSecondary, Font = Theme.FontBody };
            _chkReg = new CheckBox { Text = "生成注册表补丁", Checked = true, Location = new Point(182, 108), AutoSize = true, ForeColor = Theme.TextSecondary, Font = Theme.FontBody };
            _chkReadme = new CheckBox { Text = "生成使用说明", Checked = true, Location = new Point(342, 108), AutoSize = true, ForeColor = Theme.TextSecondary, Font = Theme.FontBody };
            optCard.Controls.Add(_chkUnpack);
            optCard.Controls.Add(_chkReg);
            optCard.Controls.Add(_chkReadme);

            _btnPack = new RoundedButton { Text = "开始生成", Location = new Point(20, 140), Width = 130, Height = 36 };
            _btnPack.Click += (s, e) => RunPack();
            optCard.Controls.Add(_btnPack);

            _btnOpenOut = new RoundedButton { Text = "打开输出目录", Location = new Point(162, 140), Width = 130, Height = 36, Outline = true, Enabled = false };
            _btnOpenOut.Click += (s, e) => OpenOutput();
            optCard.Controls.Add(_btnOpenOut);

            optCard.Resize += (s, e) =>
            {
                int w = optCard.ClientSize.Width - 200;
                if (w < 100) w = 100;
                if (_txtOutDir.Width != w) _txtOutDir.Width = w;
                int left = optCard.ClientSize.Width - 150;
                if (_btnOutDir.Left != left) _btnOutDir.Left = left;
            };

            _lblStatus = new Label
            {
                Dock = DockStyle.Top,
                Height = 30,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Theme.TextSecondary,
                Font = Theme.FontBody,
                Padding = new Padding(4, 0, 0, 0),
                Text = "等待开始"
            };
            _pagePack.Controls.Add(_lblStatus);

            _stepList = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.Transparent, Padding = new Padding(0, 6, 0, 0) };
            _pagePack.Controls.Add(_stepList);

            _pagePack.Controls.SetChildIndex(_stepList, 0);
            _pagePack.Controls.SetChildIndex(_lblStatus, 1);
            _pagePack.Controls.SetChildIndex(optCard, 2);
            _pagePack.Controls.SetChildIndex(_packHeader, 3);

            _content.Controls.Add(_pagePack);
        }

        // ════════════════ 日志 / 设置 ════════════════

        void BuildLogPage()
        {
            _pageLog = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Visible = false };

            var header = new PageHeader { Dock = DockStyle.Top, Title = "日志", Subtitle = "分析、解包、生成的完整记录。" };
            _pageLog.Controls.Add(header);

            var card = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(14), Margin = new Padding(0, 10, 0, 0) };
            _logBox = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                Font = Theme.FontMono,
                BackColor = Color.White,
                ForeColor = Theme.TextSecondary,
                WordWrap = false
            };
            card.Controls.Add(_logBox);
            _pageLog.Controls.Add(card);
            _pageLog.Controls.SetChildIndex(card, 0);

            _content.Controls.Add(_pageLog);
        }

        void BuildSettingsPage()
        {
            _pageSettings = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Visible = false };
            var header = new PageHeader { Dock = DockStyle.Top, Title = "设置", Subtitle = "工具位置与默认行为。" };
            _pageSettings.Controls.Add(header);

            var card = new CardPanel { Dock = DockStyle.Top, Height = 200, Padding = new Padding(20, 16, 20, 16) };
            var lbl = new Label
            {
                Dock = DockStyle.Fill,
                Font = Theme.FontBody,
                ForeColor = Theme.TextSecondary,
                Text =
                    "工具目录：bin\\（7za.exe、innoextract.exe）\r\n\r\n" +
                    "启动器模板：bin\\PortableLauncher.exe\r\n\r\n" +
                    "说明：\r\n" +
                    "· 所有分析均基于文件结构特征，不使用任何软件名白名单/黑名单。\r\n" +
                    "· 用户级注册表项由启动器事务处理，退出自动回滚，不污染系统。\r\n" +
                    "· 系统级（HKLM）项才会生成 .reg 补丁，需管理员导入。"
            };
            card.Controls.Add(lbl);
            _pageSettings.Controls.Add(card);
            _pageSettings.Controls.SetChildIndex(card, 0);

            _content.Controls.Add(_pageSettings);
        }

        // ════════════════ 交互 ════════════════

        void WireDrop(Control c)
        {
            c.AllowDrop = true;
            c.DragEnter += (s, e) =>
            {
                if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            c.DragDrop += (s, e) => HandleDrop(e);
        }

        void HandleDrop(DragEventArgs e)
        {
            try
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null || files.Length == 0) return;
                SetTarget(files[0]);
                ShowPage(0);
                RunAnalyze();
            }
            catch (Exception ex) { Log("拖入处理失败：" + ex.Message); }
        }

        void BrowseInstaller()
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择安装包";
                dlg.Filter = "安装包|*.exe;*.msi;*.msix;*.appx|所有文件|*.*";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    SetTarget(dlg.FileName);
                    RunAnalyze();
                }
            }
        }

        void SetTarget(string path)
        {
            _installerPath = path;
            _lblTarget.Text = path;
            _dropZone.Invalidate();
            _btnToPack.Enabled = false;
            _btnCopyReport.Enabled = false;
        }

        void PickOutDir()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择便携版输出位置";
                if (dlg.ShowDialog(this) == DialogResult.OK)
                    _txtOutDir.Text = dlg.SelectedPath;
            }
        }

        void OpenOutput()
        {
            if (_lastPack == null || !Directory.Exists(_lastPack.OutputDir)) return;
            try { System.Diagnostics.Process.Start("explorer.exe", "\"" + _lastPack.OutputDir + "\""); }
            catch (Exception ex) { Log("打开目录失败：" + ex.Message); }
        }

        // ════════════════ 复制分析报告 ════════════════

        void CopyAnalysisReport()
        {
            if (_lastAnalysis == null) return;

            try
            {
                string report = AnalysisReport.Build(_lastAnalysis, _installerPath);
                Clipboard.SetText(report);

                // 按钮短暂反馈，避免用户怀疑"到底复制没复制"
                _btnCopyReport.Text = "已复制 ✓";
                if (_copyFeedbackTimer == null)
                {
                    _copyFeedbackTimer = new System.Windows.Forms.Timer { Interval = 1600 };
                    _copyFeedbackTimer.Tick += (s, e) =>
                    {
                        _btnCopyReport.Text = "复制分析报告";
                        _copyFeedbackTimer.Stop();
                    };
                }
                _copyFeedbackTimer.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "复制失败：" + ex.Message, "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ════════════════ 执行分析 ════════════════

        async void RunAnalyze()
        {
            if (string.IsNullOrEmpty(_installerPath) || !File.Exists(_installerPath))
            {
                MessageBox.Show(this, "请先选择或拖入一个安装包。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _btnAnalyze.Enabled = false;
            _btnAnalyze.Text = "分析中…";
            _signalList.Controls.Clear();
            _logBox.Clear();
            Log("开始分析：" + _installerPath);

            try
            {
                var path = _installerPath;
                var result = await Task.Run(() =>
                    Analyzer.Analyzer.Analyze(path, m => { }));

                _lastAnalysis = result;
                RenderAnalysis(result);
                _btnToPack.Enabled = true;
                _btnCopyReport.Enabled = true;

                Log("");
                Log("── 分析结果 ──");
                Log("类型：" + result.InstallerType + "（置信度 " + result.Confidence + "%）");
                Log("评分：" + result.Score + "/100");
                Log("结论：" + result.VerdictText);
                Log("说明：" + result.OneLine);
                if (result.Signals.Count > 0)
                {
                    Log("");
                    Log("── 检测到的特征 ──");
                    foreach (var s in result.Signals)
                        Log("[" + SevText(s.Severity) + "] " + s.Title + "　" + s.Detail);
                }
                if (result.MainExeCandidates.Count > 0)
                {
                    Log("");
                    Log("── 疑似主程序 ──");
                    foreach (var e in result.MainExeCandidates.Take(6)) Log("  " + e);
                }
            }
            catch (Exception ex)
            {
                Log("分析失败：" + ex);
                MessageBox.Show(this, "分析出错：" + ex.Message, "错误",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _btnAnalyze.Enabled = true;
                _btnAnalyze.Text = "开始分析";
            }
        }

        void RenderAnalysis(AnalysisResult a)
        {
            // 必须先同步，否则结论条和环形图旁的说明仍停留在"等待分析"
            _lastAnalysis = a;

            _cardType.Value = a.InstallerType;
            _cardType.Sub = "置信度 " + a.Confidence + "%";
            _cardType.SubIsGood = a.Confidence >= 70;

            _cardSignals.Value = a.Signals.Count.ToString();

            int blocker = a.Signals.Count(s => s.Severity == Severity.Blocker);
            int severe = a.Signals.Count(s => s.Severity == Severity.Severe);
            if (blocker > 0) { _cardSignals.Sub = blocker + " 项阻断"; _cardSignals.SubIsGood = false; }
            else if (severe > 0) { _cardSignals.Sub = severe + " 项严重"; _cardSignals.SubIsGood = false; }
            else { _cardSignals.Sub = "无阻断项"; _cardSignals.SubIsGood = true; }

            _ring.Score = a.Score;
            _ring.HasScore = !a.NotAnalyzed && !a.IsError;
            _ring.Caption = _ring.HasScore ? "总分 100" : "未分析";
            _ring.Invalidate();

            _dropZone.Invalidate();
            Invalidate(true);      // 让结论条、环形图说明、指标卡一起重绘
            Refresh();

            RenderSignals(a);
        }

        void RenderSignals(AnalysisResult a)
        {
            _signalList.SuspendLayout();
            _signalList.Controls.Clear();

            if (a.Signals.Count == 0)
            {
                var card = new CardPanel { Dock = DockStyle.Top, Height = 84, Padding = new Padding(20) };
                var lbl = new Label
                {
                    Dock = DockStyle.Fill,
                    Font = Theme.FontBody,
                    ForeColor = Theme.TextSecondary,
                    Text = a.NotAnalyzed
                        ? "这个文件的结构无法解析，判断不了。可以直接去「打包」页试着解包看看。"
                        : "没有检测到明显的系统集成特征。这类程序通常可以直接做成便携版。"
                };
                card.Controls.Add(lbl);
                _signalList.Controls.Add(card);
                _signalList.ResumeLayout();
                return;
            }

            // 按严重度倒序渲染
            var ordered = a.Signals.OrderByDescending(s => (int)s.Severity).ToList();
            for (int i = ordered.Count - 1; i >= 0; i--)
            {
                var s = ordered[i];

                // CardPanel 自绘背景，对 Fill 子控件的布局不可靠。
                // 用 TableLayoutPanel 显式分行，保证标题/详情/徽标都能拿到高度。
                var card = new CardPanel { Dock = DockStyle.Top, Height = 104, Padding = new Padding(18, 12, 18, 12) };

                var grid = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 2,
                    RowCount = 2,
                    BackColor = Color.White,
                    Margin = new Padding(0)
                };
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 64));
                grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
                grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

                var title = new Label
                {
                    Text = s.Title,
                    Font = Theme.FontH3,
                    ForeColor = Theme.TextPrimary,
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleLeft,
                    Margin = new Padding(0)
                };
                grid.Controls.Add(title, 0, 0);

                var pill = new Pill
                {
                    Text = SevText(s.Severity),
                    Dock = DockStyle.Fill,
                    Margin = new Padding(6, 1, 0, 3)
                };
                pill.FillColor = SevBg(s.Severity);
                pill.ForeColorCustom = SevFg(s.Severity);
                grid.Controls.Add(pill, 1, 0);

                var detail = new Label
                {
                    Text = s.Detail + (s.Advice.Length > 0 ? "\n建议：" + s.Advice : ""),
                    Font = Theme.FontSmall,
                    ForeColor = Theme.TextSecondary,
                    Dock = DockStyle.Fill,
                    AutoSize = false,
                    Margin = new Padding(0)
                };
                grid.Controls.Add(detail, 0, 1);
                grid.SetColumnSpan(detail, 2);

                card.Controls.Add(grid);

                _signalList.Controls.Add(card);
                _signalList.Controls.SetChildIndex(card, 0);
            }

            _signalList.ResumeLayout();
        }

        static string SevText(Severity s)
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

        static Color SevFg(Severity s)
        {
            switch (s)
            {
                case Severity.Blocker: return Theme.Danger;
                case Severity.Severe: return Theme.Warning;
                case Severity.Moderate: return Theme.Info;
                default: return Theme.TextSecondary;
            }
        }

        static Color SevBg(Severity s)
        {
            switch (s)
            {
                case Severity.Blocker: return Theme.DangerLight;
                case Severity.Severe: return Theme.WarningLight;
                case Severity.Moderate: return Theme.InfoLight;
                default: return Color.FromArgb(243, 246, 251);
            }
        }

        // ════════════════ 执行打包 ════════════════

        async void RunPack()
        {
            if (string.IsNullOrEmpty(_installerPath) || !File.Exists(_installerPath))
            {
                MessageBox.Show(this, "请先在「分析」页选择安装包。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                ShowPage(0);
                return;
            }

            string toolDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bin");
            string template = Path.Combine(toolDir, "PortableLauncher.exe");

            if (!File.Exists(template))
            {
                MessageBox.Show(this,
                    "找不到启动器模板：\n" + template + "\n\n请确认 bin 目录完整。",
                    "缺少组件", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _btnPack.Enabled = false;
            _btnPack.Text = "生成中…";
            _lblStatus.Text = "正在生成…";
            _stepList.Controls.Clear();

            var opt = new PackOptions
            {
                InstallerPath = _installerPath,
                OutputRoot = _txtOutDir.Text,
                AppName = Path.GetFileNameWithoutExtension(_installerPath),
                DoUnpack = _chkUnpack.Checked,
                GenerateReg = _chkReg.Checked,
                GenerateReadme = _chkReadme.Checked
            };

            try
            {
                var steps = new List<string>();
                var engine = new PackerEngine(toolDir, template, m =>
                {
                    steps.Add(m);
                });

                var res = await Task.Run(() => engine.Run(opt));
                _lastPack = res;

                RenderSteps(steps);
                foreach (var line in steps) Log("  " + line);

                if (res.Success)
                {
                    _lblStatus.Text = "✓ 完成：" + res.OutputDir;
                    _lblStatus.ForeColor = Theme.Success;
                    _btnOpenOut.Enabled = true;
                    Log("");
                    Log("✓ 打包完成：" + res.OutputDir);
                    Log("  生成文件 " + res.GeneratedFiles.Count + " 个");
                }
                else
                {
                    _lblStatus.Text = "✗ 失败：" + res.Error;
                    _lblStatus.ForeColor = Theme.Danger;
                    Log("");
                    Log("✗ 打包失败：" + res.Error);
                    foreach (var w in res.Warnings) Log("  提示：" + w);
                }
            }
            catch (Exception ex)
            {
                _lblStatus.Text = "✗ 异常：" + ex.Message;
                _lblStatus.ForeColor = Theme.Danger;
                Log("异常：" + ex);
            }
            finally
            {
                _btnPack.Enabled = true;
                _btnPack.Text = "开始生成";
            }
        }

        void RenderSteps(List<string> steps)
        {
            _stepList.SuspendLayout();
            _stepList.Controls.Clear();

            var card = new CardPanel { Dock = DockStyle.Top, Height = Math.Max(120, steps.Count * 22 + 40), Padding = new Padding(18, 14, 18, 14) };
            var box = new RichTextBox
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                Font = Theme.FontMono,
                BackColor = Color.White,
                ForeColor = Theme.TextSecondary,
                ReadOnly = true
            };
            foreach (var s in steps)
            {
                box.SelectionColor = s.StartsWith("    ✓") ? Theme.Success
                    : s.StartsWith("    ✗") ? Theme.Danger
                    : s.StartsWith("[") ? Theme.Primary
                    : Theme.TextSecondary;
                box.AppendText(s + "\n");
            }
            card.Controls.Add(box);
            _stepList.Controls.Add(card);

            _stepList.ResumeLayout();
        }

        // ════════════════ 日志 ════════════════

        void Log(string msg)
        {
            if (_logBox == null) return;
            if (_logBox.TextLength > 200000) _logBox.Clear();
            _logBox.AppendText(msg + "\n");
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }
    }
}
