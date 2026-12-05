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
                if (args.Length > 0) form.Shown += async delegate { await form.LoadLogAsync(args[0]); };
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
        private readonly RichTextBox ordinary = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true,
            WordWrap = false, DetectUrls = false, BorderStyle = BorderStyle.None };
        private readonly FlowLayoutPanel channels = new FlowLayoutPanel { Dock = DockStyle.Fill,
            AutoScroll = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        internal readonly WavePlot Plot = new WavePlot { Dock = DockStyle.Fill, Margin = Padding.Empty };
        internal LogData Data { get; private set; }
        private string sourcePath;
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
                ColumnCount = 1, RowCount = 3 };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
            Controls.Add(layout);

            var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1 };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.Controls.Add(open, 0, 0);
            header.Controls.Add(export, 1, 0);
            filename.Text = "可将 SD 卡日志拖入窗口";
            header.Controls.Add(filename, 2, 0);
            layout.Controls.Add(header, 0, 0);
            layout.Controls.Add(tabs, 0, 1);
            status.Text = "等待导入日志";
            layout.Controls.Add(status, 0, 2);

            tabs.TabPages.Add(waveTab);
            tabs.TabPages.Add(ordinaryTab);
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
            waveLayout.Controls.Add(channelTitle, 0, 0);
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
            ordinaryTab.Controls.Add(ordinary);
            axis.Items.Add("采样 tick");
            axis.Items.Add("估算时间");
            axis.SelectedIndex = 0;
            axis.Enabled = false;
            segment.Items.Add("全部");
            segment.SelectedIndex = 0;

            open.Click += async delegate
            {
                using (var dialog = new OpenFileDialog { Filter = "日志 TXT (*.txt)|*.txt|所有文件 (*.*)|*.*" })
                    if (dialog.ShowDialog(this) == DialogResult.OK) await LoadLogAsync(dialog.FileName);
            };
            export.Click += delegate { ExportCsv(); };
            fit.Click += delegate { Plot.ResetView(); };
            clear.Click += delegate { Plot.ClearMarks(); };
            axis.SelectedIndexChanged += delegate { UpdateCurves(); };
            segment.SelectedIndexChanged += delegate { UpdateCurves(); };
            Plot.ReadoutChanged += text => readout.Text = text;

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
                if (paths != null && paths.Length > 0) await LoadLogAsync(paths[0]);
            };
        }

        internal async Task LoadLogAsync(string path)
        {
            int version = ++loadVersion;
            status.Text = "正在读取 " + Path.GetFileName(path);
            try
            {
                LogData result = await Task.Run(() => LogData.Read(path));
                if (version != loadVersion || IsDisposed) return;
                Data = result;
                sourcePath = path;
                updating = true;
                try
                {
                    filename.Text = Path.GetFileName(path);
                    ordinary.Text = result.Ordinary;
                    waveTab.Text = "波形 (" + result.Channels.Count + ")";
                    ordinaryTab.Text = "普通日志 (" + result.OrdinaryCount + ")";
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
                        check.CheckedChanged += delegate { UpdateCurves(preserveView: true); };
                        channels.Controls.Add(check);
                    }
                    channels.ResumeLayout();
                }
                finally { updating = false; }
                tabs.SelectedTab = result.Samples.Count > 0 ? waveTab : ordinaryTab;
                UpdateCurves();
                status.Text = result.Samples.Count + " 个采样点 · " + result.Recordings.Count + " 个记录段 · " +
                    result.OrdinaryCount + " 行普通日志" + (result.HasClock ? " · 绝对时间由 RTC 与 tick 估算" : "") +
                    (result.InvalidWaveCount > 0 ? " · " + result.InvalidWaveCount + " 行无法解析的 WAVE 已保留" : "");
            }
            catch (Exception error)
            {
                if (version == loadVersion && !IsDisposed) status.Text = "读取失败：" + error.Message;
            }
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
                FileName = Path.GetFileNameWithoutExtension(sourcePath) + "_wave.csv" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(dialog.FileName), StringComparison.OrdinalIgnoreCase))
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
