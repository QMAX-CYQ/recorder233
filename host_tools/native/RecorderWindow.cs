using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RecorderViewer
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var form = new RecorderWindow())
            {
                if (args.Length > 0) form.Shown += async delegate { await form.LoadLogAsync(args); };
                Application.Run(form);
            }
        }
    }

    internal sealed class RecorderWindow : Form
    {
        private readonly Button open = new Button { Text = "打开 TXT", AutoSize = true };
        private readonly Button export = new Button { Text = "导出波形 CSV", AutoSize = true, Enabled = false };
        private readonly Button fit = new Button { Text = "复位视图", AutoSize = true };
        private readonly Button clear = new Button { Text = "清除标记", AutoSize = true };
        private readonly ComboBox axis = new ComboBox { Width = 118, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly ComboBox segment = new ComboBox { Width = 98, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly Label filename = new Label { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Label readout = new Label { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Label status = new Label { AutoEllipsis = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        private readonly TabControl tabs = new TabControl { Dock = DockStyle.Fill };
        private readonly TabPage waveTab = new TabPage("波形");
        private readonly TabPage ordinaryTab = new TabPage("普通日志");
        private readonly TabPage snapshotTab = new TabPage("模块快照");
        private readonly SnapshotView snapshots;
        private readonly RichTextBox ordinary = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true,
            WordWrap = false, DetectUrls = false, HideSelection = false, BorderStyle = BorderStyle.None };
        private readonly CheckBox allChannels = new CheckBox { Text = "ALL", AutoSize = true,
            AutoCheck = false, ThreeState = true, Enabled = false };
        private readonly CheckBox errors = new CheckBox { Text = "Error", Checked = true, AutoSize = true };
        private readonly CheckBox warnings = new CheckBox { Text = "Warning", Checked = true, AutoSize = true };
        private readonly CheckBox infos = new CheckBox { Text = "Info", Checked = true, AutoSize = true };
        private readonly TextBox logKeyword = new TextBox { Width = 164, AccessibleName = "日志筛选关键词" };

        private readonly RowStyle findRow = new RowStyle(SizeType.Absolute, 0);
        private readonly FlowLayoutPanel findBar = new FlowLayoutPanel { Dock = DockStyle.Fill,
            Visible = false, WrapContents = false, Margin = Padding.Empty };
        private readonly Label findLabel = ToolbarLabel("查找通道");
        private readonly TextBox findText = new TextBox { Width = 176, AccessibleName = "查找内容" };
        private readonly Button findPrevious = new Button { Text = "上一个", AutoSize = true, Enabled = false };
        private readonly Button findNext = new Button { Text = "下一个", AutoSize = true, Enabled = false };
        private readonly Button findClose = new Button { Text = "关闭", AutoSize = true };
        private readonly Label findResult = ToolbarLabel("");
        private readonly List<int> logMatches = new List<int>();
        private readonly List<CheckBox> channelMatches = new List<CheckBox>();
        private CheckBox highlightedChannel;
        private int findIndex = -1;
        private readonly FlowLayoutPanel channels = new FlowLayoutPanel { Dock = DockStyle.Fill,
            AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        internal readonly WavePlot Plot = new WavePlot { Dock = DockStyle.Fill, Margin = Padding.Empty };
        internal LogData Data { get; private set; }

        private int loadVersion;
        private bool updating;

        internal RecorderWindow()
        {
            Text = "Recorder 日志工作台";
            Font = new Font("Microsoft YaHei UI", 9F);
            ClientSize = new Size(1040, 650);
            MinimumSize = new Size(690, 440);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(241, 245, 249);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12),
                ColumnCount = 1, RowCount = 4 };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            layout.RowStyles.Add(findRow);
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
            Controls.Add(layout);

            var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.Controls.Add(open, 0, 0);
            header.Controls.Add(export, 1, 0);
            filename.Text = "可选择或拖入多个 TXT 日志";
            header.Controls.Add(filename, 2, 0);
            layout.Controls.Add(header, 0, 0);
            findBar.Controls.AddRange(new Control[] { findLabel, findText, findPrevious, findNext, findClose, findResult });
            layout.Controls.Add(findBar, 0, 1);
            layout.Controls.Add(tabs, 0, 2);
            status.Text = "等待导入日志";
            layout.Controls.Add(status, 0, 3);

            tabs.TabPages.Add(waveTab);
            tabs.TabPages.Add(ordinaryTab);
            tabs.TabPages.Add(snapshotTab);
            snapshots = new SnapshotView(EnableDrop);
            snapshotTab.Controls.Add(snapshots);
            Shown += async delegate
            {
                var firmware = await Task.Run(() => FirmwareAnalysis.Load(AppDomain.CurrentDomain.BaseDirectory));
                if (!IsDisposed) snapshots.SetFirmware(firmware);
            };
            var waveLayout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(5),
                ColumnCount = 2, RowCount = 3 };
            waveLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 164));
            waveLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            waveLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
            waveLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            waveLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            waveLayout.BackColor = WavePlot.PanelColor;
            waveLayout.ForeColor = WavePlot.TextColor;
            channels.BackColor = WavePlot.CanvasColor;
            foreach (var button in new[] { fit, clear })
            {
                button.FlatStyle = FlatStyle.Flat;
                button.BackColor = WavePlot.CanvasColor;
                button.ForeColor = WavePlot.TextColor;
            }
            foreach (var combo in new[] { axis, segment })
            {
                combo.FlatStyle = FlatStyle.Flat;
                combo.BackColor = WavePlot.CanvasColor;
                combo.ForeColor = WavePlot.TextColor;
            }
            waveTab.Controls.Add(waveLayout);
            var channelTitle = new Label { Text = "通道", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft };
            var channelHeader = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty,
                ColumnCount = 2, RowCount = 1 };
            channelHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            channelHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            allChannels.Anchor = AnchorStyles.Left;
            channelHeader.Controls.Add(channelTitle, 0, 0);
            channelHeader.Controls.Add(allChannels, 1, 0);
            waveLayout.Controls.Add(channelHeader, 0, 0);
            waveLayout.Controls.Add(channels, 0, 1);

            var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
            toolbar.Controls.AddRange(new Control[] { ToolbarLabel("横轴"), axis, ToolbarLabel("记录段"), segment, fit, clear });
            waveLayout.Controls.Add(toolbar, 1, 0);
            waveLayout.Controls.Add(Plot, 1, 1);
            readout.Text = WavePlot.Hint;
            waveLayout.Controls.Add(readout, 0, 2);
            waveLayout.SetColumnSpan(readout, 2);

            ordinary.Font = new Font("Consolas", 9.5F);
            ordinaryTab.Padding = new Padding(8);
            var ordinaryLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
            ordinaryLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            ordinaryLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var filters = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
            filters.Controls.AddRange(new Control[] { ToolbarLabel("日志级别"), errors, warnings, infos,
                ToolbarLabel("关键词"), logKeyword });
            ordinaryLayout.Controls.Add(filters, 0, 0);
            ordinaryLayout.Controls.Add(ordinary, 0, 1);
            ordinaryTab.Controls.Add(ordinaryLayout);
            axis.Items.Add("采样 tick");
            axis.Items.Add("估算时间");
            axis.SelectedIndex = 0;
            axis.Enabled = false;
            segment.Items.Add("全部");
            segment.SelectedIndex = 0;

            open.Click += async delegate
            {
                using (var dialog = new OpenFileDialog { Filter = "日志 TXT (*.txt)|*.txt|所有文件 (*.*)|*.*", Multiselect = true })
                    if (dialog.ShowDialog(this) == DialogResult.OK) await LoadLogAsync(dialog.FileNames);
            };
            export.Click += delegate { ExportCsv(); };
            fit.Click += delegate { Plot.ResetView(); };
            clear.Click += delegate { Plot.ClearMarks(); };
            axis.SelectedIndexChanged += delegate { UpdateCurves(); };
            segment.SelectedIndexChanged += delegate { UpdateCurves(); };
            Plot.ReadoutChanged += text => readout.Text = text;
            allChannels.Click += delegate { ToggleAllChannels(); };
            foreach (var filter in new[] { errors, warnings, infos })
                filter.CheckedChanged += delegate { RefreshOrdinary(); };
            logKeyword.TextChanged += delegate { RefreshOrdinary(); };
            findText.TextChanged += delegate { RunFind(); };
            findPrevious.Click += delegate { ShowFindMatch(findIndex - 1); };
            findNext.Click += delegate { ShowFindMatch(findIndex + 1); };
            findClose.Click += delegate { CloseFind(); };
            tabs.SelectedIndexChanged += delegate
            {
                if (tabs.SelectedTab == snapshotTab && findBar.Visible) CloseFind();
                else RunFind();
            };

            foreach (var control in new Control[] { this, tabs, waveTab, ordinaryTab, Plot, ordinary, channels })
                EnableDrop(control);
        }

        private static Label ToolbarLabel(string text)
        {
            return new Label { Text = text, AutoSize = true, Margin = new Padding(3, 7, 0, 0) };
        }

        private void EnableDrop(Control control)
        {
            control.AllowDrop = true;
            control.DragEnter += delegate(object sender, DragEventArgs args)
            {
                if (args.Data.GetDataPresent(DataFormats.FileDrop)) args.Effect = DragDropEffects.Copy;
            };
            control.DragDrop += async delegate(object sender, DragEventArgs args)
            {
                var paths = args.Data.GetData(DataFormats.FileDrop) as string[];
                if (paths != null && paths.Length > 0) await LoadLogAsync(paths);
            };
        }

        internal async Task LoadLogAsync(params string[] paths)
        {
            int version = ++loadVersion;
            status.Text = "正在读取 " + paths.Length + " 个日志文件";
            try
            {
                LogData result = await Task.Run(() => LogData.Read(paths));
                if (version != loadVersion || IsDisposed) return;
                Data = result;
                snapshots.SetRecords(result.Snapshots);
                snapshotTab.Text = "模块快照 (" + result.Snapshots.Count + ")";

                updating = true;
                try
                {
                    var sources = result.SourcePaths;
                    filename.Text = sources.Length == 1 ? Path.GetFileName(sources[0]) :
                        Path.GetFileName(sources[0]) + " → " + Path.GetFileName(sources[sources.Length - 1]) +
                        "（" + sources.Length + " 个文件）";
                    ClearFindHighlight();
                    waveTab.Text = "波形 (" + result.Channels.Count + ")";

                    export.Enabled = result.Samples.Count > 0;
                    axis.Enabled = result.HasClock;
                    axis.SelectedIndex = result.HasClock ? 1 : 0;
                    segment.Items.Clear();
                    segment.Items.Add("全部");
                    foreach (var recording in result.Recordings) segment.Items.Add("第 " + recording.Id + " 段");
                    segment.SelectedIndex = 0;
                    channels.SuspendLayout();
                    while (channels.Controls.Count != 0) channels.Controls[0].Dispose();
                    foreach (var channel in result.Channels)
                    {
                        var check = new CheckBox { Text = channel.ToString(), AutoEllipsis = true, Checked = true,
                            Width = channels.ClientSize.Width - 18, Height = 25, Tag = channel,
                            ForeColor = WavePlot.Palette[channel.Id % WavePlot.Palette.Length] };
                        check.CheckedChanged += delegate
                        {
                            if (updating) return;
                            SyncAllChannels();
                            UpdateCurves(preserveView: true);
                        };
                        channels.Controls.Add(check);
                    }
                    channels.ResumeLayout();
                }
                finally { updating = false; }
                SyncAllChannels();
                RefreshOrdinary();
                tabs.SelectedTab = result.Samples.Count > 0 ? waveTab : ordinaryTab;
                UpdateCurves();
                RunFind();
                status.Text = result.SourcePaths.Length + " 个文件 · " + result.Samples.Count + " 个采样点 · " +
                    result.Recordings.Count + " 个记录段 · " +
                    result.OrdinaryCount + " 行普通日志" + (result.HasClock ? " · 绝对时间由 RTC 与 tick 估算" : "") +
                    (result.InvalidWaveCount > 0 ? " · " + result.InvalidWaveCount + " 行无法解析的 WAVE 已保留" : "");
            }
            catch (Exception error)
            {
                if (version == loadVersion && !IsDisposed) status.Text = "读取失败：" + error.Message;
            }
        }

        private void SyncAllChannels()
        {
            int count = channels.Controls.Count;
            int selected = channels.Controls.OfType<CheckBox>().Count(check => check.Checked);
            allChannels.Enabled = count > 0;
            allChannels.CheckState = selected == 0 ? CheckState.Unchecked :
                selected == count ? CheckState.Checked : CheckState.Indeterminate;
        }

        private void ToggleAllChannels()
        {
            bool checkAll = allChannels.CheckState != CheckState.Checked;
            updating = true;
            try
            {
                foreach (var check in channels.Controls.OfType<CheckBox>()) check.Checked = checkAll;
            }
            finally { updating = false; }
            SyncAllChannels();
            UpdateCurves(preserveView: true);
        }

        private void RefreshOrdinary()
        {
            if (updating || Data == null) return;
            LogLevel levels = 0;
            if (errors.Checked) levels |= LogLevel.Error;
            if (warnings.Checked) levels |= LogLevel.Warning;
            if (infos.Checked) levels |= LogLevel.Info;
            int count;
            ordinary.Text = Data.FilterOrdinary(levels, logKeyword.Text, out count);
            ordinaryTab.Text = "普通日志 (" + count + ")";
            if (tabs.SelectedTab == ordinaryTab) RunFind();
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.F) && tabs.SelectedTab != snapshotTab)
            {
                findRow.Height = 36;
                findBar.Visible = true;
                findText.Focus();
                findText.SelectAll();
                RunFind();
                return true;
            }
            if (findBar.Visible && keyData == Keys.Escape)
            {
                CloseFind();
                return true;
            }
            if (findBar.Visible && findText.Focused &&
                (keyData == Keys.Enter || keyData == (Keys.Shift | Keys.Enter)))
            {
                ShowFindMatch(findIndex + (keyData == Keys.Enter ? 1 : -1));
                return true;
            }
            return base.ProcessCmdKey(ref message, keyData);
        }

        private void ClearFindHighlight()
        {
            if (highlightedChannel != null)
            {
                highlightedChannel.BackColor = Color.Transparent;
                highlightedChannel = null;
            }
            if (ordinary.SelectionLength > 0 && findIndex >= 0 && tabs.SelectedTab == ordinaryTab)
                ordinary.SelectionLength = 0;
        }

        private void CloseFind()
        {
            ClearFindHighlight();
            logMatches.Clear();
            channelMatches.Clear();
            findIndex = -1;
            findBar.Visible = false;
            findRow.Height = 0;
            if (tabs.SelectedTab == waveTab) Plot.Focus();
            else if (tabs.SelectedTab == ordinaryTab) ordinary.Focus();
        }

        private void RunFind()
        {
            if (!findBar.Visible || updating) return;
            ClearFindHighlight();
            logMatches.Clear();
            channelMatches.Clear();
            findIndex = -1;
            bool wave = tabs.SelectedTab == waveTab;
            findLabel.Text = wave ? "查找通道" : "查找日志";
            var query = findText.Text;
            if (query.Length > 0)
            {
                if (wave)
                {
                    foreach (var box in channels.Controls.OfType<CheckBox>())
                    {
                        var channel = (Channel)box.Tag;
                        if (channel.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                            channelMatches.Add(box);
                    }
                }
                else
                {
                    var text = ordinary.Text;
                    int start = 0;
                    while (start < text.Length)
                    {
                        int index = text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase);
                        if (index < 0) break;
                        logMatches.Add(index);
                        start = index + query.Length;
                    }
                }
            }
            ShowFindMatch(0);
        }

        private void ShowFindMatch(int index)
        {
            bool wave = tabs.SelectedTab == waveTab;
            int count = wave ? channelMatches.Count : logMatches.Count;
            findPrevious.Enabled = findNext.Enabled = count > 0;
            if (count == 0)
            {
                findResult.Text = findText.TextLength == 0 ? "" : "无匹配";
                return;
            }
            ClearFindHighlight();
            findIndex = (index + count) % count;
            if (wave)
            {
                highlightedChannel = channelMatches[findIndex];
                highlightedChannel.BackColor = Color.FromArgb(55, 70, 88);
                channels.ScrollControlIntoView(highlightedChannel);
            }
            else
            {
                ordinary.Select(logMatches[findIndex], findText.TextLength);
                ordinary.ScrollToCaret();
            }
            findResult.Text = (findIndex + 1) + " / " + count;
        }

        private void UpdateCurves(bool preserveView = false)
        {
            if (updating || Data == null) return;
            bool clock = Data.HasClock && axis.SelectedIndex == 1;
            int recording = segment.SelectedIndex;
            var curves = new List<Curve>();
            foreach (var check in channels.Controls.OfType<CheckBox>())
            {
                if (!check.Checked) continue;
                var channel = (Channel)check.Tag;
                foreach (var part in channel.Segments)
                {
                    if (recording > 0 && part.Key != recording) continue;
                    curves.Add(new Curve { Name = Data.Recordings.Count > 1
                            ? channel.Name + " · 第 " + part.Key + " 段" : channel.Name,
                        Color = WavePlot.Palette[channel.Id % WavePlot.Palette.Length], Samples = part.Value,
                        Offset = clock ? Data.Recordings[part.Key - 1].Anchor.Value - Data.ClockOrigin : 0 });
                }
            }
            Plot.SetCurves(curves, clock ? (long?)Data.ClockOrigin : null, preserveView);
        }

        private void ExportCsv()
        {
            if (Data == null || Data.Samples.Count == 0) return;
            if (!Data.HasClock)
            {
                MessageBox.Show(this, "有记录段缺少 RTC 时间戳，无法计算虚拟时间。", "导出波形 CSV",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var report = Data.CheckSequences();
            using (var dialog = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", DefaultExt = "csv",
                FileName = Path.GetFileNameWithoutExtension(Data.SourcePaths[0]) +
                    (Data.SourcePaths.Length == 1 ? "_wave.csv" : "_merged_wave.csv") })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    string destination = Path.GetFullPath(dialog.FileName);
                    if (Data.SourcePaths.Contains(destination, StringComparer.OrdinalIgnoreCase))
                        throw new IOException("请选择与原始日志不同的导出路径。");
                    Data.WriteCsv(dialog.FileName);
                    status.Text = "已导出 " + Data.Samples.Count + " 个波形点 · " + report.Summary +
                        " · 时间原点 " + Data.ClockOriginText;
                    if (!report.IsNormal)
                        MessageBox.Show(this, report.Summary + Environment.NewLine +
                            string.Join(Environment.NewLine, report.Examples) +
                            Environment.NewLine + "CSV 已保留日志中的有效采样。",
                            "采样序号校验", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                catch (Exception error) { status.Text = "导出失败：" + error.Message; }
            }
        }
    }
}
