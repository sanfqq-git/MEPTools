using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MEPTools.Shared;

using Point = System.Drawing.Point;
using Size = System.Drawing.Size;
using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using FontStyle = System.Drawing.FontStyle;
using Button = System.Windows.Forms.Button;
using GroupBox = System.Windows.Forms.GroupBox;
using Label = System.Windows.Forms.Label;
using TextBox = System.Windows.Forms.TextBox;
using CheckBox = System.Windows.Forms.CheckBox;
using NumericUpDown = System.Windows.Forms.NumericUpDown;
using DataGridView = System.Windows.Forms.DataGridView;
using DataGridViewRow = System.Windows.Forms.DataGridViewRow;
using DataGridViewCellEventArgs = System.Windows.Forms.DataGridViewCellEventArgs;
using DataGridViewComboBoxColumn = System.Windows.Forms.DataGridViewComboBoxColumn;
using DataGridViewTextBoxColumn = System.Windows.Forms.DataGridViewTextBoxColumn;
using DataGridViewCheckBoxColumn = System.Windows.Forms.DataGridViewCheckBoxColumn;
using DataGridViewAutoSizeColumnsMode = System.Windows.Forms.DataGridViewAutoSizeColumnsMode;
using DataGridViewSelectionMode = System.Windows.Forms.DataGridViewSelectionMode;
using Keys = System.Windows.Forms.Keys;
using OpenFileDialog = System.Windows.Forms.OpenFileDialog;
using SaveFileDialog = System.Windows.Forms.SaveFileDialog;
using Form = System.Windows.Forms.Form;

namespace MEPTools.MEPGroupTag
{
    /// <summary>立管附加行适用的清单形态（用于方向行自动二选一）</summary>
    public enum RiserRuleCondition
    {
        /// <summary>总是输出（普通表头行）</summary>
        Always = 0,

        /// <summary>仅当清单是多列（编号从左到右）时输出，如「L TO R」</summary>
        MultiColumn = 1,

        /// <summary>仅当清单是单列（编号从上到下）时输出，如「T TO B」</summary>
        SingleColumn = 2
    }

    /// <summary>
    /// 方向行的一个变体（横排 / 竖排各一个）。
    ///
    /// 只记该形态要用的三类别 Tag 族 + 是否带引线，**不存文字**：
    /// 方向行的字（L TO R / T TO B）是硬写在族类型里的，换方向就是换族类型。
    /// </summary>
    public class RiserDirectionVariant
    {
        public string DuctTagSymName { get; set; } = "";
        public string PipeTagSymName { get; set; } = "";
        public string CableTrayTagSymName { get; set; } = "";

        /// <summary>这一行的 Tag 是否带引线（勾了就 Attached 粘宿主立管外壁）</summary>
        public bool HasLeader { get; set; } = false;

        /// <summary>三类别族全空 = 这个形态没配方向行</summary>
        public bool IsEmpty
        {
            get
            {
                return string.IsNullOrWhiteSpace(DuctTagSymName)
                    && string.IsNullOrWhiteSpace(PipeTagSymName)
                    && string.IsNullOrWhiteSpace(CableTrayTagSymName);
            }
        }

        /// <summary>取该类别的族名（空串表示回退该类别主行族）</summary>
        public string ResolveTagName(BuiltInCategory cat)
        {
            string value = cat == BuiltInCategory.OST_DuctTags ? DuctTagSymName
                         : cat == BuiltInCategory.OST_CableTrayTags ? CableTrayTagSymName
                         : PipeTagSymName;
            return string.IsNullOrWhiteSpace(value) ? "" : value.Trim();
        }

        /// <summary>日志用的简短描述：列出已配的类别与族名</summary>
        public string Describe()
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(DuctTagSymName)) parts.Add($"DUCT={DuctTagSymName}");
            if (!string.IsNullOrWhiteSpace(PipeTagSymName)) parts.Add($"PIPE={PipeTagSymName}");
            if (!string.IsNullOrWhiteSpace(CableTrayTagSymName)) parts.Add($"TRAY={CableTrayTagSymName}");
            return parts.Count == 0 ? "（未配）" : string.Join(" / ", parts);
        }
    }

    /// <summary>
    /// 方向行（横排 / 竖排二选一，图上永远只出一条）。
    ///
    /// 界面上一个格子 = 两个备选：
    ///   清单多列（编号从左到右）→ 用 Multi 那套族
    ///   清单单列（编号从上到下）→ 用 Single 那套族
    /// 两条文字是硬写在各自族类型里的，所以这里只存族，不存文字。
    /// </summary>
    public class RiserDirectionRow
    {
        /// <summary>横排（多列清单，编号从左到右）用的那一套</summary>
        public RiserDirectionVariant Multi { get; set; } = new RiserDirectionVariant();

        /// <summary>竖排（单列清单，编号从上到下）用的那一套</summary>
        public RiserDirectionVariant Single { get; set; } = new RiserDirectionVariant();

        public bool IsEmpty
        {
            get { return Multi.IsEmpty && Single.IsEmpty; }
        }

        /// <summary>按清单形态取该用的那一套</summary>
        public RiserDirectionVariant For(bool multiColumn)
        {
            return multiColumn ? Multi : Single;
        }
    }

    /// <summary>
    /// 立管附加行（表头行：总是输出，如 B.L.）。
    ///
    /// 独立于平面 TAG 的 ExtraRowRule，多出立管专用字段：
    ///   HasLeader —— 这一行要不要带引线（勾了就把引线粘到宿主立管外边缘，由 Revit 自动贴）
    ///   Condition —— 只为兼容老配置保留（老版把方向行也塞在这里），方向行已独立成 RiserDirectionRow，
    ///                这张表里正常只有 Always 行
    /// 平面 TAG 的配置类与序列化格式一行都不动。
    /// </summary>
    public class RiserExtraRow
    {
        /// <summary>"*" = 清单前，"*After" = 清单后</summary>
        public string GroupIndex { get; set; } = "*";

        /// <summary>生成到图上的文字</summary>
        public string TagText { get; set; } = "";

        public string DuctTagSymName { get; set; } = "";
        public string PipeTagSymName { get; set; } = "";
        public string CableTrayTagSymName { get; set; } = "";

        /// <summary>是否带引线</summary>
        public bool HasLeader { get; set; } = false;

        /// <summary>适用清单形态</summary>
        public RiserRuleCondition Condition { get; set; } = RiserRuleCondition.Always;
    }

    /// <summary>
    /// 立管 TAG 专用配置（前缀 TagRiser.*），支持 DUCT / PIPE / CABLE TRAY 三类。
    ///
    /// 与平面 TAG 的 GroupTagConfig 完全隔离：不新增/不修改 GroupTagConfig 的任何字段，
    /// 老命令与老配置文件的行为保持原样。
    /// Tag 族按类别三条独立配置，留空时由命令回退到平面 TAG 的同类主行族：
    ///   DUCT ：TagRiser.DuctTag → TagGroup.MainDuctTag
    ///   PIPE ：TagRiser.PipeTag（兼容旧键 TagRiser.MEPTag）→ TagGroup.MainMEPTag → TagGroup.MainPipeTag
    ///   TRAY ：TagRiser.TrayTag → TagGroup.MainTrayTag
    ///   → 视图内已有同类 Tag 类型 → 文档内首个同类族
    ///
    /// 附加行（表头 / 方向行）走独立的 TagRiser.ExtraRules，位置只有「清单前」「清单后」，
    /// 每条可单独勾选是否带引线、可限定只在多列/单列清单下输出（方向行自动二选一）；
    /// 只有从没保存过时才临时沿用平面附加行，保存一次后即彻底独立。
    /// </summary>
    public class RiserTagConfig
    {
        /// <summary>单行行距的默认值（mm）：没配过时用 300，200mm 在 1:100 下放不下 2.5mm 字高的 Tag 文字</summary>
        public const double DefaultLineSpacingMM = 300.0;

        /// <summary>立管判定：两端点平面投影距离容差（mm）—— 判定只看这一条，与高差无关</summary>
        public double XYToleranceMM { get; set; } = 5.0;

        /// <summary>清单行距（mm）：立管设置里单独可调，默认 DefaultLineSpacingMM</summary>
        public double LineSpacingMM { get; set; } = DefaultLineSpacingMM;

        /// <summary>
        /// 主行（每根立管那几行）要不要带引线：默认 false = 纯文字清单。
        /// 勾了之后用 LeaderEndCondition = Attached，端点由 Revit 自动贴到立管外壁（不再自己算点）。
        /// 附加行的引线是每行单独勾的，与这个总开关互不影响。
        /// </summary>
        public bool MainHasLeader { get; set; } = false;

        /// <summary>MainHasLeader 是否来自显式配置（导出文件里没有这一项时不覆盖当前值）</summary>
        internal bool MainLeaderSpecified { get; set; } = false;

        /// <summary>风管 Tag 族（"族名: 类型名"，留空则沿回退链取值）</summary>
        public string DuctTagName { get; set; } = "";

        /// <summary>管道 Tag 族（"族名: 类型名"，留空则沿回退链取值）</summary>
        public string PipeTagName { get; set; } = "";

        /// <summary>电缆桥架 Tag 族（"族名: 类型名"，留空则沿回退链取值）</summary>
        public string TrayTagName { get; set; } = "";

        /// <summary>
        /// 立管清单的附加行（表头 / 方向行），位置键只用：
        ///   "*"      = 清单前（主行之前）
        ///   "*After" = 清单后（主行之后）
        /// 与平面 TAG 的 GroupTagConfig.ExtraRules 完全独立，互不影响。
        /// </summary>
        public List<RiserExtraRow> ExtraRules { get; set; } = new List<RiserExtraRow>();

        /// <summary>附加行是否已由用户在「立管TAG设置」里确认过（false = 还没配过，可临时沿用平面附加行）</summary>
        internal bool ExtraRulesConfigured { get; set; } = false;

        /// <summary>
        /// 方向行（横排 / 竖排二选一，图上只出一条）。
        /// 单独一个键 TagRiser.DirRules，不与表头行混在一起。
        /// </summary>
        public RiserDirectionRow DirectionRow { get; set; } = new RiserDirectionRow();

        /// <summary>DirectionRow 是否来自新键 TagRiser.DirRules（老配置要从 ExtraRules 里迁移过来）</summary>
        internal bool DirectionConfigured { get; set; } = false;

        /// <summary>生成后是否全选本次创建的 Tag</summary>
        public bool SelectCreatedTags { get; set; } = true;

        public static RiserTagConfig Load()
        {
            var cfg = new RiserTagConfig();

            cfg.XYToleranceMM = MEPConfig.GetDouble("TagRiser.XYTolerance", 5.0);

            // 立管判定不看高差（立管轴线的平面投影就是一个点），旧键 TagRiser.MinZDiff 已废弃、不再读取。

            // 单行行距：立管设置里单独可调（它直接决定 Tag 文字的行间距/观感），不再跟平面行距联动。
            // 没配过时默认 300mm —— 200mm 在 1:100 下放不下 2.5mm 字高的 Tag 文字。
            cfg.LineSpacingMM = MEPConfig.GetDouble("TagRiser.LineSpacing", DefaultLineSpacingMM);
            if (cfg.LineSpacingMM < 1.0) cfg.LineSpacingMM = DefaultLineSpacingMM;

            cfg.DuctTagName = MEPConfig.GetString("TagRiser.DuctTag", "");
            cfg.PipeTagName = MEPConfig.GetString("TagRiser.PipeTag", "");
            cfg.TrayTagName = MEPConfig.GetString("TagRiser.TrayTag", "");

            // 兼容上一版只支持管道时写下的 TagRiser.MEPTag
            if (string.IsNullOrWhiteSpace(cfg.PipeTagName))
                cfg.PipeTagName = MEPConfig.GetString("TagRiser.MEPTag", "");

            cfg.SelectCreatedTags = MEPConfig.GetBool("TagRiser.SelectCreatedTags", true);

            // 主行引线：没配过 = 不勾（纯文字清单）。要引线就在「立管TAG设置」里勾上，端点交 Revit 贴管壁。
            cfg.MainHasLeader = MEPConfig.GetBool("TagRiser.MainLeader", false);

            string rulesStr = MEPConfig.GetString("TagRiser.ExtraRules", "");
            if (!string.IsNullOrWhiteSpace(rulesStr)) ParseRules(rulesStr, cfg.ExtraRules);

            // 方向行走独立新键（8 段），有它就优先用
            string dirStr = MEPConfig.GetString("TagRiser.DirRules", "");
            if (!string.IsNullOrWhiteSpace(dirStr))
            {
                ParseDirection(dirStr, cfg.DirectionRow);
                cfg.DirectionConfigured = true;
            }

            // ExtraRulesDone 标记「用户已经在立管设置里保存过一次附加行」，
            // 有了这个标记就完全按用户配置来（哪怕是空的 = 一条附加行都不要），不再回退到平面配置。
            cfg.ExtraRulesConfigured = MEPConfig.GetBool("TagRiser.ExtraRulesDone", false);

            // 立管还没配过附加行：先从平面「TAG排版设置」里挑出可用的几条沿用，
            // 保证升级后第一次跑出来的图面与之前一致；打开「立管TAG设置」保存一次即彻底独立。
            if (cfg.ExtraRules.Count == 0 && !cfg.ExtraRulesConfigured) InheritPlanRules(cfg);

            // 老配置把方向行（形态=多列/单列）塞在 ExtraRules 里，这里并成一组方向行，表头行留下
            MergeLegacyDirectionRows(cfg);

            // 表头行（B.L. 这类「总是输出」的附加行）已停用：数据仍读进来、不清除，但图面不再输出
            if (cfg.ExtraRules.Count > 0)
                MEPLogger.Instance.AppendLine(
                    $"[立管配置] 立管表头行已停用：配置里的 {cfg.ExtraRules.Count} 条表头行不再输出（数据保留，不清除）");

            if (cfg.XYToleranceMM < 0) cfg.XYToleranceMM = 0;
            return cfg;
        }

        /// <summary>
        /// 解析附加行文本，两种格式都认：
        ///   旧 5 段：位置;文字;DUCT族;PIPE族;TRAY族            → 无引线，适用形态按文字推断（兼容老配置）
        ///   新 7 段：位置;文字;DUCT族;PIPE族;TRAY族;引线;形态   → 引线 0/1，形态 0=总是 1=多列 2=单列
        /// </summary>
        internal static void ParseRules(string text, List<RiserExtraRow> target)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            foreach (string item in text.Split('|'))
            {
                if (string.IsNullOrWhiteSpace(item)) continue;

                string[] parts = item.Split(';');
                var rule = new RiserExtraRow
                {
                    GroupIndex = parts.Length > 0 ? parts[0].Trim() : "*",
                    TagText = parts.Length > 1 ? parts[1] : "",
                    DuctTagSymName = parts.Length > 2 ? parts[2] : "",
                    PipeTagSymName = parts.Length > 3 ? parts[3] : "",
                    CableTrayTagSymName = parts.Length > 4 ? parts[4] : ""
                };

                if (parts.Length >= 7)
                {
                    rule.HasLeader = parts[5].Trim() == "1";

                    int cond;
                    if (int.TryParse(parts[6].Trim(), out cond) &&
                        cond >= (int)RiserRuleCondition.Always && cond <= (int)RiserRuleCondition.SingleColumn)
                        rule.Condition = (RiserRuleCondition)cond;
                }
                else
                {
                    // 老配置没有这两段：按文字猜方向行归属，保证升级后方向行也能自动二选一
                    rule.HasLeader = false;
                    rule.Condition = GuessCondition(rule.TagText);
                }

                target.Add(rule);
            }
        }

        /// <summary>按文字猜这条方向行属于哪种形态（只在读旧配置时用）</summary>
        private static RiserRuleCondition GuessCondition(string text)
        {
            string t = (text ?? "").ToUpperInvariant().Replace(" ", "");
            if (t.Contains("TTOB") || t.Contains("TB") || t.Contains("从上到下") || t.Contains("上到下"))
                return RiserRuleCondition.SingleColumn;
            if (t.Contains("LTOR") || t.Contains("LR") || t.Contains("从左到右") || t.Contains("左到右"))
                return RiserRuleCondition.MultiColumn;
            return RiserRuleCondition.Always;
        }

        internal static string FormatRules(IEnumerable<RiserExtraRow> rules)
        {
            var items = rules.Select(r =>
                $"{(r.GroupIndex ?? "*").Trim()};{r.TagText};{r.DuctTagSymName};{r.PipeTagSymName};{r.CableTrayTagSymName};" +
                $"{(r.HasLeader ? "1" : "0")};{(int)r.Condition}");
            return string.Join("|", items);
        }

        /// <summary>
        /// 解析方向行（8 段）：横排DUCT;横排PIPE;横排TRAY;横排引线;竖排DUCT;竖排PIPE;竖排TRAY;竖排引线
        /// 只取第一组非空项（方向行本来就只有一个）。
        /// </summary>
        internal static void ParseDirection(string text, RiserDirectionRow target)
        {
            if (target == null || string.IsNullOrWhiteSpace(text)) return;

            string item = text.Split('|').FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            if (item == null) return;

            string[] p = item.Split(';');
            target.Multi.DuctTagSymName = PartAt(p, 0);
            target.Multi.PipeTagSymName = PartAt(p, 1);
            target.Multi.CableTrayTagSymName = PartAt(p, 2);
            target.Multi.HasLeader = PartAt(p, 3) == "1";

            target.Single.DuctTagSymName = PartAt(p, 4);
            target.Single.PipeTagSymName = PartAt(p, 5);
            target.Single.CableTrayTagSymName = PartAt(p, 6);
            target.Single.HasLeader = PartAt(p, 7) == "1";
        }

        private static string PartAt(string[] parts, int index)
        {
            return parts != null && index < parts.Length ? (parts[index] ?? "").Trim() : "";
        }

        internal static string FormatDirection(RiserDirectionRow d)
        {
            if (d == null) return "";
            return $"{d.Multi.DuctTagSymName};{d.Multi.PipeTagSymName};{d.Multi.CableTrayTagSymName};{(d.Multi.HasLeader ? "1" : "0")};" +
                   $"{d.Single.DuctTagSymName};{d.Single.PipeTagSymName};{d.Single.CableTrayTagSymName};{(d.Single.HasLeader ? "1" : "0")}";
        }

        /// <summary>
        /// 把老配置里塞在 ExtraRules 的两条方向行（形态=多列 / 形态=单列）并成一组方向行。
        /// 族与引线按各个形态原样搬过去，文字丢弃（文字本来就是硬写在族类型里的）。
        /// 已有新键 TagRiser.DirRules 时不再合并，只把老行从表头行里剔掉。
        /// </summary>
        private static void MergeLegacyDirectionRows(RiserTagConfig cfg)
        {
            try
            {
                var legacy = cfg.ExtraRules.Where(r => r.Condition != RiserRuleCondition.Always).ToList();
                if (legacy.Count == 0) return;

                cfg.ExtraRules.RemoveAll(r => r.Condition != RiserRuleCondition.Always);

                if (cfg.DirectionConfigured)
                {
                    MEPLogger.Instance.AppendLine(
                        $"[立管配置] 已有 TagRiser.DirRules，老 ExtraRules 里的 {legacy.Count} 条方向行已忽略");
                    return;
                }

                var desc = new List<string>();
                foreach (RiserExtraRow r in legacy)
                {
                    bool isMulti = r.Condition == RiserRuleCondition.MultiColumn;
                    RiserDirectionVariant v = isMulti ? cfg.DirectionRow.Multi : cfg.DirectionRow.Single;

                    v.DuctTagSymName = r.DuctTagSymName ?? "";
                    v.PipeTagSymName = r.PipeTagSymName ?? "";
                    v.CableTrayTagSymName = r.CableTrayTagSymName ?? "";
                    v.HasLeader = r.HasLeader;

                    desc.Add($"{(isMulti ? "横排" : "竖排")}=「{r.TagText}」");
                }

                MEPLogger.Instance.AppendLine(
                    $"[立管配置] 已把 {legacy.Count} 条方向行合并成 1 组（{string.Join("，", desc)}）；" +
                    $"文字取自族类型，保存一次后写成新的 TagRiser.DirRules");
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("[立管配置] 合并老方向行", ex);
            }
        }

        /// <summary>
        /// 从平面附加行里挑可用的几条沿用：
        ///   一组前 / 一组后 → 立管表头行（清单前 / 清单后）
        ///   从左到右(LR) / 从上到下(TB) → 方向行的横排 / 竖排两个备选
        /// </summary>
        private static void InheritPlanRules(RiserTagConfig cfg)
        {
            try
            {
                GroupTagConfig planCfg = GroupTagConfig.Load();
                int headerCount = 0;

                // 新结构：平面方向行已独立成 DirectionRow，优先沿用（横排→Multi，竖排→Single）
                if (!planCfg.DirectionRow.IsEmpty)
                {
                    CopyPlanDirection(planCfg.DirectionRow.Multi, cfg.DirectionRow.Multi);
                    CopyPlanDirection(planCfg.DirectionRow.Single, cfg.DirectionRow.Single);
                }

                foreach (ExtraRowRule r in planCfg.ExtraRules)
                {
                    string key = (r.GroupIndex ?? "").Trim();

                    if (key == "LR" || key == "TB")
                    {
                        bool isMulti = key == "LR";
                        RiserDirectionVariant v = isMulti ? cfg.DirectionRow.Multi : cfg.DirectionRow.Single;
                        if (!v.IsEmpty) continue;

                        v.DuctTagSymName = r.DuctTagSymName ?? "";
                        v.PipeTagSymName = r.PipeTagSymName ?? "";
                        v.CableTrayTagSymName = r.CableTrayTagSymName ?? "";
                        v.HasLeader = false;
                        continue;
                    }

                    string pos;
                    if (key == "*") pos = "*";
                    else if (key == "*After") pos = "*After";
                    else continue;

                    cfg.ExtraRules.Add(new RiserExtraRow
                    {
                        GroupIndex = pos,
                        TagText = r.TagText,
                        DuctTagSymName = r.DuctTagSymName,
                        PipeTagSymName = r.PipeTagSymName,
                        CableTrayTagSymName = r.CableTrayTagSymName,
                        HasLeader = false,
                        Condition = RiserRuleCondition.Always
                    });
                    headerCount++;
                }

                if (headerCount > 0 || !cfg.DirectionRow.IsEmpty)
                    MEPLogger.Instance.AppendLine(
                        $"[立管配置] 未配置立管附加行，临时沿用平面配置：" +
                        $"表头行 {headerCount} 条，方向行{(!cfg.DirectionRow.IsEmpty ? "已配横排/竖排" : "无")}" +
                        "（打开「立管TAG设置」保存一次后即独立）");
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("[立管配置] 沿用平面附加行", ex);
            }
        }

        /// <summary>把平面方向行变体的三类别族复制到立管方向行变体（目标已有配置则不覆盖；引线默认关闭）</summary>
        private static void CopyPlanDirection(GroupDirectionVariant src, RiserDirectionVariant dst)
        {
            if (src == null || dst == null || !dst.IsEmpty) return;
            dst.DuctTagSymName = src.DuctTagSymName ?? "";
            dst.PipeTagSymName = src.PipeTagSymName ?? "";
            dst.CableTrayTagSymName = src.CableTrayTagSymName ?? "";
            dst.HasLeader = false;
        }

        /// <summary>取该类别的立管 Tag 族配置值（空串表示交给后面的回退链）</summary>
        public string ResolveTagName(BuiltInCategory cat)
        {
            string value;
            if (cat == BuiltInCategory.OST_DuctTags) value = DuctTagName;
            else if (cat == BuiltInCategory.OST_CableTrayTags) value = TrayTagName;
            else value = PipeTagName;

            return string.IsNullOrWhiteSpace(value) ? "" : value.Trim();
        }

        public void Save()
        {
            MEPConfig.SetValue("TagRiser.XYTolerance", XYToleranceMM.ToString(CultureInfo.InvariantCulture));
            MEPConfig.SetValue("TagRiser.LineSpacing", LineSpacingMM.ToString(CultureInfo.InvariantCulture));
            MEPConfig.SetValue("TagRiser.MainLeader", MainHasLeader ? "true" : "false");
            MEPConfig.SetValue("TagRiser.ExtraRules", FormatRules(ExtraRules));
            MEPConfig.SetValue("TagRiser.DirRules", FormatDirection(DirectionRow));
            MEPConfig.SetValue("TagRiser.ExtraRulesDone", "true");
            MEPConfig.SetValue("TagRiser.DuctTag", DuctTagName ?? "");
            MEPConfig.SetValue("TagRiser.PipeTag", PipeTagName ?? "");
            MEPConfig.SetValue("TagRiser.TrayTag", TrayTagName ?? "");
            // 旧键继续同步一份，避免回退到老版本时读不到
            MEPConfig.SetValue("TagRiser.MEPTag", PipeTagName ?? "");
            MEPConfig.SetValue("TagRiser.SelectCreatedTags", SelectCreatedTags ? "true" : "false");
            MEPConfig.Save();
        }

        public void SaveToFile(string path)
        {
            var lines = new List<string>
            {
                $"XYTolerance={XYToleranceMM.ToString(CultureInfo.InvariantCulture)}",
                $"LineSpacing={LineSpacingMM.ToString(CultureInfo.InvariantCulture)}",
                $"MainLeader={(MainHasLeader ? "true" : "false")}",
                $"ExtraRules={FormatRules(ExtraRules)}",
                $"DirRules={FormatDirection(DirectionRow)}",
                $"DuctTag={DuctTagName ?? ""}",
                $"PipeTag={PipeTagName ?? ""}",
                $"TrayTag={TrayTagName ?? ""}",
                $"SelectTags={(SelectCreatedTags ? "true" : "false")}"
            };
            File.WriteAllLines(path, lines);
        }

        public static RiserTagConfig LoadFromFile(string path)
        {
            var cfg = new RiserTagConfig();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return cfg;

            foreach (var line in File.ReadAllLines(path))
            {
                var parts = line.Split(new[] { '=' }, 2);
                if (parts.Length != 2) continue;
                string key = parts[0].Trim();
                string val = parts[1].Trim();

                double d;
                bool b;
                if (key == "XYTolerance" && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) cfg.XYToleranceMM = d;
                else if (key == "LineSpacing" && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && d >= 1) cfg.LineSpacingMM = d;
                else if (key == "MainLeader" && bool.TryParse(val, out b)) { cfg.MainHasLeader = b; cfg.MainLeaderSpecified = true; }
                else if (key == "ExtraRules") { ParseRules(val, cfg.ExtraRules); cfg.ExtraRulesConfigured = true; }
                else if (key == "DirRules") { ParseDirection(val, cfg.DirectionRow); cfg.DirectionConfigured = true; }
                else if (key == "DuctTag") cfg.DuctTagName = val;
                else if (key == "PipeTag" || key == "MEPTag") cfg.PipeTagName = val;
                else if (key == "TrayTag") cfg.TrayTagName = val;
                else if (key == "SelectTags" && bool.TryParse(val, out b)) cfg.SelectCreatedTags = b;
            }
            if (cfg.XYToleranceMM < 0) cfg.XYToleranceMM = 0;
            return cfg;
        }
    }

    /// <summary>立管 TAG 设置入口（与平面 TAG 的「TAG排版设置」相互独立）</summary>
    [Transaction(TransactionMode.Manual)]
    public class Cmd_RiserTagSettings : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            Document doc = commandData.Application.ActiveUIDocument.Document;
            var config = RiserTagConfig.Load();
            using (var form = new RiserTagSettingsForm(doc, config))
            {
                if (form.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    InfoCenterTip.Show("立管 TAG 设置已保存。");
                }
            }
            return Result.Succeeded;
        }
    }

    public class RiserTagSettingsForm : SpaceSubmitForm
    {
        private readonly Document _doc;
        private readonly RiserTagConfig _config;

        private readonly List<string> _ductTags = new List<string>();
        private readonly List<string> _pipeTags = new List<string>();
        private readonly List<string> _trayTags = new List<string>();

        private NumericUpDown nudXY, nudSpacing;
        private TextBox txtDuct, txtPipe, txtTray;
        private TextBox txtDirMultiDuct, txtDirMultiPipe, txtDirMultiTray;
        private TextBox txtDirSingleDuct, txtDirSinglePipe, txtDirSingleTray;
        private CheckBox chkDirMultiLeader, chkDirSingleLeader;
        private CheckBox chkSelect, chkMainLeader;
        private Button btnOk, btnImport, btnExport;

        public RiserTagSettingsForm(Document doc, RiserTagConfig config)
        {
            _doc = doc;
            _config = config;
            InitializeUI();
            LoadData();
        }

        private void InitializeUI()
        {
            this.Text = "立管 TAG - 设置（DUCT / PIPE / CABLE TRAY）";
            this.ClientSize = new Size(900, 466);
            this.StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen;
            this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.FixedDialog;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.Font = new Font("Microsoft YaHei", 9F, FontStyle.Regular, GraphicsUnit.Point, 134);

            int labelX = 20, y = 20;

            var lblXY = new Label { Text = "立管判定 XY 容差(mm):", Location = new Point(labelX, y + 3), AutoSize = true };
            nudXY = new NumericUpDown { Location = new Point(labelX + 150, y), Width = 70, Minimum = 0, Maximum = 200, DecimalPlaces = 1 };
            this.Controls.Add(lblXY); this.Controls.Add(nudXY);

            var lblSp = new Label { Text = "单行行距(mm):", Location = new Point(labelX + 250, y + 3), AutoSize = true };
            nudSpacing = new NumericUpDown { Location = new Point(labelX + 345, y), Width = 80, Minimum = 1, Maximum = 5000, DecimalPlaces = 1 };
            this.Controls.Add(lblSp); this.Controls.Add(nudSpacing);

            // 主行总开关：默认不勾 = 纯文字清单；勾了 = 每根立管都拉引线，端点由 Revit 自动贴管外壁
            chkMainLeader = new CheckBox
            {
                Text = "主行加引线（贴管壁）",
                Location = new Point(labelX + 450, y + 2),
                AutoSize = true
            };
            this.Controls.Add(chkMainLeader);
            y += 26;

            var lblFixed = new Label
            {
                Text = "判定只看平面偏移；单行行距直接控制 Tag 文字的行间距（默认 300，小于 250 容易和下一行压字）；\n" +
                       "主行引线默认关闭，勾上则每行引线由 Revit 自动贴到立管外壁",
                Location = new Point(labelX, y),
                Size = new Size(860, 32),
                AutoSize = false,
                ForeColor = Color.Gray
            };
            this.Controls.Add(lblFixed);
            y += 34;

            var lblDuct = new Label { Text = "DUCT Tag 族:", Location = new Point(labelX, y + 3), AutoSize = true };
            txtDuct = new TextBox { Location = new Point(labelX + 110, y), Width = 500 };
            txtDuct.DoubleClick += (s, e) => PickTagSymbol(txtDuct, _ductTags);
            this.Controls.Add(lblDuct); this.Controls.Add(txtDuct);
            y += 30;

            var lblPipe = new Label { Text = "PIPE Tag 族:", Location = new Point(labelX, y + 3), AutoSize = true };
            txtPipe = new TextBox { Location = new Point(labelX + 110, y), Width = 500 };
            txtPipe.DoubleClick += (s, e) => PickTagSymbol(txtPipe, _pipeTags);
            this.Controls.Add(lblPipe); this.Controls.Add(txtPipe);
            y += 30;

            var lblTray = new Label { Text = "TRAY Tag 族:", Location = new Point(labelX, y + 3), AutoSize = true };
            txtTray = new TextBox { Location = new Point(labelX + 110, y), Width = 500 };
            txtTray.DoubleClick += (s, e) => PickTagSymbol(txtTray, _trayTags);
            this.Controls.Add(lblTray); this.Controls.Add(txtTray);
            y += 28;

            var lblHint = new Label
            {
                Text = "留空 = 自动回退到「TAG排版设置」里对应类别的主行族；双击输入框可搜索该类别下所有族和类型",
                Location = new Point(labelX, y),
                AutoSize = true,
                ForeColor = Color.Gray
            };
            this.Controls.Add(lblHint);
            y += 26;

            // ---------- 方向行：一行 = 两个备选，图上只出一条 ----------
            var gbDir = new GroupBox
            {
                Text = "方向行（二选一，图上只出一条）",
                Location = new Point(labelX, y),
                Size = new Size(860, 136)
            };

            var lblDirMulti = new Label { Text = "横排立管时出：", Location = new Point(10, 27), AutoSize = true };
            txtDirMultiDuct = new TextBox { Location = new Point(104, 24), Width = 144 };
            txtDirMultiPipe = new TextBox { Location = new Point(254, 24), Width = 144 };
            txtDirMultiTray = new TextBox { Location = new Point(404, 24), Width = 168 };
            chkDirMultiLeader = new CheckBox { Text = "引线", Location = new Point(582, 26), AutoSize = true };
            txtDirMultiDuct.DoubleClick += (s, e) => PickTagSymbol(txtDirMultiDuct, _ductTags);
            txtDirMultiPipe.DoubleClick += (s, e) => PickTagSymbol(txtDirMultiPipe, _pipeTags);
            txtDirMultiTray.DoubleClick += (s, e) => PickTagSymbol(txtDirMultiTray, _trayTags);
            gbDir.Controls.Add(lblDirMulti);
            gbDir.Controls.Add(txtDirMultiDuct); gbDir.Controls.Add(txtDirMultiPipe); gbDir.Controls.Add(txtDirMultiTray);
            gbDir.Controls.Add(chkDirMultiLeader);

            var lblDirSingle = new Label { Text = "竖排立管时出：", Location = new Point(10, 59), AutoSize = true };
            txtDirSingleDuct = new TextBox { Location = new Point(104, 56), Width = 144 };
            txtDirSinglePipe = new TextBox { Location = new Point(254, 56), Width = 144 };
            txtDirSingleTray = new TextBox { Location = new Point(404, 56), Width = 168 };
            chkDirSingleLeader = new CheckBox { Text = "引线", Location = new Point(582, 58), AutoSize = true };
            txtDirSingleDuct.DoubleClick += (s, e) => PickTagSymbol(txtDirSingleDuct, _ductTags);
            txtDirSinglePipe.DoubleClick += (s, e) => PickTagSymbol(txtDirSinglePipe, _pipeTags);
            txtDirSingleTray.DoubleClick += (s, e) => PickTagSymbol(txtDirSingleTray, _trayTags);
            gbDir.Controls.Add(lblDirSingle);
            gbDir.Controls.Add(txtDirSingleDuct); gbDir.Controls.Add(txtDirSinglePipe); gbDir.Controls.Add(txtDirSingleTray);
            gbDir.Controls.Add(chkDirSingleLeader);

            var lblDirHint = new Label
            {
                Text = "横排=立管排成多列、编号从左到右；竖排=立管排成一列、编号从上到下。\n" +
                       "两块是同一行的两个备选，图上只出一条；文字在族类型里，换方向就是换族（留空则用该类别主行族，双击可搜索）。",
                Location = new Point(10, 88),
                Size = new Size(838, 36),
                AutoSize = false,
                ForeColor = Color.Gray
            };
            gbDir.Controls.Add(lblDirHint);

            this.Controls.Add(gbDir);
            y += 144;

            chkSelect = new CheckBox
            {
                Text = "生成后全选本次创建的 Tag",
                Location = new Point(labelX, y),
                AutoSize = true
            };
            this.Controls.Add(chkSelect);
            y += 32;

            var lblNote = new Label
            {
                Text = "说明：立管清单只有两段——最上面一条方向行，下面每根立管一行主行（三类混排，先按列从左到右、列内从上到下）。\n" +
                       "主行引线由顶部「主行加引线」总开关控制（默认不勾）；方向行的引线在方向行框里各自勾。",
                Location = new Point(labelX, y),
                AutoSize = true,
                ForeColor = Color.DarkBlue
            };
            this.Controls.Add(lblNote);
            y += 56;

            btnImport = new Button { Text = "输入配置", Location = new Point(labelX, y), Width = 85, Height = 28 };
            btnImport.Click += BtnImport_Click;
            this.Controls.Add(btnImport);

            btnExport = new Button { Text = "输出配置", Location = new Point(labelX + 95, y), Width = 85, Height = 28 };
            btnExport.Click += BtnExport_Click;
            this.Controls.Add(btnExport);

            btnOk = new Button { Text = "保存设置 (空格)", Location = new Point(this.ClientSize.Width - 140, y), Width = 120, Height = 28, DialogResult = System.Windows.Forms.DialogResult.OK };
            btnOk.Click += BtnOk_Click;
            this.AcceptButton = btnOk;
            this.Controls.Add(btnOk);
        }

        private void LoadData()
        {
            nudXY.Value = (decimal)_config.XYToleranceMM;
            nudSpacing.Value = (decimal)_config.LineSpacingMM;
            chkMainLeader.Checked = _config.MainHasLeader;
            txtDuct.Text = _config.DuctTagName ?? "";
            txtPipe.Text = _config.PipeTagName ?? "";
            txtTray.Text = _config.TrayTagName ?? "";
            FillDirectionBoxes();

            _ductTags.Clear();
            _pipeTags.Clear();
            _trayTags.Clear();

            var syms = new FilteredElementCollector(_doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .Where(s => s.Category != null);

            foreach (var sym in syms)
            {
                string key = $"{sym.Family.Name}: {sym.Name}";
                int catId = sym.Category.Id.IntegerValue;
                if (catId == (int)BuiltInCategory.OST_DuctTags) _ductTags.Add(key);
                else if (catId == (int)BuiltInCategory.OST_PipeTags) _pipeTags.Add(key);
                else if (catId == (int)BuiltInCategory.OST_CableTrayTags) _trayTags.Add(key);
            }

            _ductTags.Sort(StringComparer.OrdinalIgnoreCase);
            _pipeTags.Sort(StringComparer.OrdinalIgnoreCase);
            _trayTags.Sort(StringComparer.OrdinalIgnoreCase);
        }

        private void PickTagSymbol(TextBox box, List<string> pool)
        {
            using (var searchForm = new TagSearchForm(pool))
            {
                if (searchForm.ShowDialog() == System.Windows.Forms.DialogResult.OK &&
                    !string.IsNullOrEmpty(searchForm.SelectedResult))
                {
                    box.Text = searchForm.SelectedResult;
                }
            }
        }

        private void CollectDataFromUI()
        {
            _config.XYToleranceMM = (double)nudXY.Value;
            _config.LineSpacingMM = (double)nudSpacing.Value;
            _config.MainHasLeader = chkMainLeader.Checked;
            _config.DuctTagName = (txtDuct.Text ?? "").Trim();
            _config.PipeTagName = (txtPipe.Text ?? "").Trim();
            _config.TrayTagName = (txtTray.Text ?? "").Trim();
            _config.SelectCreatedTags = chkSelect.Checked;
            ReadDirectionFromUI();
        }

        // ---------- 方向行（横排 / 竖排 两个备选） ----------

        private void FillDirectionBoxes()
        {
            RiserDirectionVariant m = _config.DirectionRow.Multi;
            txtDirMultiDuct.Text = m.DuctTagSymName ?? "";
            txtDirMultiPipe.Text = m.PipeTagSymName ?? "";
            txtDirMultiTray.Text = m.CableTrayTagSymName ?? "";
            chkDirMultiLeader.Checked = m.HasLeader;

            RiserDirectionVariant s = _config.DirectionRow.Single;
            txtDirSingleDuct.Text = s.DuctTagSymName ?? "";
            txtDirSinglePipe.Text = s.PipeTagSymName ?? "";
            txtDirSingleTray.Text = s.CableTrayTagSymName ?? "";
            chkDirSingleLeader.Checked = s.HasLeader;
        }

        private void ReadDirectionFromUI()
        {
            RiserDirectionVariant m = _config.DirectionRow.Multi;
            m.DuctTagSymName = (txtDirMultiDuct.Text ?? "").Trim();
            m.PipeTagSymName = (txtDirMultiPipe.Text ?? "").Trim();
            m.CableTrayTagSymName = (txtDirMultiTray.Text ?? "").Trim();
            m.HasLeader = chkDirMultiLeader.Checked;

            RiserDirectionVariant s = _config.DirectionRow.Single;
            s.DuctTagSymName = (txtDirSingleDuct.Text ?? "").Trim();
            s.PipeTagSymName = (txtDirSinglePipe.Text ?? "").Trim();
            s.CableTrayTagSymName = (txtDirSingleTray.Text ?? "").Trim();
            s.HasLeader = chkDirSingleLeader.Checked;
        }


        private void BtnOk_Click(object sender, EventArgs e)
        {
            CollectDataFromUI();
            _config.Save();
            // 气泡提示由 Cmd_RiserTagSettings 在窗体返回 OK 后统一给，这里不重复弹
        }

        private void BtnExport_Click(object sender, EventArgs e)
        {
            CollectDataFromUI();
            using (var sfd = new SaveFileDialog
            {
                Filter = "立管TAG配置文件 (*.txt)|*.txt",
                Title = "保存立管 TAG 配置文件",
                FileName = "MEP_RiserTag_Config.txt"
            })
            {
                if (sfd.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    _config.SaveToFile(sfd.FileName);
                    InfoCenterTip.Show("配置导出成功。");
                }
            }
        }

        private void BtnImport_Click(object sender, EventArgs e)
        {
            using (var ofd = new OpenFileDialog
            {
                Filter = "立管TAG配置文件 (*.txt)|*.txt",
                Title = "选择要导入的立管 TAG 配置文件"
            })
            {
                if (ofd.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;

                var newConfig = RiserTagConfig.LoadFromFile(ofd.FileName);

                // 导入即校验：族名按当前文档实际存在的类型规范化一次，对不上就保留原值并在日志里留痕
                newConfig.DuctTagName = CanonicalTagName(_ductTags, newConfig.DuctTagName, "DUCT");
                newConfig.PipeTagName = CanonicalTagName(_pipeTags, newConfig.PipeTagName, "PIPE");
                newConfig.TrayTagName = CanonicalTagName(_trayTags, newConfig.TrayTagName, "TRAY");

                _config.XYToleranceMM = newConfig.XYToleranceMM;
                _config.LineSpacingMM = newConfig.LineSpacingMM;
                // 老导出文件里没有 MainLeader 这一项：不动当前开关，免得一导入就把主行引线清掉
                if (newConfig.MainLeaderSpecified) _config.MainHasLeader = newConfig.MainHasLeader;
                // 老配置里没有对应项时，不要把手上的族清空
                if (!string.IsNullOrWhiteSpace(newConfig.DuctTagName)) _config.DuctTagName = newConfig.DuctTagName;
                if (!string.IsNullOrWhiteSpace(newConfig.PipeTagName)) _config.PipeTagName = newConfig.PipeTagName;
                if (!string.IsNullOrWhiteSpace(newConfig.TrayTagName)) _config.TrayTagName = newConfig.TrayTagName;
                _config.SelectCreatedTags = newConfig.SelectCreatedTags;

                // 方向行：配置文件里带 DirRules 就整套替换，没有就保留当前填的内容
                if (newConfig.DirectionConfigured)
                {
                    _config.DirectionRow = newConfig.DirectionRow;
                    _config.DirectionConfigured = true;
                    NormalizeDirectionNames(_config.DirectionRow);
                }

                // 表头行（ExtraRules）已停用：配置文件里即使有也不导入，只留一行日志说明
                if (newConfig.ExtraRules.Count > 0)
                    MEPLogger.Instance.AppendLine(
                        $"[立管配置导入] 文件里的 {newConfig.ExtraRules.Count} 条表头行已停用（图面不再输出），已忽略");

                nudXY.Value = (decimal)_config.XYToleranceMM;
                nudSpacing.Value = (decimal)_config.LineSpacingMM;
                chkMainLeader.Checked = _config.MainHasLeader;
                txtDuct.Text = _config.DuctTagName ?? "";
                txtPipe.Text = _config.PipeTagName ?? "";
                txtTray.Text = _config.TrayTagName ?? "";
                chkSelect.Checked = _config.SelectCreatedTags;
                FillDirectionBoxes();

                InfoCenterTip.Show("配置导入成功，请点击【保存设置】生效。");
            }
        }

        private void NormalizeDirectionNames(RiserDirectionRow dir)
        {
            if (dir == null) return;
            foreach (RiserDirectionVariant v in new[] { dir.Multi, dir.Single })
            {
                v.DuctTagSymName = CanonicalTagName(_ductTags, v.DuctTagSymName, "方向行 DUCT");
                v.PipeTagSymName = CanonicalTagName(_pipeTags, v.PipeTagSymName, "方向行 PIPE");
                v.CableTrayTagSymName = CanonicalTagName(_trayTags, v.CableTrayTagSymName, "方向行 TRAY");
            }
        }

        private static string CanonicalTagName(List<string> pool, string value, string label)
        {
            if (string.IsNullOrWhiteSpace(value)) return value;

            string note;
            string key = TagTypeNameMatcher.Resolve(pool, value, out note);
            if (key != null)
            {
                MEPLogger.Instance.AppendLine($"[立管配置导入] {label} 族 \"{value}\" → \"{key}\"{note}");
                return key;
            }

            MEPLogger.Instance.AppendLine($"[立管配置导入][警告] {label} 族 \"{value}\" 在当前模型中不存在，保留原值");
            return value;
        }
    }
}
