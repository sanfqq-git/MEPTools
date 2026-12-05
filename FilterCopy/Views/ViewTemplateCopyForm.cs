using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using MEPTools.FilterCopy.Models;
using MEPTools.FilterCopy.Services;
using RevitDoc = Autodesk.Revit.DB.Document;
using RevitElementId = Autodesk.Revit.DB.ElementId;
using RevitView = Autodesk.Revit.DB.View;
using WinForms = System.Windows.Forms;

namespace MEPTools.FilterCopy.Views
{
    /// <summary>
    /// 「从其它文档复制视图样板」窗体（纯 WinForms、代码构建、零 XAML）：
    /// 下拉框选来源（已打开文档 / 当前文档里的 RVT 链接）→ 列出该来源所有视图样板
    /// → 勾选 → 复制到当前文档；也可以只把选中行的过滤器写到当前视图。
    /// 链接未载入时只提示，不读样板。
    /// </summary>
    internal class ViewTemplateCopyForm : WinForms.Form
    {
        private const string HintDefault = "来源可以是已打开的文档，也可以是当前文档里的 RVT 链接（链接需已载入）；只搬样板本体 + 过滤器，不改现有视图绑定";

        private readonly ViewTemplateCopyService _service;
        private readonly RevitDoc _targetDoc;
        private readonly BindingList<ViewTemplateInfo> _binding = new BindingList<ViewTemplateInfo>();
        private readonly RevitElementId _activeViewId;

        private WinForms.ComboBox _cmbDoc;
        private WinForms.DataGridView _grid;
        private WinForms.Label _lblCount;
        private WinForms.Label _lblHint;
        private WinForms.Button _btnCopy;
        private WinForms.Button _btnFilterToView;
        private List<ViewTemplateInfo> _items;

        /// <summary>本次已成功复制的样板数量（供调用方提示）。</summary>
        public int CopiedCount { get; private set; }

        /// <summary>本次已写到当前视图的过滤器个数（供调用方提示）。</summary>
        public int FilterAppliedCount { get; private set; }

        public ViewTemplateCopyForm(RevitDoc targetDoc, RevitElementId activeViewId)
        {
            _targetDoc = targetDoc;
            _service = new ViewTemplateCopyService(targetDoc);
            _activeViewId = activeViewId;

            Text = "从其它文档复制视图样板";
            StartPosition = WinForms.FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            MaximizeBox = false;
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = WinForms.AutoScaleMode.Font;
            ClientSize = new Size(780, 540);
            MinimumSize = new Size(680, 420);

            BuildUi();
            LoadDocuments();
        }

        // ==================== 界面 ====================

        private void BuildUi()
        {
            var root = new WinForms.TableLayoutPanel
            {
                Dock = WinForms.DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                Padding = new WinForms.Padding(12)
            };
            root.ColumnStyles.Add(new WinForms.ColumnStyle(WinForms.SizeType.Percent, 100F));
            root.RowStyles.Add(new WinForms.RowStyle(WinForms.SizeType.AutoSize));
            root.RowStyles.Add(new WinForms.RowStyle(WinForms.SizeType.Absolute, 36F));
            root.RowStyles.Add(new WinForms.RowStyle(WinForms.SizeType.Percent, 100F));
            root.RowStyles.Add(new WinForms.RowStyle(WinForms.SizeType.AutoSize));

            // ① 源文档
            var docBar = new WinForms.FlowLayoutPanel
            {
                Dock = WinForms.DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Margin = new WinForms.Padding(0, 0, 0, 8)
            };

            docBar.Controls.Add(new WinForms.Label
            {
                Text = "源文档：",
                AutoSize = true,
                Margin = new WinForms.Padding(2, 8, 4, 0)
            });

            _cmbDoc = new WinForms.ComboBox
            {
                DropDownStyle = WinForms.ComboBoxStyle.DropDownList,
                Width = 380,
                DropDownWidth = 560,
                Margin = new WinForms.Padding(0, 4, 8, 0)
            };
            _cmbDoc.SelectedIndexChanged += (s, e) => LoadTemplates(SelectedDoc());
            docBar.Controls.Add(_cmbDoc);
            root.Controls.Add(docBar, 0, 0);

            // ② 来源提示（链接未载入时在这里换成下一步动作）
            _lblHint = new WinForms.Label
            {
                Text = HintDefault,
                AutoSize = false,
                Dock = WinForms.DockStyle.Fill,
                ForeColor = Color.DimGray,
                Margin = new WinForms.Padding(2, 0, 0, 8)
            };
            root.Controls.Add(_lblHint, 0, 1);

            // ③ 样板列表
            _grid = new WinForms.DataGridView
            {
                Dock = WinForms.DockStyle.Fill,
                AutoGenerateColumns = false,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                AllowUserToOrderColumns = false,
                RowHeadersVisible = false,
                BackgroundColor = Color.White,
                BorderStyle = WinForms.BorderStyle.FixedSingle,
                SelectionMode = WinForms.DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                GridColor = Color.FromArgb(228, 228, 228),
                ColumnHeadersHeightSizeMode = WinForms.DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                AutoSizeColumnsMode = WinForms.DataGridViewAutoSizeColumnsMode.Fill,
                EditMode = WinForms.DataGridViewEditMode.EditOnEnter,
                Margin = new WinForms.Padding(0)
            };

            _grid.Columns.Add(new WinForms.DataGridViewCheckBoxColumn
            {
                HeaderText = "复制",
                DataPropertyName = "IsSelected",
                Width = 52,
                AutoSizeMode = WinForms.DataGridViewAutoSizeColumnMode.None,
                FalseValue = false,
                TrueValue = true,
                SortMode = WinForms.DataGridViewColumnSortMode.NotSortable
            });
            _grid.Columns.Add(MakeColumn("样板名称", "TemplateName", 60));
            _grid.Columns.Add(MakeColumn("类型", "ViewTypeName", 20));
            _grid.Columns.Add(MakeColumn("过滤器数", "FilterCount", 18));

            _grid.DataSource = _binding;
            _grid.CurrentCellDirtyStateChanged += (s, e) =>
            {
                // 勾选框点一下立即提交，避免“点了勾但值没写回对象”
                if (_grid.IsCurrentCellDirty && _grid.CurrentCell is WinForms.DataGridViewCheckBoxCell)
                    _grid.CommitEdit(WinForms.DataGridViewDataErrorContexts.Commit);
            };
            _grid.CellValueChanged += (s, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex >= 0 &&
                    _grid.Columns[e.ColumnIndex] is WinForms.DataGridViewCheckBoxColumn)
                    UpdateCount();
            };
            root.Controls.Add(_grid, 0, 2);

            // ④ 底部
            var footer = new WinForms.TableLayoutPanel
            {
                Dock = WinForms.DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new WinForms.Padding(0, 10, 0, 0)
            };
            footer.ColumnStyles.Add(new WinForms.ColumnStyle(WinForms.SizeType.Percent, 100F));
            footer.ColumnStyles.Add(new WinForms.ColumnStyle(WinForms.SizeType.AutoSize));

            _lblCount = new WinForms.Label
            {
                Text = "共 0 个样板，已勾选 0 个",
                AutoSize = true,
                ForeColor = Color.DimGray,
                Margin = new WinForms.Padding(2, 10, 0, 0)
            };
            footer.Controls.Add(_lblCount, 0, 0);

            var buttons = new WinForms.FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = WinForms.AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                Anchor = WinForms.AnchorStyles.Right,
                Margin = new WinForms.Padding(0)
            };

            var btnAll = new WinForms.Button { Text = "全选", Width = 70, Height = 30, Margin = new WinForms.Padding(0, 0, 6, 0) };
            var btnNone = new WinForms.Button { Text = "全不选", Width = 70, Height = 30, Margin = new WinForms.Padding(0, 0, 6, 0) };
            _btnCopy = new WinForms.Button { Text = "复制到当前文档", Width = 130, Height = 30, Margin = new WinForms.Padding(0, 0, 6, 0) };
            _btnFilterToView = new WinForms.Button { Text = "复制视图过滤器到当前视图", Width = 190, Height = 30, Margin = new WinForms.Padding(0, 0, 6, 0) };
            var btnClose = new WinForms.Button { Text = "关闭", Width = 80, Height = 30, Margin = new WinForms.Padding(0) };

            btnAll.Click += (s, e) => SetSelection(true);
            btnNone.Click += (s, e) => SetSelection(false);
            _btnCopy.Click += BtnCopy_Click;
            _btnFilterToView.Click += BtnFilterToView_Click;
            btnClose.Click += (s, e) => { DialogResult = WinForms.DialogResult.Cancel; Close(); };

            buttons.Controls.Add(btnAll);
            buttons.Controls.Add(btnNone);
            buttons.Controls.Add(_btnCopy);
            buttons.Controls.Add(_btnFilterToView);
            buttons.Controls.Add(btnClose);
            footer.Controls.Add(buttons, 1, 0);
            root.Controls.Add(footer, 0, 3);

            Controls.Add(root);
            AcceptButton = _btnCopy;
        }

        private static WinForms.DataGridViewTextBoxColumn MakeColumn(string header, string property, int fillWeight)
        {
            return new WinForms.DataGridViewTextBoxColumn
            {
                HeaderText = header,
                DataPropertyName = property,
                FillWeight = fillWeight,
                ReadOnly = true,
                SortMode = WinForms.DataGridViewColumnSortMode.NotSortable
            };
        }

        // ==================== 数据 ====================

        private SourceDocumentItem SelectedSource()
        {
            return _cmbDoc == null ? null : _cmbDoc.SelectedItem as SourceDocumentItem;
        }

        private RevitDoc SelectedDoc()
        {
            var item = SelectedSource();
            return item == null ? null : item.Doc;
        }

        private void LoadDocuments()
        {
            _cmbDoc.Items.Clear();

            foreach (SourceDocumentItem item in _service.CollectSourceItems())
                _cmbDoc.Items.Add(item);

            if (_cmbDoc.Items.Count == 0)
            {
                _cmbDoc.Enabled = false;
                _btnCopy.Enabled = false;
                LoadTemplates(null);
                WinForms.MessageBox.Show(this,
                    "当前 Revit 会话里没有其它已打开的文档，当前文档里也没有 RVT 链接。\n" +
                    "请先打开样板来源文件（母版项目 / 标准图库），或在当前文档里链接来源文件后再执行。",
                    Text, WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Information);
                return;
            }

            _cmbDoc.SelectedIndex = 0;
        }

        private void LoadTemplates(RevitDoc sourceDoc)
        {
            _items = _service.CollectTemplates(sourceDoc);
            _btnCopy.Enabled = sourceDoc != null;

            _binding.RaiseListChangedEvents = false;
            _binding.Clear();
            foreach (ViewTemplateInfo t in _items) _binding.Add(t);
            _binding.RaiseListChangedEvents = true;
            _binding.ResetBindings();

            UpdateCount();
            UpdateSourceHint();
        }

        /// <summary>来源不可用（链接未载入）时把提示改成明确的下一步动作。</summary>
        private void UpdateSourceHint()
        {
            if (_lblHint == null) return;

            SourceDocumentItem item = SelectedSource();
            if (item != null && !item.IsAvailable)
            {
                _lblHint.Text = "该链接未载入，读不到它的样板：请先在「管理链接」里载入，再回到这里。";
                _lblHint.ForeColor = Color.OrangeRed;
            }
            else
            {
                _lblHint.Text = HintDefault;
                _lblHint.ForeColor = Color.DimGray;
            }
        }

        private void SetSelection(bool value)
        {
            if (_items == null) return;
            foreach (ViewTemplateInfo t in _items) t.IsSelected = value;
            _grid.Refresh();
            UpdateCount();
        }

        private void UpdateCount()
        {
            if (_lblCount == null) return;
            int total = _items == null ? 0 : _items.Count;
            int selected = _items == null ? 0 : _items.Count(t => t.IsSelected);
            _lblCount.Text = "共 " + total + " 个样板，已勾选 " + selected + " 个";
        }

        // ==================== 复制 ====================

        private void BtnCopy_Click(object sender, EventArgs e)
        {
            _grid.EndEdit();

            SourceDocumentItem source = SelectedSource();
            if (source == null || !source.IsAvailable)
            {
                WinForms.MessageBox.Show(this,
                    "当前选择的来源是未载入的链接，读不到它的样板。\n请先在「管理链接」里载入该链接，再回来复制。",
                    Text, WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
                return;
            }

            List<ViewTemplateInfo> selected = _items == null
                ? new List<ViewTemplateInfo>()
                : _items.Where(t => t.IsSelected).ToList();

            if (selected.Count == 0)
            {
                WinForms.MessageBox.Show(this, "请至少勾选一个视图样板。", Text,
                    WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
                return;
            }

            WinForms.Cursor previous = Cursor;
            Cursor = WinForms.Cursors.WaitCursor;
            try
            {
                var result = _service.CopyTemplates(selected);
                CopiedCount += result.SuccessCount;

                // 明细写进 MEPLogger，事后能复盘每个样板/过滤器发生了什么
                MEPTools.Shared.MEPLogger.Instance.AppendLine(
                    "复制视图样板：成功 " + result.SuccessCount + " 个，失败 " + result.FailCount + " 个。");
                foreach (string line in result.Log)
                    MEPTools.Shared.MEPLogger.Instance.AppendLine("  " + line);

                string detail = result.Log.Count == 0
                    ? string.Empty
                    : Environment.NewLine + string.Join(Environment.NewLine, result.Log.Take(12).ToArray());

                WinForms.MessageBox.Show(this,
                    "已复制 " + result.SuccessCount + " 个视图样板到当前文档，失败 " + result.FailCount + " 个。" + detail,
                    Text, WinForms.MessageBoxButtons.OK,
                    result.SuccessCount > 0 ? WinForms.MessageBoxIcon.Information : WinForms.MessageBoxIcon.Warning);

                if (result.SuccessCount > 0)
                {
                    DialogResult = WinForms.DialogResult.OK;
                    Close();
                }
                // 全部失败：窗口不关，换样板或换源文档再试
            }
            catch (Exception ex)
            {
                WinForms.MessageBox.Show(this, "复制视图样板失败：" + ex.Message, Text,
                    WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Error);
            }
            finally
            {
                Cursor = previous;
            }
        }

        // ==================== 只复制过滤器到当前视图 ====================

        /// <summary>
        /// 把左栏「当前选中行」那个样板的过滤器，直接写到当前视图上。
        /// 不走勾选框：这是一个单来源、单目标的操作，勾选语义（批量搬样板）和它不一样。
        /// 成功后窗口不关，方便连续给多个视图刷同一套过滤器。
        /// </summary>
        private void BtnFilterToView_Click(object sender, EventArgs e)
        {
            _grid.EndEdit();

            ViewTemplateInfo row = _grid.CurrentRow == null
                ? null
                : _grid.CurrentRow.DataBoundItem as ViewTemplateInfo;

            if (row == null)
            {
                WinForms.MessageBox.Show(this,
                    "请先在列表里点选一个视图样板（选中行即可，不用勾选）。",
                    Text, WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
                return;
            }

            string blockReason;
            RevitView activeView = ResolveActiveView(out blockReason);
            if (activeView == null)
            {
                WinForms.MessageBox.Show(this, blockReason, Text,
                    WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
                return;
            }

            // 来源就是目标本身：没必要写，也不该写
            if (row.SourceDocument != null && row.TemplateId == activeView.Id)
            {
                WinForms.MessageBox.Show(this, "选中的样板就是当前视图本身，无需复制到自身。",
                    Text, WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
                return;
            }

            WinForms.Cursor previous = Cursor;
            Cursor = WinForms.Cursors.WaitCursor;
            try
            {
                TransferResult result = _service.CopyFiltersToView(row, activeView);
                FilterAppliedCount += result.SuccessCount;

                MEPTools.Shared.MEPLogger.Instance.AppendLine(
                    "复制视图过滤器到当前视图：样板「" + (row.TemplateName ?? "?") + "」→「" + activeView.Name +
                    "」，成功 " + result.SuccessCount + " 个过滤器。");
                foreach (string line in result.Log)
                    MEPTools.Shared.MEPLogger.Instance.AppendLine("  " + line);

                string detail = result.Log.Count == 0
                    ? string.Empty
                    : Environment.NewLine + string.Join(Environment.NewLine, result.Log.Take(12).ToArray());

                string head = result.SuccessCount > 0
                    ? "已把 " + result.SuccessCount + " 个过滤器复制到当前视图「" + activeView.Name + "」。"
                    : "没有过滤器写入当前视图「" + activeView.Name + "」。";

                WinForms.MessageBox.Show(this, head + detail, Text, WinForms.MessageBoxButtons.OK,
                    result.SuccessCount > 0 ? WinForms.MessageBoxIcon.Information : WinForms.MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                WinForms.MessageBox.Show(this, "复制视图过滤器失败：" + ex.Message, Text,
                    WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Error);
            }
            finally
            {
                Cursor = previous;
            }
        }

        /// <summary>
        /// 取当前活动视图并做写入前校验。只拦「一定写不进 / 写了也没效果」的情况：
        /// 视图不存在、绑了样板（过滤器由样板控制）、视图类型不支持过滤器。
        /// 视图样板本身允许当目标（样板就是靠 AddFilter 建过滤器的）。
        /// </summary>
        private RevitView ResolveActiveView(out string blockReason)
        {
            blockReason = null;

            RevitView view = null;
            if (_activeViewId != null && _activeViewId != RevitElementId.InvalidElementId)
                view = _targetDoc.GetElement(_activeViewId) as RevitView;

            if (view == null)
            {
                blockReason = "取不到当前活动视图，请先激活一个平面 / 剖面 / 立面 / 三维视图再试。";
                return null;
            }

            if (!view.IsTemplate && view.ViewTemplateId != RevitElementId.InvalidElementId)
            {
                string templateName = "?";
                RevitView template = _targetDoc.GetElement(view.ViewTemplateId) as RevitView;
                if (template != null) templateName = template.Name;

                blockReason = "当前视图「" + view.Name + "」已绑定视图样板「" + templateName + "」，" +
                              "过滤器由样板控制，写进视图也不会生效。\n" +
                              "请先把当前视图的样板设为「〈无〉」，或者直接改那个样板。";
                return null;
            }

            if (!view.IsTemplate && !ViewFilterSupport.IsSupported(view))
            {
                blockReason = "当前视图「" + view.Name + "」的类型（" + view.ViewType + "）不支持过滤器，\n" +
                              "请换一个平面 / 天花板平面 / 立面 / 剖面 / 三维视图。";
                return null;
            }

            return view;
        }
    }
}
