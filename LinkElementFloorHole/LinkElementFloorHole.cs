// ============================================================
// 文件  ：LinkElementFloorHole.cs
// 位置  ：LinkElementFloorHole 目录
// 功能  ：命令入口（新建/更新）+ 地孔设置命令 + 设置窗体
// 复用  ：Shared（InfoCenterTip / MEPLogger / SpaceSubmitForm）
// 约束  ：独立配置 config_floor.txt，绝不读写墙洞的 config.txt
// ============================================================
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using MEPTools.Shared;

namespace MEPTools.LinkElementFloorHole
{
    // ================================================================
    // 【1】命令入口：新建 / 更新（预选已有地孔即走更新）
    // ================================================================
    [Transaction(TransactionMode.Manual)]
    public class Command : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiapp = commandData == null ? null : commandData.Application;
            UIDocument uidoc = uiapp == null ? null : uiapp.ActiveUIDocument;

            if (uidoc == null || uidoc.Document == null)
            {
                InfoCenterTip.Show("未找到活动文档，请先打开模型。");
                return Result.Cancelled;
            }

            Document doc = uidoc.Document;
            MEPLogger.Instance.StartSession("链接地孔创建/更新");

            try
            {
                FloorHoleConfig.Load();

                // 类别不落盘：每次按当前文档里该族实时派生（族未载入则未识别，预选退化为只按族名匹配）
                FloorHoleBiz.ResolveTargetCategory(doc);

                var preHoles = FloorHoleBiz.GetPreSelectedHoles(uidoc);
                if (preHoles.Count > 0)
                {
                    MEPLogger.Instance.AppendLine("[Command] 预选地孔 " + preHoles.Count + " 个 → 更新流程。");
                    return FloorHoleBiz.RunUpdate(doc, uidoc, preHoles);
                }

                MEPLogger.Instance.AppendLine("[Command] 未预选地孔 → 新建流程。");
                return FloorHoleBiz.RunCreate(doc, uidoc);
            }
            catch (OperationCanceledException)
            {
                MEPLogger.Instance.AppendLine("[Command] 用户取消操作。");
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("FloorHole.Command.Execute", ex);
                message = ex.Message;
                return Result.Failed;
            }
            finally
            {
                MEPLogger.Instance.EndSession("命令结束");
            }
        }
    }

    // ================================================================
    // 【2】命令入口：打开地孔设置
    // ================================================================
    [Transaction(TransactionMode.Manual)]
    public class Cmd_FloorHoleSettings : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiapp = commandData == null ? null : commandData.Application;
            UIDocument uidoc = uiapp == null ? null : uiapp.ActiveUIDocument;

            if (uidoc == null || uidoc.Document == null)
            {
                InfoCenterTip.Show("未找到活动文档，请先打开模型。");
                return Result.Cancelled;
            }

            try
            {
                FloorHoleConfig.Load();
                FloorHoleBiz.ResolveTargetCategory(uidoc.Document);

                if (FloorHoleSettingsFlow.Show(uidoc))
                    InfoCenterTip.Show("地孔配置已保存！");

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("FloorHole.Cmd_FloorHoleSettings", ex);
                InfoCenterTip.Show("打开地孔设置失败：" + ex.Message);
                return Result.Failed;
            }
        }
    }

    // ================================================================
    // 【2.5】设置窗体流程：支持“从模型选择已有地孔”后带原内容重开窗体
    // ================================================================
    /// <summary>窗体暂存状态：点“从模型选择”时窗体要先关闭，用它把已填内容带回来。</summary>
    public class FloorHoleEditState
    {
        public decimal OffsetMm, TrayExtraMm, TolMm;
        public string FamilyName, SymbolName, LevelName;
        public string ParamWidth, ParamHeight, ParamDepth;
        public string DocPath;
    }

    internal static class FloorHoleSettingsFlow
    {
        /// <summary>
        /// 打开【地孔设置】。用户点“从模型选择”时窗体先关（模态下无法拾取），
        /// 拾取完再带着原输入重开，避免丢掉已填的数值。
        /// 返回 true = 已保存；false = 用户取消。
        /// </summary>
        public static bool Show(UIDocument uidoc)
        {
            FloorHoleEditState state = null;

            while (true)
            {
                FloorHoleEditState next;

                using (var form = new FloorHoleConfigForm(uidoc, state))
                {
                    DialogResult r = form.ShowDialog();

                    if (r == DialogResult.OK) return true;
                    if (r != DialogResult.Retry) return false;       // 取消

                    next = form.Snapshot();
                }

                FamilyInstance picked = PickHoleInstance(uidoc);
                if (picked == null || picked.Symbol == null || picked.Symbol.Family == null)
                {
                    state = next;                                   // 拾取被取消：原样重开
                    continue;
                }

                next.FamilyName = picked.Symbol.Family.Name;
                next.SymbolName = picked.Symbol.Name;

                List<string> cands = FloorHoleBiz.CollectInstanceLengthParams(
                    uidoc.Document, next.FamilyName, next.SymbolName);

                string w, h, d;
                FloorHoleBiz.GuessParamNames(picked, cands, out w, out h, out d);

                if (!string.IsNullOrWhiteSpace(w)) next.ParamWidth = w;
                if (!string.IsNullOrWhiteSpace(h)) next.ParamHeight = h;
                if (!string.IsNullOrWhiteSpace(d)) next.ParamDepth = d;

                state = next;
            }
        }

        private static FamilyInstance PickHoleInstance(UIDocument uidoc)
        {
            try
            {
                Reference r = uidoc.Selection.PickObject(
                    ObjectType.Element,
                    new AnyFamilyInstanceFilter(uidoc.Document),
                    "请点选一个已有的地孔实例\n（用于识别它的族、类型与三个参数名）");

                return r == null ? null : uidoc.Document.GetElement(r) as FamilyInstance;
            }
            catch (Exception) { return null; }      // 含 OperationCanceledException
        }
    }

    /// <summary>只允许点选本文档（非链接）中的族实例。</summary>
    internal class AnyFamilyInstanceFilter : ISelectionFilter
    {
        private readonly Document _doc;
        public AnyFamilyInstanceFilter(Document doc) { _doc = doc; }

        public bool AllowElement(Element elem) { return elem is FamilyInstance; }

        public bool AllowReference(Reference reference, XYZ position)
        {
            if (reference == null) return false;
            Element e = _doc.GetElement(reference.ElementId);
            return e is FamilyInstance;
        }
    }

    // ================================================================
    // 【3】UI：地孔参数设置
    // ================================================================
    public class FloorHoleConfigForm : SpaceSubmitForm
    {
        private readonly UIDocument _uidoc;
        private readonly Document _doc;

        private NumericUpDown nudOffset, nudTrayExtra, nudTolerance;
        private System.Windows.Forms.ComboBox cmbFamily, cmbSymbol, cmbLevel;
        private System.Windows.Forms.ComboBox cmbParamWidth, cmbParamHeight, cmbParamDepth;
        private Label lblCategory;
        private Button btnPick;
        private Label lblParamHint;
        private System.Windows.Forms.TextBox txtDocPath;
        private Button btnDocBrowse, btnDocOpen;

        private List<string> _allLevels = new List<string>();
        private bool _suppressLevelFilter;

        public FloorHoleConfigForm(UIDocument uidoc, FloorHoleEditState state)
        {
            _uidoc = uidoc;
            _doc = uidoc == null ? null : uidoc.Document;

            InitializeComponent();
            LoadRevitData();
            LoadConfigData();

            if (state != null) ApplyState(state);

            RefreshParamCandidates();
        }

        private void InitializeComponent()
        {
            this.Text = "地孔工具 - 参数设置";
            this.Size = new System.Drawing.Size(540, 640);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;

            int labelX = 25, inputX = 175, y = 20, gap = 36;
            var tip = new ToolTip { AutoPopDelay = 10000, InitialDelay = 200 };

            AddLabel("四周预留偏移(mm):", labelX, y);
            nudOffset = new NumericUpDown { Location = new System.Drawing.Point(inputX, y), Width = 230, Maximum = 1000, DecimalPlaces = 1 };
            tip.SetToolTip(nudOffset, "洞口尺寸比 MEP 截面外扩的边距（平面四周）。\n例如填 100，沿管线轴向两端各延长 100，平面另加 2×100。");
            this.Controls.Add(nudOffset); y += gap;

            AddLabel("桥架附加高(mm):", labelX, y);
            nudTrayExtra = new NumericUpDown { Location = new System.Drawing.Point(inputX, y), Width = 230, Maximum = 2000, DecimalPlaces = 1 };
            tip.SetToolTip(nudTrayExtra, "平面方向生效：当最高处为桥架时，在“桥架高度方向”（截面 Height 那一侧）\n两侧各外扩该值的一半，洞口中心仍与桥架轴线重合。\n竖直深度始终等于板厚，不受此项影响。填 0 表示不额外放宽。");
            this.Controls.Add(nudTrayExtra); y += gap;

            AddLabel("空间关联范围(mm):", labelX, y);
            nudTolerance = new NumericUpDown { Location = new System.Drawing.Point(inputX, y), Width = 230, Maximum = 5000, DecimalPlaces = 1 };
            tip.SetToolTip(nudTolerance, "更新多个地孔时，程序会在洞口周围多大范围内寻找 MEP。\n超出该范围的 MEP 不会关联更新，一般保持 300。");
            this.Controls.Add(nudTolerance); y += gap + 10;

            AddLabel("地孔族 (Family):", labelX, y);
            cmbFamily = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = ComboBoxStyle.DropDownList };
            cmbFamily.SelectedIndexChanged += CmbFamily_SelectedIndexChanged;
            this.Controls.Add(cmbFamily); y += gap;

            AddLabel("族类型 (Type):", labelX, y);
            cmbSymbol = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = ComboBoxStyle.DropDownList };
            this.Controls.Add(cmbSymbol); y += gap;

            AddLabel("放置标高 (Level):", labelX, y);
            cmbLevel = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = ComboBoxStyle.DropDown };
            cmbLevel.TextUpdate += CmbLevel_TextUpdate;
            tip.SetToolTip(cmbLevel, "地孔族的参照标高，取自当前文档。\n可直接输入关键字过滤（如输入 F1 只留含 F1 的标高）。\n留空或找不到时，程序自动取离板顶最近的标高。");
            this.Controls.Add(cmbLevel); y += gap;

            AddLabel("目标类别（自动识别）:", labelX, y);
            lblCategory = new Label
            {
                Text = "未识别",
                Location = new System.Drawing.Point(inputX, y + 4),
                AutoSize = true,
                ForeColor = System.Drawing.Color.DimGray
            };
            tip.SetToolTip(lblCategory, "类别不再手工选择，也不再写进配置文件。\n保存时按所选族在当前文档里的 FamilyCategory 自动识别，\n用于预选已有地孔进入更新流程。");
            this.Controls.Add(lblCategory); y += gap;

            AddLabel("宽度参数名:", labelX, y);
            cmbParamWidth = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = ComboBoxStyle.DropDown };
            tip.SetToolTip(cmbParamWidth, "地孔族的宽度参数（= 平面 U 向）。\n下拉里只列该族已有实例上“可写、长度型、自定义”的实例参数；\n列表为空说明文档里还没有该族实例，可直接手工输入。");
            this.Controls.Add(cmbParamWidth); y += gap;

            AddLabel("高度参数名:", labelX, y);
            cmbParamHeight = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = ComboBoxStyle.DropDown };
            tip.SetToolTip(cmbParamHeight, "地孔族的高度参数（= 平面 V 向，不是竖直方向）。");
            this.Controls.Add(cmbParamHeight); y += gap;

            AddLabel("深度参数名:", labelX, y);
            cmbParamDepth = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = ComboBoxStyle.DropDown };
            tip.SetToolTip(cmbParamDepth, "地孔族的深度参数（= 板厚方向）。");
            this.Controls.Add(cmbParamDepth); y += gap;

            btnPick = new Button
            {
                Text = "从模型选择已有地孔（自动识别族 / 类型 / 参数名）",
                Location = new System.Drawing.Point(labelX, y),
                Width = 380,
                Height = 30
            };
            tip.SetToolTip(btnPick, "点选一个已有的地孔实例，程序按它包围盒的 平面U / 平面V / 竖直 尺寸\n去匹配该实例上的长度型参数，回填三个参数名。");
            btnPick.Click += BtnPick_Click;
            this.Controls.Add(btnPick); y += 40;

            lblParamHint = new Label { Text = "", Location = new System.Drawing.Point(labelX, y), AutoSize = true };
            this.Controls.Add(lblParamHint); y += 26;

            AddLabel("族要求文档:", labelX, y);
            txtDocPath = new System.Windows.Forms.TextBox { Location = new System.Drawing.Point(inputX, y), Width = 150 };
            tip.SetToolTip(txtDocPath, "族要求说明文档（md）。留空则用插件目录下的 族要求.md。\n路径保存在 MEPTools.config 的 HoleRequirement.DocPath，地孔与墙洞共用一份。");
            this.Controls.Add(txtDocPath);

            btnDocBrowse = new Button { Text = "浏览", Location = new System.Drawing.Point(330, y - 1), Width = 60, Height = 24 };
            btnDocBrowse.Click += BtnDocBrowse_Click;
            this.Controls.Add(btnDocBrowse);

            btnDocOpen = new Button { Text = "打开", Location = new System.Drawing.Point(395, y - 1), Width = 60, Height = 24 };
            btnDocOpen.Click += BtnDocOpen_Click;
            this.Controls.Add(btnDocOpen);
            y += gap;

            var btnOK = new Button { Text = "保存并应用", Location = new System.Drawing.Point(85, y), Width = 100, Height = 32 };
            btnOK.Click += BtnOK_Click;
            this.Controls.Add(btnOK);
            this.AcceptButton = btnOK;

            var btnCancel = new Button { Text = "取消", Location = new System.Drawing.Point(235, y), Width = 100, Height = 32, DialogResult = DialogResult.Cancel };
            this.Controls.Add(btnCancel);
        }

        private void AddLabel(string text, int x, int y)
        {
            this.Controls.Add(new Label { Text = text, Location = new System.Drawing.Point(x, y + 3), AutoSize = true });
        }

        private void LoadRevitData()
        {
            _allLevels = new FilteredElementCollector(_doc)
                .OfClass(typeof(Level)).Cast<Level>()
                .Select(l => l.Name).Distinct()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

            cmbLevel.BeginUpdate();
            cmbLevel.Items.Clear();
            foreach (string n in _allLevels) cmbLevel.Items.Add(n);
            cmbLevel.EndUpdate();

            List<string> families = new FilteredElementCollector(_doc)
                .OfClass(typeof(Autodesk.Revit.DB.Family)).Cast<Autodesk.Revit.DB.Family>()
                .Where(f => f.IsEditable && f.FamilyCategory != null)
                .Select(f => f.Name).Distinct()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

            cmbFamily.BeginUpdate();
            cmbFamily.Items.Clear();
            foreach (string n in families) cmbFamily.Items.Add(n);
            cmbFamily.EndUpdate();
        }

        private void CmbFamily_SelectedIndexChanged(object sender, EventArgs e)
        {
            string famName = cmbFamily.Text;
            if (string.IsNullOrWhiteSpace(famName)) return;

            string keep = cmbSymbol.Text;

            List<string> types = new FilteredElementCollector(_doc)
                .OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                .Where(s => s.Family != null && s.Family.Name == famName)
                .Select(s => s.Name).Distinct()
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

            cmbSymbol.BeginUpdate();
            cmbSymbol.Items.Clear();
            foreach (string n in types) cmbSymbol.Items.Add(n);
            cmbSymbol.EndUpdate();

            int i = cmbSymbol.FindStringExact(keep);
            if (i >= 0) cmbSymbol.SelectedIndex = i;
            else if (cmbSymbol.Items.Count > 0) cmbSymbol.SelectedIndex = 0;

            RefreshParamCandidates();
        }

        private void LoadConfigData()
        {
            nudOffset.Value = Clamp((decimal)FloorHoleConfig.OffsetMm, nudOffset);
            nudTrayExtra.Value = Clamp((decimal)FloorHoleConfig.CableTrayExtraHeightMm, nudTrayExtra);
            nudTolerance.Value = Clamp((decimal)FloorHoleConfig.MatchToleranceMm, nudTolerance);

            // 族 / 类型：配置值即使当前文档里找不到也保留在下拉中，避免“一保存就被顶成别的值”
            EnsureItem(cmbFamily, FloorHoleConfig.FamilyName);
            EnsureItem(cmbSymbol, FloorHoleConfig.SymbolName);      // 必须放在族之后：族变了会重建类型列表

            // 标高 / 参数名：允许为空，空值的含义见各自 tooltip
            cmbLevel.Text = FloorHoleConfig.LevelName ?? "";
            cmbParamWidth.Text = FloorHoleConfig.ParamWidthName ?? "";
            cmbParamHeight.Text = FloorHoleConfig.ParamHeightName ?? "";
            cmbParamDepth.Text = FloorHoleConfig.ParamDepthName ?? "";

            txtDocPath.Text = HoleRequirementDoc.GetPath();
        }

        private static decimal Clamp(decimal v, NumericUpDown nud)
        {
            if (v < nud.Minimum) return nud.Minimum;
            if (v > nud.Maximum) return nud.Maximum;
            return v;
        }

        private void BtnOK_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(cmbFamily.Text) || string.IsNullOrWhiteSpace(cmbSymbol.Text))
            {
                InfoCenterTip.Show("族和类型不能为空！");
                return;
            }
            if (string.IsNullOrWhiteSpace(cmbParamWidth.Text) ||
                string.IsNullOrWhiteSpace(cmbParamHeight.Text) ||
                string.IsNullOrWhiteSpace(cmbParamDepth.Text))
            {
                InfoCenterTip.Show("宽/高/深参数名不能为空！\n可点“从模型选择已有地孔”自动识别，或从下拉里选。");
                return;
            }

            if (cmbParamWidth.Text.Trim() == cmbParamHeight.Text.Trim() ||
                cmbParamWidth.Text.Trim() == cmbParamDepth.Text.Trim() ||
                cmbParamHeight.Text.Trim() == cmbParamDepth.Text.Trim())
            {
                InfoCenterTip.Show("宽 / 高 / 深不能用同一个参数名！\n请分别指定三个不同的参数。");
                return;
            }

            FloorHoleConfig.OffsetMm = (double)nudOffset.Value;
            FloorHoleConfig.CableTrayExtraHeightMm = (double)nudTrayExtra.Value;
            FloorHoleConfig.MatchToleranceMm = (double)nudTolerance.Value;

            FloorHoleConfig.FamilyName = cmbFamily.Text;
            FloorHoleConfig.SymbolName = cmbSymbol.Text;
            FloorHoleConfig.LevelName = cmbLevel.Text;

            // 保存前校验：族必须在本项目里，且必须带类别（FamilyCategory 不能为空）
            FamilySymbol sym = FindSymbolInDoc();
            if (sym == null)
            {
                InfoCenterTip.Show(
                    "所选族 / 类型不在当前文档里，禁止保存。\n" +
                    "请先在 Revit 里【载入族】，再回到本界面重新选择：\n" +
                    FloorHoleConfig.FamilyName + " : " + FloorHoleConfig.SymbolName);
                return;
            }
            if (sym.Category == null)
            {
                InfoCenterTip.Show("该族没有类别（FamilyCategory 为空），禁止保存。\n请先在族里设置族类别。");
                return;
            }

            // 类别不落盘：只在本进程内记下识别结果，供预选已有地孔使用
            FloorHoleConfig.TargetCategoryId = sym.Category.Id.IntegerValue;
            FloorHoleConfig.TargetCategoryName = sym.Category.Name;

            FloorHoleConfig.ParamWidthName = cmbParamWidth.Text.Trim();
            FloorHoleConfig.ParamHeightName = cmbParamHeight.Text.Trim();
            FloorHoleConfig.ParamDepthName = cmbParamDepth.Text.Trim();

            HoleRequirementDoc.SavePath(txtDocPath.Text);
            FloorHoleConfig.Save();

            this.DialogResult = DialogResult.OK;
            this.Close();
        }

        /// <summary>按当前族 + 类型在当前文档里取 FamilySymbol（保存校验与类别识别共用）。</summary>
        private FamilySymbol FindSymbolInDoc()
        {
            if (_doc == null) return null;

            string fam = (cmbFamily.Text ?? "").Trim();
            string symName = (cmbSymbol.Text ?? "").Trim();
            if (fam.Length == 0 || symName.Length == 0) return null;

            return new FilteredElementCollector(_doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Family != null && s.Family.Name == fam && s.Name == symName);
        }

        // ---------------- 从模型选择 / 参数名候选 / 标高过滤 ----------------

        /// <summary>把上一次窗体的输入原样写回（点“从模型选择”后重新打开时用）。</summary>
        private void ApplyState(FloorHoleEditState s)
        {
            nudOffset.Value = Clamp(s.OffsetMm, nudOffset);
            nudTrayExtra.Value = Clamp(s.TrayExtraMm, nudTrayExtra);
            nudTolerance.Value = Clamp(s.TolMm, nudTolerance);

            EnsureItem(cmbFamily, s.FamilyName);
            EnsureItem(cmbSymbol, s.SymbolName);

            cmbLevel.Text = s.LevelName ?? "";

            cmbParamWidth.Text = s.ParamWidth ?? "";
            cmbParamHeight.Text = s.ParamHeight ?? "";
            cmbParamDepth.Text = s.ParamDepth ?? "";

            if (!string.IsNullOrWhiteSpace(s.DocPath)) txtDocPath.Text = s.DocPath;
        }

        /// <summary>把当前输入打包，交给命令层去拾取，再带回来重开窗体。</summary>
        public FloorHoleEditState Snapshot()
        {
            return new FloorHoleEditState
            {
                OffsetMm = nudOffset.Value,
                TrayExtraMm = nudTrayExtra.Value,
                TolMm = nudTolerance.Value,
                FamilyName = cmbFamily.Text,
                SymbolName = cmbSymbol.Text,
                LevelName = cmbLevel.Text,
                ParamWidth = cmbParamWidth.Text,
                ParamHeight = cmbParamHeight.Text,
                ParamDepth = cmbParamDepth.Text,
                DocPath = txtDocPath.Text
            };
        }

        /// <summary>模态窗体里不能拾取：先关窗，由 FloorHoleSettingsFlow 拾取后带原内容重开。</summary>
        private void BtnPick_Click(object sender, EventArgs e)
        {
            if (_uidoc == null)
            {
                InfoCenterTip.Show("当前上下文不支持从模型拾取，请直接在族 / 类型下拉里选择。");
                return;
            }

            this.DialogResult = DialogResult.Retry;
            this.Close();
        }

        /// <summary>按当前族 / 类型重新扫描参数候选，并保留已经填好的文本。</summary>
        private void RefreshParamCandidates()
        {
            List<string> names = FloorHoleBiz.CollectInstanceLengthParams(_doc, cmbFamily.Text, cmbSymbol.Text);

            FillCombo(cmbParamWidth, names, cmbParamWidth.Text);
            FillCombo(cmbParamHeight, names, cmbParamHeight.Text);
            FillCombo(cmbParamDepth, names, cmbParamDepth.Text);

            RefreshCategoryLabel();

            if (lblParamHint == null) return;

            if (string.IsNullOrWhiteSpace(cmbFamily.Text))
            {
                lblParamHint.Text = "请先选择地孔族（或点下方按钮从模型识别）。";
                lblParamHint.ForeColor = System.Drawing.Color.DimGray;
                return;
            }

            if (names.Count == 0)
            {
                lblParamHint.Text = "文档里还没有该族的实例：参数下拉为空，可直接输入参数名。";
                lblParamHint.ForeColor = System.Drawing.Color.Firebrick;
            }
            else
            {
                lblParamHint.Text = "参数候选 " + names.Count + " 个（取自该族已有实例的可写长度型参数）";
                lblParamHint.ForeColor = System.Drawing.Color.DimGray;
            }
        }

        /// <summary>类别随族实时显示（不落盘，仅作识别依据与提示）。</summary>
        private void RefreshCategoryLabel()
        {
            if (lblCategory == null) return;

            FamilySymbol sym = FindSymbolInDoc();
            if (sym == null)
            {
                lblCategory.Text = string.IsNullOrWhiteSpace(cmbFamily.Text)
                    ? "未选择族"
                    : "未识别（该族未载入当前文档）";
                lblCategory.ForeColor = System.Drawing.Color.Firebrick;
                return;
            }

            if (sym.Category == null)
            {
                lblCategory.Text = "该族没有类别，不可保存";
                lblCategory.ForeColor = System.Drawing.Color.Firebrick;
                return;
            }

            lblCategory.Text = sym.Category.Name;
            lblCategory.ForeColor = System.Drawing.Color.DimGray;
        }

        private void BtnDocBrowse_Click(object sender, EventArgs e)
        {
            using (var dlg = new OpenFileDialog())
            {
                dlg.Title = "选择族要求文档（.md）";
                dlg.Filter = "Markdown 文档|*.md|文本文件|*.txt|所有文件|*.*";
                dlg.CheckFileExists = false;      // 允许指定一个还不存在的路径（打开时会自动生成）
                dlg.FileName = txtDocPath.Text;

                if (dlg.ShowDialog() == DialogResult.OK)
                    txtDocPath.Text = dlg.FileName;
            }
        }

        private void BtnDocOpen_Click(object sender, EventArgs e)
        {
            InfoCenterTip.Show(HoleRequirementDoc.Open(txtDocPath.Text));
        }

        private static void FillCombo(System.Windows.Forms.ComboBox cb, IList<string> items, string keepText)
        {
            if (cb == null) return;

            cb.BeginUpdate();
            cb.Items.Clear();
            foreach (string s in items) cb.Items.Add(s);
            cb.Text = keepText;      // DropDown 样式：已输入/已配置的值不会被清掉
            cb.EndUpdate();
        }

        /// <summary>下拉里没有该值就先插入再选中（配置里有、当前文档暂时没有的情况）。</summary>
        private static void EnsureItem(System.Windows.Forms.ComboBox cb, string value)
        {
            if (cb == null || string.IsNullOrWhiteSpace(value)) return;

            int idx = cb.FindStringExact(value);
            if (idx < 0)
            {
                cb.Items.Insert(0, value);
                idx = 0;
            }
            cb.SelectedIndex = idx;
        }

        /// <summary>标高框输入即过滤：按“名称包含输入内容”筛选，清空则恢复全量。</summary>
        private void CmbLevel_TextUpdate(object sender, EventArgs e)
        {
            if (_suppressLevelFilter) return;

            string typed = cmbLevel.Text ?? "";

            _suppressLevelFilter = true;
            try
            {
                cmbLevel.BeginUpdate();
                cmbLevel.Items.Clear();
                foreach (string n in _allLevels)
                {
                    if (typed.Length == 0 || n.IndexOf(typed, StringComparison.OrdinalIgnoreCase) >= 0)
                        cmbLevel.Items.Add(n);
                }
                cmbLevel.Text = typed;
                cmbLevel.SelectionStart = typed.Length;
                cmbLevel.SelectionLength = 0;
                cmbLevel.EndUpdate();
            }
            finally
            {
                _suppressLevelFilter = false;
            }
        }
    }
}
