// ============================================================
// 文件  ：LinkElementFloorHole.cs
// 位置  ：LinkElementFloorHole 目录
// 功能  ：命令入口（新建/更新）+ 地孔设置命令 + 设置窗体
// 复用  ：Shared（InfoCenterTip / MEPLogger / SpaceSubmitForm）
// 约束  ：独立配置 config_floor.txt，绝不读写墙洞的 config.txt
// ============================================================
using System;
using System.Linq;
using System.Windows.Forms;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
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
                using (var form = new FloorHoleConfigForm(uidoc.Document))
                {
                    if (form.ShowDialog() == DialogResult.OK)
                        InfoCenterTip.Show("地孔配置已保存！");
                }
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
    // 【3】UI：地孔参数设置
    // ================================================================
    public class FloorHoleConfigForm : SpaceSubmitForm
    {
        private readonly Document _doc;

        private NumericUpDown nudOffset, nudTrayExtra, nudTolerance;
        private System.Windows.Forms.ComboBox cmbFamily, cmbSymbol, cmbLevel, cmbCategory;
        private System.Windows.Forms.TextBox txtParamWidth, txtParamHeight, txtParamDepth;

        public FloorHoleConfigForm(Document doc)
        {
            _doc = doc;
            InitializeComponent();
            LoadRevitData();
            LoadConfigData();
        }

        private void InitializeComponent()
        {
            this.Text = "地孔工具 - 参数设置";
            this.Size = new System.Drawing.Size(450, 600);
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
            tip.SetToolTip(nudTrayExtra, "竖直方向生效：当最高处为桥架时，洞顶向板顶上方额外增加的深度。\n填 0 表示不额外加高。");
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
            cmbLevel = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = ComboBoxStyle.DropDownList };
            tip.SetToolTip(cmbLevel, "地孔族的参照标高。\n若该标高在项目里找不到，程序会自动取离板顶最近的标高。");
            this.Controls.Add(cmbLevel); y += gap;

            AddLabel("目标类别 (Category):", labelX, y);
            cmbCategory = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = ComboBoxStyle.DropDownList };
            cmbCategory.Items.AddRange(new object[] { "OST_GenericModel", "OST_Windows", "OST_Doors", "OST_MechanicalEquipment" });
            tip.SetToolTip(cmbCategory, "用于识别“已有地孔”（预选即进入更新流程）。\n必须与地孔族所在类别一致，通常为 OST_GenericModel。");
            this.Controls.Add(cmbCategory); y += gap;

            AddLabel("宽度参数名:", labelX, y);
            txtParamWidth = new System.Windows.Forms.TextBox { Location = new System.Drawing.Point(inputX, y), Width = 230 };
            tip.SetToolTip(txtParamWidth, "地孔族的宽度参数（= 平面 U 向），必须是长度类型。");
            this.Controls.Add(txtParamWidth); y += gap;

            AddLabel("高度参数名:", labelX, y);
            txtParamHeight = new System.Windows.Forms.TextBox { Location = new System.Drawing.Point(inputX, y), Width = 230 };
            tip.SetToolTip(txtParamHeight, "地孔族的高度参数（= 平面 V 向，不是竖直方向）。");
            this.Controls.Add(txtParamHeight); y += gap;

            AddLabel("深度参数名:", labelX, y);
            txtParamDepth = new System.Windows.Forms.TextBox { Location = new System.Drawing.Point(inputX, y), Width = 230 };
            tip.SetToolTip(txtParamDepth, "地孔族的深度参数（= 板厚方向）。\n必须填写，否则生成的孔没有厚度。");
            this.Controls.Add(txtParamDepth); y += gap + 15;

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
            cmbLevel.DataSource = new FilteredElementCollector(_doc)
                .OfClass(typeof(Level)).Cast<Level>()
                .Select(l => l.Name).OrderBy(n => n).ToList();

            cmbFamily.DataSource = new FilteredElementCollector(_doc)
                .OfClass(typeof(Autodesk.Revit.DB.Family)).Cast<Autodesk.Revit.DB.Family>()
                .Where(f => f.IsEditable && f.FamilyCategory != null)
                .Select(f => f.Name).Distinct().OrderBy(n => n).ToList();
        }

        private void CmbFamily_SelectedIndexChanged(object sender, EventArgs e)
        {
            string famName = cmbFamily.SelectedItem as string;
            if (string.IsNullOrEmpty(famName)) return;

            cmbSymbol.DataSource = new FilteredElementCollector(_doc)
                .OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                .Where(s => s.Family != null && s.Family.Name == famName)
                .Select(s => s.Name).OrderBy(n => n).ToList();
        }

        private void LoadConfigData()
        {
            nudOffset.Value = Clamp((decimal)FloorHoleConfig.OffsetMm, nudOffset);
            nudTrayExtra.Value = Clamp((decimal)FloorHoleConfig.CableTrayExtraHeightMm, nudTrayExtra);
            nudTolerance.Value = Clamp((decimal)FloorHoleConfig.MatchToleranceMm, nudTolerance);

            cmbFamily.Text = FloorHoleConfig.FamilyName;
            cmbSymbol.Text = FloorHoleConfig.SymbolName;
            cmbLevel.Text = FloorHoleConfig.LevelName;
            cmbCategory.Text = FloorHoleConfig.TargetCategoryName;

            txtParamWidth.Text = FloorHoleConfig.ParamWidthName;
            txtParamHeight.Text = FloorHoleConfig.ParamHeightName;
            txtParamDepth.Text = FloorHoleConfig.ParamDepthName;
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
            if (string.IsNullOrWhiteSpace(txtParamWidth.Text) ||
                string.IsNullOrWhiteSpace(txtParamHeight.Text) ||
                string.IsNullOrWhiteSpace(txtParamDepth.Text))
            {
                InfoCenterTip.Show("宽/高/深参数名不能为空！");
                return;
            }

            FloorHoleConfig.OffsetMm = (double)nudOffset.Value;
            FloorHoleConfig.CableTrayExtraHeightMm = (double)nudTrayExtra.Value;
            FloorHoleConfig.MatchToleranceMm = (double)nudTolerance.Value;

            FloorHoleConfig.FamilyName = cmbFamily.Text;
            FloorHoleConfig.SymbolName = cmbSymbol.Text;
            FloorHoleConfig.LevelName = cmbLevel.Text;
            FloorHoleConfig.TargetCategoryName = cmbCategory.Text;

            BuiltInCategory bic;
            if (Enum.TryParse<BuiltInCategory>(FloorHoleConfig.TargetCategoryName, true, out bic))
                FloorHoleConfig.TargetCategoryId = (int)bic;

            FloorHoleConfig.ParamWidthName = txtParamWidth.Text.Trim();
            FloorHoleConfig.ParamHeightName = txtParamHeight.Text.Trim();
            FloorHoleConfig.ParamDepthName = txtParamDepth.Text.Trim();

            FloorHoleConfig.Save();

            this.DialogResult = DialogResult.OK;
            this.Close();
        }
    }
}
