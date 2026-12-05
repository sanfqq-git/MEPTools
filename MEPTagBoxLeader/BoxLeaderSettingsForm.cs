using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Autodesk.Revit.DB;
using MEPTools.Shared;

using Form = System.Windows.Forms.Form;
using Point = System.Drawing.Point;
using Label = System.Windows.Forms.Label;
using ComboBox = System.Windows.Forms.ComboBox;
using NumericUpDown = System.Windows.Forms.NumericUpDown;
using Color = System.Drawing.Color;

namespace MEPTools.BoxLeader
{
    /// <summary>
    /// 方形引线设置窗体：框厚 W、两端留白 EQ、引线线样式。
    /// 写回 MEPTools.config 的 Leader.* 键，与 BoxLeaderCmd 读取的是同一批键。
    /// 线样式支持输入关键字实时过滤，避免长列表里翻找。
    /// </summary>
    public class BoxLeaderSettingsForm : SpaceSubmitForm
    {
        // 键名必须与 BoxLeaderCmd.K 保持一致
        private const string KeyW         = "Leader.W";
        private const string KeyEQ        = "Leader.EQ";
        private const string KeyLineStyle = "Leader.LineStyle";

        private const string DefaultStyleText = "(默认线样式)";

        private readonly Document _doc;

        /// <summary>当前项目全部 Projection 线样式名（过滤的完整数据源）。</summary>
        private readonly List<string> _allStyles = new List<string>();

        private NumericUpDown _nudW;
        private NumericUpDown _nudEq;
        private ComboBox _cboStyle;

        /// <summary>确定时解析出的最终线样式名，空串表示使用默认线样式。</summary>
        private string _resolvedStyle = string.Empty;

        /// <summary>重建下拉项时的重入保护。</summary>
        private bool _suppressFilter;

        private BoxLeaderSettingsForm(Document doc)
        {
            _doc = doc;
            BuildUi();
            LoadValues();
        }

        /// <summary>弹出设置窗体；点「确定」时写回配置并保存，返回 true。</summary>
        public static bool Show(Document doc)
        {
            using (var form = new BoxLeaderSettingsForm(doc))
            {
                var owner = new WindowWrapper(Autodesk.Windows.ComponentManager.ApplicationWindow);
                DialogResult dr = form.ShowDialog(owner);
                if (dr != DialogResult.OK) return false;

                form.SaveValues();
                return true;
            }
        }

        private class WindowWrapper : IWin32Window
        {
            public IntPtr Handle { get; }
            public WindowWrapper(IntPtr handle) { Handle = handle; }
        }

        // ======================= 界面 =======================

        private void BuildUi()
        {
            Text = "方形引线设置";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 9F);
            ClientSize = new Size(400, 252);

            Controls.Add(new Label { Text = "框厚 W（mm）：", Location = new Point(20, 24), AutoSize = true });
            _nudW = new NumericUpDown
            {
                Location = new Point(170, 21),
                Width = 210,
                Minimum = 1,
                Maximum = 5000,
                DecimalPlaces = 1,
                Increment = 5,
            };
            Controls.Add(_nudW);

            Controls.Add(new Label { Text = "两端留白 EQ（mm）：", Location = new Point(20, 62), AutoSize = true });
            _nudEq = new NumericUpDown
            {
                Location = new Point(170, 59),
                Width = 210,
                Minimum = 0,
                Maximum = 5000,
                DecimalPlaces = 1,
                Increment = 5,
            };
            Controls.Add(_nudEq);

            Controls.Add(new Label { Text = "引线线样式：", Location = new Point(20, 100), AutoSize = true });
            _cboStyle = new ComboBox
            {
                Location = new Point(170, 97),
                Width = 210,
                DropDownStyle = ComboBoxStyle.DropDown,   // 可输入，用于关键字过滤
                AutoCompleteMode = AutoCompleteMode.None, // 过滤逻辑自己实现，避免与自动补全打架
                MaxDropDownItems = 16,
            };
            _cboStyle.TextUpdate += CboStyle_TextUpdate;
            _cboStyle.KeyDown += CboStyle_KeyDown;
            Controls.Add(_cboStyle);

            var hint = new Label
            {
                Location = new Point(20, 136),
                Size = new Size(360, 58),
                ForeColor = Color.DimGray,
                Text = "框沿管线方向厚度固定为 W，垂直方向包住整组、两端各留 EQ。"
                     + "线样式可输入关键字筛选，留空即用默认详图线样式。",
            };
            Controls.Add(hint);

            var btnOk = new Button
            {
                Text = "确定",
                Location = new Point(200, 206),
                Width = 80,
                Height = 30,
            };
            btnOk.Click += BtnOk_Click;
            var btnCancel = new Button
            {
                Text = "取消",
                DialogResult = DialogResult.Cancel,
                Location = new Point(290, 206),
                Width = 80,
                Height = 30,
            };
            Controls.Add(btnOk);
            Controls.Add(btnCancel);

            AcceptButton = btnOk;
            CancelButton = btnCancel;
        }

        // ======================= 线样式：过滤 =======================

        private void CboStyle_TextUpdate(object sender, EventArgs e)
        {
            if (_suppressFilter) return;

            RebuildItems(_cboStyle.Text, true);

            // 下拉展开放在消息之后再设，避免输入时列表闪烁 / 光标跳动
            if (!_cboStyle.DroppedDown)
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || _cboStyle.IsDisposed) return;
                    if (!_cboStyle.DroppedDown) _cboStyle.DroppedDown = true;
                }));
        }

        private void CboStyle_KeyDown(object sender, KeyEventArgs e)
        {
            // 下拉已展开时按 Esc 只收起列表，不关窗体
            if (e.KeyCode == Keys.Escape && _cboStyle.DroppedDown)
            {
                _cboStyle.DroppedDown = false;
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        /// <summary>按关键字重建下拉项；keepText=true 时保留用户正在输入的文字与光标位置。</summary>
        private void RebuildItems(string filter, bool keepText)
        {
            string typed = keepText ? _cboStyle.Text : null;
            string key = filter ?? string.Empty;

            _suppressFilter = true;
            try
            {
                _cboStyle.BeginUpdate();
                try
                {
                    _cboStyle.Items.Clear();

                    if (key.Length == 0 ||
                        DefaultStyleText.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                        _cboStyle.Items.Add(DefaultStyleText);

                    foreach (string name in _allStyles)
                    {
                        if (key.Length == 0 ||
                            name.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                            _cboStyle.Items.Add(name);
                    }
                }
                finally
                {
                    _cboStyle.EndUpdate();
                }

                if (keepText && typed != null)
                {
                    _cboStyle.Text = typed;
                    _cboStyle.SelectionStart = typed.Length;
                    _cboStyle.SelectionLength = 0;
                }
            }
            finally
            {
                _suppressFilter = false;
            }
        }

        /// <summary>把输入框里的文字解析成实际线样式名；返回 false 表示无法唯一确定。</summary>
        private bool TryResolveStyle(out string style)
        {
            style = string.Empty;
            string text = (_cboStyle.Text ?? string.Empty).Trim();

            // 空 或 “(默认线样式)” 都表示走默认线样式
            if (text.Length == 0) return true;
            if (string.Equals(text, DefaultStyleText, StringComparison.OrdinalIgnoreCase)) return true;

            string exact = _allStyles.FirstOrDefault(
                s => string.Equals(s, text, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                style = exact;
                return true;
            }

            // 只有一个候选时直接采用（过滤到只剩一项的常见场景）
            List<string> fuzzy = _allStyles
                .Where(s => s.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();
            if (fuzzy.Count == 1)
            {
                style = fuzzy[0];
                return true;
            }

            return false;
        }

        // ======================= 读 =======================

        private void LoadValues()
        {
            double wMm = MEPConfig.GetDouble(KeyW, 50.0);
            double eqMm = MEPConfig.GetDouble(KeyEQ, 50.0);
            string style = (MEPConfig.GetString(KeyLineStyle, "") ?? string.Empty).Trim();

            _resolvedStyle = style;
            _nudW.Value = Clamp((decimal)wMm, _nudW);
            _nudEq.Value = Clamp((decimal)eqMm, _nudEq);

            LoadStyleNames();

            // 配置里的样式在当前项目不存在（换项目 / 样式已删）时补进候选，不静默丢弃
            if (style.Length > 0 &&
                !_allStyles.Any(s => string.Equals(s, style, StringComparison.OrdinalIgnoreCase)))
            {
                _allStyles.Add(style);
                _allStyles.Sort(StringComparer.OrdinalIgnoreCase);
            }

            RebuildItems(string.Empty, false);

            if (style.Length == 0)
                _cboStyle.SelectedIndex = 0;
            else
                _cboStyle.Text = style;
        }

        private void LoadStyleNames()
        {
            _allStyles.Clear();
            if (_doc == null) return;

            // 只取“线样式”本身：对象样式 → 线（OST_Lines）下的子类别。
            // 与 Revit 属性面板的 Line Style 下拉一致；
            // 不能用 OfClass(GraphicsStyle) 全量扫，那样会把墙、风管、文字、标注等
            // 各类型在对象样式里的投影样式也一起收进来，列表会混入大量无关项。
            try
            {
                Category lines = _doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                if (lines != null)
                {
                    foreach (Category sub in lines.SubCategories)
                    {
                        if (sub == null) continue;
                        string name = sub.Name;
                        if (!string.IsNullOrWhiteSpace(name)) _allStyles.Add(name.Trim());
                    }
                }
            }
            catch
            {
                _allStyles.Clear();
            }

            // 兜底：个别模板取不到子类别时，退回按 GraphicsStyle 扫描（原逻辑）
            if (_allStyles.Count == 0)
            {
                try
                {
                    _allStyles.AddRange(new FilteredElementCollector(_doc)
                        .OfClass(typeof(GraphicsStyle))
                        .Cast<GraphicsStyle>()
                        .Where(g => g.GraphicsStyleType == GraphicsStyleType.Projection)
                        .Select(g => g.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Select(n => n.Trim()));
                }
                catch
                {
                    _allStyles.Clear();
                }
            }

            List<string> ordered = _allStyles
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _allStyles.Clear();
            _allStyles.AddRange(ordered);
        }

        private static decimal Clamp(decimal v, NumericUpDown nud)
        {
            if (v < nud.Minimum) return nud.Minimum;
            if (v > nud.Maximum) return nud.Maximum;
            return v;
        }

        // ======================= 写 =======================

        private void BtnOk_Click(object sender, EventArgs e)
        {
            string style;
            if (!TryResolveStyle(out style))
            {
                MessageBox.Show(this,
                    "没有匹配「" + (_cboStyle.Text ?? string.Empty).Trim() + "」的线样式。\n"
                    + "请在下拉列表中选择一项，或清空后使用默认线样式。",
                    "方形引线设置",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);

                DialogResult = DialogResult.None;
                _cboStyle.Focus();
                _cboStyle.SelectAll();
                return;
            }

            _resolvedStyle = style;
            DialogResult = DialogResult.OK;
        }

        private void SaveValues()
        {
            MEPConfig.SetValue(KeyW, ((double)_nudW.Value).ToString("0.###", CultureInfo.InvariantCulture));
            MEPConfig.SetValue(KeyEQ, ((double)_nudEq.Value).ToString("0.###", CultureInfo.InvariantCulture));
            MEPConfig.SetValue(KeyLineStyle, _resolvedStyle ?? string.Empty);

            MEPConfig.Save();
        }

        // ======================= 空格键 =======================

        /// <summary>
        /// 线样式框处于编辑状态时，空格属于正常输入（线样式名普遍带空格），
        /// 不能像其它控件那样被当成“确定”。返回 false 交回控件自行处理。
        /// </summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Space && _cboStyle != null && _cboStyle.ContainsFocus)
                return false;

            return base.ProcessCmdKey(ref msg, keyData);
        }
    }
}