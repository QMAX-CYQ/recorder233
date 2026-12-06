using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace RecorderViewer
{
    internal sealed class SnapshotView : UserControl
    {
        private readonly ComboBox groups = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
        private readonly TextBox configuration = new TextBox { Dock = DockStyle.Fill, ReadOnly = true,
            BorderStyle = BorderStyle.None, Margin = new Padding(4, 7, 4, 0), BackColor = SystemColors.Control };
        private readonly ListView records = Grid();
        private readonly ListView details = Grid();
        private List<SnapshotRecord> all = new List<SnapshotRecord>();
        private List<SnapshotRecord> filtered = new List<SnapshotRecord>();
        private FirmwareAnalysis firmware;
        private bool changingGroups;

        internal SnapshotView(Action<Control> enableDrop)
        {
            Dock = DockStyle.Fill;
            Padding = new Padding(6);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 33));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(layout);
            configuration.Text = "正在读取 firmware.json";
            layout.Controls.Add(configuration, 0, 0);
            layout.SetColumnSpan(configuration, 2);

            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
            bar.Controls.Add(new Label { Text = "模块", AutoSize = true, Margin = new Padding(3, 7, 2, 0) });
            bar.Controls.Add(groups);
            layout.Controls.Add(bar, 0, 1);
            layout.SetColumnSpan(bar, 2);

            records.Columns.Add("模块", 76);
            records.Columns.Add("时间", 116);
            records.Columns.Add("Tick / 分段", 98);
            records.Columns.Add("Seq / ID", 76);
            records.VirtualMode = true;
            records.RetrieveVirtualItem += delegate(object sender, RetrieveVirtualItemEventArgs args)
            {
                if (args.ItemIndex < 0 || args.ItemIndex >= filtered.Count)
                {
                    args.Item = new ListViewItem("");
                    return;
                }
                var item = filtered[args.ItemIndex];
                args.Item = new ListViewItem(new[] { item.Tag, item.Stamp, item.Tick, item.Sequence });
            };
            records.SelectedIndexChanged += delegate { ShowSelection(); };
            records.HandleCreated += delegate { records.BeginInvoke(new Action(SelectFirstRecord)); };
            layout.Controls.Add(records, 0, 2);

            details.Columns.Add("槽位", 52);
            details.Columns.Add("变量 / 寄存器", 230);
            details.Columns.Add("原始值", 92);
            details.Columns.Add("解析值", 170);
            layout.Controls.Add(details, 1, 2);
            groups.SelectedIndexChanged += delegate { if (!changingGroups) UpdateRecords(); };
            foreach (var control in new Control[] { this, layout, bar, groups, configuration, records, details })
                enableDrop(control);
        }

        private static ListView Grid()
        {
            return new ListView { Dock = DockStyle.Fill, View = View.Details, MultiSelect = false,
                FullRowSelect = true, GridLines = true, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable };
        }

        internal void SetFirmware(FirmwareAnalysis value)
        {
            firmware = value;
            configuration.Text = value.Status;
            configuration.SelectionStart = 0;
            ShowSelection();
        }

        internal void SetRecords(List<SnapshotRecord> data)
        {
            all = data;
            changingGroups = true;
            try
            {
                groups.Items.Clear();
                groups.Items.Add("全部");
                groups.Items.AddRange(all.Select(record => record.Tag).Distinct().ToArray());
                groups.SelectedIndex = 0;
                groups.Enabled = all.Count > 0;
            }
            finally { changingGroups = false; }
            UpdateRecords();
        }

        private void UpdateRecords()
        {
            records.SelectedIndices.Clear();
            filtered = groups.SelectedIndex <= 0 ? all :
                all.Where(record => record.Tag == (string)groups.SelectedItem).ToList();
            records.VirtualListSize = filtered.Count;
            records.Invalidate();
            SelectFirstRecord();
            ShowSelection();
        }

        private void SelectFirstRecord()
        {
            if (!records.IsDisposed && records.IsHandleCreated && filtered.Count > 0 && records.SelectedIndices.Count == 0)
                records.SelectedIndices.Add(0);
        }

        private void ShowSelection()
        {
            details.BeginUpdate();
            try
            {
                details.Items.Clear();
                if (filtered.Count == 0) return;
                int selected = records.SelectedIndices.Count == 0 ? 0 : records.SelectedIndices[0];
                if (selected >= filtered.Count) return;
                var record = filtered[selected];
                var fields = firmware == null || record.FaultFields != null ? null : firmware.FieldsFor(record);
                for (int index = 0; index < record.Values.Length; index++)
                {
                    uint raw = record.Values[index];
                    string name = record.FaultFields == null ? "" : record.FaultFields[index].ToUpperInvariant();
                    var field = fields == null ? null : fields[index];
                    if (field != null) name = field.Source;
                    string value = FormatValue(record, index, field);
                    details.Items.Add(new ListViewItem(new[] { record.FaultFields == null ? "w[" + index + "]" : "",
                        name, "0x" + raw.ToString("X8"), value }));
                }
            }
            finally { details.EndUpdate(); }
        }

        private string FormatValue(SnapshotRecord record, int index, SnapshotField field)
        {
            uint raw = record.Values[index];
            var invariant = CultureInfo.InvariantCulture;
            if (record.FaultFields != null)
            {
                string name = record.FaultFields[index];
                if (name != "pc" && name != "lr") return "";
                if (!record.HasValidStack) return "异常栈无效";
                if (name == "lr" && (raw & 0xff000000u) == 0xff000000u) return "异常返回码";
                if (firmware == null || firmware.Axf == null) return "";
                return firmware.Axf.Resolve(raw) ?? "无匹配函数";
            }
            if (field == null) return "";
            if (field.Float) return BitConverter.ToSingle(BitConverter.GetBytes(raw), 0).ToString("R", invariant);
            if (field.Source.EndsWith(".online", StringComparison.Ordinal) && raw <= 1)
                return raw == 1 ? "1（在线）" : "0（离线）";
            return raw <= int.MaxValue ? raw.ToString(invariant) :
                raw.ToString(invariant) + "（有符号 " + unchecked((int)raw).ToString(invariant) + "）";
        }
    }
}
