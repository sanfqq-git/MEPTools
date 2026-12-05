using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using MEPTools.Shared;

namespace MEPTools.MEPGroupTag
{
    /// <summary>
    /// 立管 TAG 清单排版（支持 DUCT / PIPE / CABLE TRAY，与平面「高度分组 TAG」互不影响）。
    ///
    /// 与平面 TAG 的差异：
    ///   1. 不做底部标高分组，改为「垂直判定 + 同类别同 XY 聚类」，同位置被楼板断成多段的立管只出一个 Tag；
    ///      垂直判定只看「轴线在水平面的投影偏移 ≤ XY 容差」，与高差无关（另加 1mm 退化构件兜底）；
    ///      聚类额外要求「系统名 + 计算尺寸」一致 —— 管井里同一平面位置上下换专业 / 换管径
    ///      （给水→排水、DN150→DN100、强电桥架→弱电桥架）其实是两根不同的管，并成一根会静默丢掉上层 Tag；
    ///      系统 / 尺寸取不到（空串）时视为一致，退回旧行为，避免把没接系统的段全部拆散；
    ///   2. 排序：先按视图「从左到右」分列（列容差 = 立管判定 XY 容差），列内再「从上到下」，三类混排（不按类别分段）；
    ///   3. Tag 引线：主行是否带引线由「主行加引线」总开关控制（默认不勾 = 纯文字清单）；
    ///      勾了用 LeaderEndCondition = Attached，端点由 Revit 自动贴到立管外壁；
    ///   4. Tag 族按类别分三条配置（TagRiser.DuctTag / PipeTag / TrayTag），留空回退到平面 TAG 的同类主行族；
    ///   5. 清单只有两种行：一条方向行（横排/竖排二选一，恒在最上面）+ 每根立管一行主行；立管不再出表头行。
    ///   其余（Horizontal 朝向、行距递减、点起点、族解析链、日志、提交后全选）与平面 TAG 保持一致。
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class RiserTagCmd : IExternalCommand
    {
        // 引线端点安全内缩量（mm），避免端点正好落在管端头导致引线畸变
        private const double LeaderEndInsetMM = 1.0;

        /// <summary>立管判定的退化构件兜底长度（mm）：两端点距离小于此值的构件不算立管</summary>
        private const double DegenerateLengthMM = 1.0;

        // 类别处理优先级：DUCT → PIPE → TRAY（立管清单三类混排）
        private static readonly BuiltInCategory[] CategoryPriority =
        {
            BuiltInCategory.OST_DuctTags,
            BuiltInCategory.OST_PipeTags,
            BuiltInCategory.OST_CableTrayTags
        };

        private sealed class RawMep
        {
            public Element Elem;
            public Reference Ref;
            public XYZ P0;   // 世界坐标（已乘 Link 变换）
            public XYZ P1;
            public BuiltInCategory TagCategory;
            public string SystemKey = "";   // 系统名（合并判据之一，取不到 = 空串）
            public string SizeKey = "";     // 计算尺寸（合并判据之一，取不到 = 空串）
        }

        private sealed class RiserItem
        {
            public Element Host;          // 最低那一段，作为 Tag 宿主
            public Reference HostRef;
            public XYZ AxisXY;            // 立管平面位置（只用 X/Y）
            public double ZMin = double.MaxValue;
            public double ZMax = double.MinValue;
            public double SortRight;
            public double SortUp;
            public BuiltInCategory TagCategory;
            public string SystemKey = ""; // 这根立管的系统名（同位置换系统时用来区分两根）
            public string SizeKey = "";   // 这根立管的计算尺寸（同位置换管径时用来区分两根）
            public readonly List<ElementId> SegmentIds = new List<ElementId>();
        }

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            MEPLogger logger = MEPLogger.Instance;
            UIDocument uiDoc = commandData.Application.ActiveUIDocument;
            Document doc = uiDoc.Document;
            View activeView = doc.ActiveView;

            logger.StartSession("立管 TAG 清单排版（MEP）");
            var createdTagIds = new List<ElementId>();

            // 分段计时（只写日志，不参与任何判定）：卡在哪一段，读这一块就够
            var swAll = Stopwatch.StartNew();
            long msCollected = 0, msRisers = 0, msSymbols = 0, msSorted = 0, msCommitted = 0;

            try
            {
                ViewPlan viewPlan = activeView as ViewPlan;
                if (viewPlan == null)
                {
                    logger.AppendLine($"[中止] 当前视图不是平面视图：{activeView?.GetType().Name ?? "null"}");
                    logger.EndSession("视图不支持，未做任何修改");
                    InfoCenterTip.Show("立管 TAG 需要在平面视图（楼层平面 / 天花板平面）中运行。");
                    return Result.Cancelled;
                }

                RiserTagConfig cfg = RiserTagConfig.Load();
                GroupTagConfig planCfg = GroupTagConfig.Load();   // 只读：主行族回退用（立管自己的行配置在 TagRiser.*）

                // ---------- 1. 取 MEP 元素 ----------
                List<RawMep> rawMeps = CollectMepElements(uiDoc, logger);
                msCollected = swAll.ElapsedMilliseconds;
                if (rawMeps.Count == 0)
                {
                    logger.EndSession("没有选中任何 MEP 元素，退出");
                    return Result.Cancelled;
                }

                // ---------- 2. 垂直判定 ----------
                // 立管的定义只有一条：轴线在「水平面」上的投影缩成一个点。
                // 所以判定只看平面偏移，跟高差无关 —— 竖直了自然有高差，不需要拿高差当门槛。
                // 保留一个 1mm 的极小长度兜底，只用来挡「两端点几乎重合的退化构件」，正常立管永远撞不到它。
                double xyTol = UnitUtils.ConvertToInternalUnits(cfg.XYToleranceMM, UnitTypeId.Millimeters);
                double minLength = UnitUtils.ConvertToInternalUnits(DegenerateLengthMM, UnitTypeId.Millimeters);

                var verticalMeps = new List<RawMep>();
                int nonVerticalCount = 0;

                logger.AppendLine("========== 立管判定 ==========");
                logger.AppendLine($"  XY 容差 = {cfg.XYToleranceMM:F1} mm，判定规则 = 平面偏移 ≤ 容差（不计高差）");
                foreach (RawMep p in rawMeps)
                {
                    double dx = p.P1.X - p.P0.X;
                    double dy = p.P1.Y - p.P0.Y;
                    double horiz = Math.Sqrt(dx * dx + dy * dy);
                    double dz = Math.Abs(p.P1.Z - p.P0.Z);
                    bool isVertical = horiz <= xyTol && dz > minLength;

                    logger.AppendLine(
                        $"  [{CategoryLabel(p.TagCategory)}] Id={p.Elem.Id.IntegerValue} " +
                        $"平面偏移={ToMM(horiz):F1} mm 高差={ToMM(dz):F1} mm " +
                        $"系统={ShowKey(p.SystemKey)} 尺寸={ShowKey(p.SizeKey)} → {(isVertical ? "立管" : "非立管，跳过")}");

                    if (isVertical) verticalMeps.Add(p);
                    else nonVerticalCount++;
                }

                // ---------- 3. 同类别 + 同 XY 聚类（分段合并） ----------
                List<RiserItem> risers = BuildRisers(verticalMeps, xyTol, logger);
                msRisers = swAll.ElapsedMilliseconds;
                if (risers.Count == 0)
                {
                    logger.EndSession("没有识别到立管，退出");
                    InfoCenterTip.Show($"选中的 {rawMeps.Count} 个 MEP 元素里没有识别到立管（判定条件：轴线在平面上的投影偏移 ≤ {cfg.XYToleranceMM:F0}mm）。");
                    return Result.Cancelled;
                }

                // ---------- 4. Tag 族解析（按类别各解析一条） ----------
                Dictionary<string, FamilySymbol> tagSymbols = CollectTagSymbols(doc);

                var mainSyms = new Dictionary<BuiltInCategory, FamilySymbol>();
                foreach (BuiltInCategory cat in CategoryPriority)
                {
                    if (!risers.Any(r => r.TagCategory == cat)) continue;

                    var candidates = new List<string>();
                    string riserConfigured = cfg.ResolveTagName(cat);
                    if (!string.IsNullOrWhiteSpace(riserConfigured)) candidates.Add(riserConfigured);

                    string planMainName = GetPlanMainTagName(cat, planCfg);
                    if (!string.IsNullOrWhiteSpace(planMainName)) candidates.Add(planMainName);

                    mainSyms[cat] = ResolveMainTagSymbol(doc, activeView, tagSymbols, candidates, cat, logger);
                }

                if (!mainSyms.Values.Any(s => s != null))
                {
                    logger.EndSession("没有可用的 Tag 族，退出");
                    InfoCenterTip.Show("当前模型里没有可用的 MEP Tag 族（风管标记 / 管道标记 / 电缆桥架标记）。请在「立管TAG设置」里指定族，或往模型里载入对应的 Tag。");
                    return Result.Cancelled;
                }
                msSymbols = swAll.ElapsedMilliseconds;

                // ---------- 5. 排序：先按 X 分列（列容差 = 立管判定容差），列内从上到下 ----------
                XYZ viewRight = activeView.RightDirection;
                XYZ viewUp = activeView.UpDirection;
                risers = SortRisers(risers, viewRight, viewUp, xyTol, logger);

                // 清单形态：>=2 列算「多列（从左到右）」，只有 1 列算「单列（从上到下）」
                // 方向行靠它自动二选一，保证图上只出现一条方向行
                int columnCount = CountColumns(risers, xyTol);
                bool multiColumn = columnCount >= 2;
                msSorted = swAll.ElapsedMilliseconds;
                logger.AppendLine(
                    $"  清单形态：{columnCount} 列 → {(multiColumn ? "多列（从左到右）" : "单列（从上到下）")}，" +
                    $"方向行只出「{(multiColumn ? "多列" : "单列")}」那一条");

                logger.AppendLine("");
                logger.AppendLine("========== 立管清单（从左到右，三类混排） ==========");
                for (int i = 0; i < risers.Count; i++)
                {
                    RiserItem r = risers[i];
                    logger.AppendLine(
                        $"  #{i + 1} [{CategoryLabel(r.TagCategory)}] 宿主 Id={r.Host.Id.IntegerValue} " +
                        $"位置=({ToMM(r.AxisXY.X):F1}, {ToMM(r.AxisXY.Y):F1}) SortRight={ToMM(r.SortRight):F1} " +
                        $"Z=[{ToMM(r.ZMin):F0}, {ToMM(r.ZMax):F0}] 系统={ShowKey(r.SystemKey)} 尺寸={ShowKey(r.SizeKey)} 段数={r.SegmentIds.Count}");
                }
                logger.AppendLine(
                    $"  合计：输入 MEP {rawMeps.Count} 个，非立管 {nonVerticalCount} 个，合并后立管 {risers.Count} 根" +
                    $"（{string.Join(" / ", CategoryPriority.Select(c => CategoryLabel(c) + " " + risers.Count(r => r.TagCategory == c))) }）");

                // ---------- 6. 起点：一次普通拾取 ----------
                XYZ basePickPt;
                try
                {
                    basePickPt = uiDoc.Selection.PickPoint("请点击立管 TAG 清单的左上角起始位置");
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    logger.EndSession("用户取消拾取起点，未做任何修改");
                    return Result.Cancelled;
                }

                double tagPlaneZ = viewPlan.GenLevel != null ? viewPlan.GenLevel.Elevation : basePickPt.Z;
                basePickPt = new XYZ(basePickPt.X, basePickPt.Y, tagPlaneZ);
                logger.AppendLine("  起点来源 = 用户拾取");

                // 剖切高度：立管在平面里被剖切的标高，引线端点要落在这里
                double cutZ = GetCutPlaneZ(doc, viewPlan, tagPlaneZ);

                logger.AppendLine("");
                logger.AppendLine("========== 全局参数 ==========");
                logger.AppendLine($"  起始点 = {FmtXYZ(basePickPt)}");
                logger.AppendLine($"  剖切高度 cutZ = {ToMM(cutZ):F1} mm");
                logger.AppendLine($"  行距 = {cfg.LineSpacingMM:F1} mm（立管设置里的「单行行距」，组间空行不适用）");
                foreach (var kv in mainSyms.Where(kv => kv.Value != null))
                    logger.AppendLine($"  {CategoryLabel(kv.Key)} Tag 族 = {kv.Value.Family.Name}: {kv.Value.Name}");
                logger.AppendLine($"  主行引线 = {(cfg.MainHasLeader ? "是（Attached，贴立管外壁）" : "否（纯文字清单）")}");

                RiserDirectionVariant dirVariant = cfg.DirectionRow.For(multiColumn);
                string dirLabel = multiColumn ? "横排（清单多列，编号从左到右）" : "竖排（清单单列，编号从上到下）";
                logger.AppendLine(
                    $"  方向行 = {(cfg.DirectionRow.IsEmpty ? "未配置（图面不出方向行）" : dirLabel + " → " + (dirVariant.IsEmpty ? "该形态未配，跳过" : dirVariant.Describe()))}");
                logger.AppendLine("=============================");

                // ---------- 7. 建 Tag ----------
                int createdCount = 0;
                int failedCount = 0;
                long elapsedMs = 0;
                using (Transaction t = new Transaction(doc, "立管TAG清单排版"))
                {
                    t.Start();

                    var sw = Stopwatch.StartNew();
                    double lineSpacingFt = UnitUtils.ConvertToInternalUnits(cfg.LineSpacingMM, UnitTypeId.Millimeters);
                    double currentY = basePickPt.Y;

                    // 7.0 方向行：横排 / 竖排二选一，恒为清单第一行（在表头行和主行之前）
                    int dirResult = TryCreateDirectionRow(cfg.DirectionRow, multiColumn, risers, tagSymbols, mainSyms,
                                                         doc, activeView, basePickPt.X, ref currentY, lineSpacingFt,
                                                         cutZ, createdTagIds, logger);
                    if (dirResult > 0) createdCount++;
                    else if (dirResult < 0) failedCount++;

                    // 7.1 主行：一根立管一个 Tag，逐行下移
                    for (int i = 0; i < risers.Count; i++)
                    {
                        RiserItem r = risers[i];
                        XYZ createPos = new XYZ(basePickPt.X, currentY, basePickPt.Z);

                        FamilySymbol targetSym;
                        if (!mainSyms.TryGetValue(r.TagCategory, out targetSym) || targetSym == null)
                        {
                            failedCount++;
                            logger.AppendLine($"  #{i + 1} [跳过] {CategoryLabel(r.TagCategory)} 没有可用的 Tag 族，宿主 Id={r.Host.Id.IntegerValue}");
                            currentY -= lineSpacingFt;
                            continue;
                        }

                        try
                        {
                            if (!targetSym.IsActive) targetSym.Activate();

                            // 先不带引线创建：这样 Revit 一定把 Tag 头放在我们给的清单位置上。
                            // 带引线创建时 Revit 会按「引用元素 + 引线」重新摆放 Tag 头，
                            // 清单里 10 个 Tag 全挪到各自立管身上、叠成一行（历史上踩过）。引线随后再打开。
                            IndependentTag tag = IndependentTag.Create(
                                doc, targetSym.Id, activeView.Id, r.HostRef, false, TagOrientation.Horizontal, createPos);

                            if (tag == null)
                            {
                                failedCount++;
                                logger.AppendLine($"  #{i + 1} [失败] 宿主 Id={r.Host.Id.IntegerValue} IndependentTag.Create 返回 null");
                                currentY -= lineSpacingFt;
                                continue;
                            }

                            createdTagIds.Add(tag.Id);

                            // 剖切面没穿过这根立管时，引线端点只能收到管端，提示一下（该立管不属于本层，通常不该出 Tag）
                            // 用 1mm 容差：剖切高度正好等于管顶/管底时（比如本层标高 +3000 = 管顶 15500）不算越界，
                            // 否则浮点误差会让每根立管都误报一次。
                            double zTol = minLength;
                            if (cutZ < r.ZMin - zTol || cutZ > r.ZMax + zTol)
                                logger.AppendLine(
                                    $"  #{i + 1} [提示] 剖切高度 {ToMM(cutZ):F0} 不在该立管 Z 范围 " +
                                    $"[{ToMM(r.ZMin):F0}, {ToMM(r.ZMax):F0}] 内" +
                                    (cfg.MainHasLeader ? "，引线改为贴管壁（Attached），端点不受剖切高度影响。" : "，引线端点已收到管端。"));

                            // 引线：勾了总开关才加，且端点一律交给 Revit 贴管壁（Attached），不自己算点
                            if (cfg.MainHasLeader) ApplyAttachedLeader(tag, r, cutZ, createPos, logger);

                            createdCount++;
                            logger.AppendLine(
                                $"  #{i + 1} [Tag][{CategoryLabel(r.TagCategory)}] 宿主 Id={r.Host.Id.IntegerValue} " +
                                $"段数={r.SegmentIds.Count} SortRight={ToMM(r.SortRight):F1} SortUp={ToMM(r.SortUp):F1} → TagPos={FmtXYZ(createPos)}");
                        }
                        catch (Exception ex)
                        {
                            failedCount++;
                            logger.LogException($"立管 #{i + 1} 建 Tag（{CategoryLabel(r.TagCategory)}）", ex);
                        }

                        currentY -= lineSpacingFt;
                    }

                    sw.Stop();
                    elapsedMs = sw.ElapsedMilliseconds;
                    t.Commit();
                    msCommitted = swAll.ElapsedMilliseconds;
                }

                // 事务提交后再处理选中与提示（与平面 TAG 一致，避免事务未关时改选择集）
                if (cfg.SelectCreatedTags && createdTagIds.Count > 0)
                    uiDoc.Selection.SetElementIds(createdTagIds);

                logger.AppendLine("");
                logger.AppendLine("========== 计时（排查卡顿用） ==========");
                logger.AppendLine($"  总耗时        = {swAll.ElapsedMilliseconds} ms（含拾取与弹窗等待）");
                logger.AppendLine($"    取元素      = {msCollected} ms");
                logger.AppendLine($"    判定+聚类   = {msRisers - msCollected} ms（输入 {rawMeps.Count} 个，立管 {risers.Count} 根）");
                logger.AppendLine($"    族解析      = {msSymbols - msRisers} ms（含族类型收集）");
                logger.AppendLine($"    排序        = {msSorted - msSymbols} ms");
                logger.AppendLine($"    建 Tag 段   = {msCommitted - msSorted} ms（主要 = IndependentTag.Create）");
                logger.AppendLine($"    提交事务    = {swAll.ElapsedMilliseconds - msCommitted} ms");
                logger.AppendLine("======================================");

                logger.AppendLine("");
                logger.AppendLine($"========== 完成：立管 {risers.Count} 根，生成 Tag {createdCount} 个，失败 {failedCount} 个，耗时 {elapsedMs} ms ==========");
                InfoCenterTip.Show($"立管 TAG 完成：立管 {risers.Count} 根，生成 {createdCount} 个 Tag。");
                logger.EndSession("立管 TAG 完成");

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                logger.LogException("RiserTagCmd.Execute", ex);
                logger.EndSession("执行异常");
                InfoCenterTip.Show("执行失败：" + ex.Message);
                return Result.Failed;
            }
        }

        // ======================= 类别工具 =======================

        private static BuiltInCategory GetTagCategory(Element elem)
        {
            if (elem is Duct) return BuiltInCategory.OST_DuctTags;
            if (elem is Pipe) return BuiltInCategory.OST_PipeTags;
            if (elem is CableTray) return BuiltInCategory.OST_CableTrayTags;
            return BuiltInCategory.INVALID;
        }

        private static string CategoryLabel(BuiltInCategory cat)
        {
            if (cat == BuiltInCategory.OST_DuctTags) return "DUCT";
            if (cat == BuiltInCategory.OST_PipeTags) return "PIPE";
            if (cat == BuiltInCategory.OST_CableTrayTags) return "CABLE TRAY";
            return cat.ToString();
        }

        private static bool IsTagCategory(FamilySymbol sym, BuiltInCategory cat)
        {
            return sym != null && sym.Category != null && sym.Category.Id.IntegerValue == (int)cat;
        }

        // ======================= 合并判据（系统 / 尺寸） =======================

        /// <summary>
        /// 合并判据比较：任一方取不到值（空串）就视为「一致」，放行合并。
        /// 这是稳定优先的取舍 —— 族里没写尺寸 / 管段没接系统时，宁可沿用旧的
        /// 「同类别同位置就合并」行为，也不能把一根真正的立管拆成好几个 Tag。
        /// 只有两边都取到了值、且确实不同时，才判为两根不同的立管。
        /// </summary>
        private static bool SameMergeKey(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return true;
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static string ShowKey(string key)
        {
            return string.IsNullOrEmpty(key) ? "(未知)" : key;
        }

        /// <summary>系统名：MEPCurve.MEPSystem.Name。未连接系统时返回空串。</summary>
        private static string GetSystemKey(Element elem)
        {
            try
            {
                MEPCurve curve = elem as MEPCurve;
                if (curve == null) return "";

                MEPSystem system = curve.MEPSystem;
                if (system == null) return "";

                string name = system.Name;
                return string.IsNullOrWhiteSpace(name) ? "" : name.Trim();
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.AppendLine($"  [警告] 读取系统名失败（Id={elem?.Id.IntegerValue}）：{ex.Message}");
                return "";
            }
        }

        /// <summary>
        /// 尺寸：优先「计算尺寸」，再退「直径」，最后退「宽 x 高」。
        /// 全部走参数取值（不碰 Duct.Diameter 之类可能不存在的属性），取不到就返回空串。
        /// 数值统一按 mm 取值、不分地区，保证同一文档里可比。
        /// </summary>
        private static string GetSizeKey(Element elem)
        {
            try
            {
                string size = ReadSizeParam(elem, BuiltInParameter.RBS_CALCULATED_SIZE);
                if (size.Length > 0) return size;

                string diameter = ReadSizeParam(elem, BuiltInParameter.RBS_CURVE_DIAMETER_PARAM);
                if (diameter.Length > 0) return "D" + diameter;

                string width = ReadSizeParam(elem, BuiltInParameter.RBS_CURVE_WIDTH_PARAM);
                string height = ReadSizeParam(elem, BuiltInParameter.RBS_CURVE_HEIGHT_PARAM);
                if (width.Length > 0 || height.Length > 0) return width + "x" + height;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.AppendLine($"  [警告] 读取尺寸失败（Id={elem?.Id.IntegerValue}）：{ex.Message}");
            }
            return "";
        }

        private static string ReadSizeParam(Element elem, BuiltInParameter bip)
        {
            Parameter p = elem.get_Parameter(bip);
            if (p == null || !p.HasValue) return "";

            if (p.StorageType == StorageType.Double)
                return Math.Round(ToMM(p.AsDouble()), 1).ToString(CultureInfo.InvariantCulture);

            string text = p.AsString();
            if (string.IsNullOrWhiteSpace(text)) text = p.AsValueString();
            return string.IsNullOrWhiteSpace(text) ? "" : text.Trim();
        }

        // ======================= 取 MEP 元素 =======================

        // 链接拾取过滤器：filterActive=true 时只放行 targetLinkId 这一个链接实例（其余链接的元素点不到）。
        // AllowElement 宽松、AllowReference 做硬判定（实例 Id + 类别），与平面 TAG 完全一致。
        private class LinkMepSelectionFilter : ISelectionFilter
        {
            private readonly Document _doc;
            private readonly ElementId _targetLinkId;
            private readonly bool _filterActive;

            public LinkMepSelectionFilter(Document doc, ElementId targetLinkId, bool filterActive)
            {
                _doc = doc;
                _targetLinkId = targetLinkId ?? ElementId.InvalidElementId;
                _filterActive = filterActive
                    && _targetLinkId.IntegerValue != ElementId.InvalidElementId.IntegerValue;
            }

            public bool AllowElement(Element elem)
            {
                if (elem == null) return false;
                if (!_filterActive) return elem is RevitLinkInstance;

                RevitLinkInstance inst = elem as RevitLinkInstance;
                if (inst != null) return inst.Id.IntegerValue == _targetLinkId.IntegerValue;
                return true;   // 兜底：交给 AllowReference 复核
            }

            public bool AllowReference(Reference reference, XYZ position)
            {
                if (reference == null) return false;

                // 硬拦：不是锁定的那个链接实例，直接拒绝
                if (_filterActive && reference.ElementId.IntegerValue != _targetLinkId.IntegerValue) return false;

                RevitLinkInstance inst = _doc.GetElement(reference.ElementId) as RevitLinkInstance;
                Document linkDoc = inst == null ? null : inst.GetLinkDocument();
                if (linkDoc == null) return false;

                if (reference.LinkedElementId == null ||
                    reference.LinkedElementId.IntegerValue == ElementId.InvalidElementId.IntegerValue) return false;

                Element e = linkDoc.GetElement(reference.LinkedElementId);
                return e is Duct || e is Pipe || e is CableTray;
            }
        }

        private static List<RawMep> CollectMepElements(UIDocument uiDoc, MEPLogger logger)
        {
            Document doc = uiDoc.Document;
            var result = new List<RawMep>();

            // ① 优先用已选中的 MEP 元素（本图）
            ICollection<ElementId> selectedIds = uiDoc.Selection.GetElementIds();
            foreach (ElementId id in selectedIds)
            {
                Element elem = doc.GetElement(id);
                BuiltInCategory cat = GetTagCategory(elem);
                if (cat == BuiltInCategory.INVALID) continue;

                LocationCurve lc = elem.Location as LocationCurve;
                if (lc == null || lc.Curve == null)
                {
                    logger.AppendLine($"  [跳过] {CategoryLabel(cat)} Id={elem.Id.IntegerValue} 没有 LocationCurve");
                    continue;
                }

                result.Add(new RawMep
                {
                    Elem = elem,
                    Ref = new Reference(elem),
                    P0 = lc.Curve.GetEndPoint(0),
                    P1 = lc.Curve.GetEndPoint(1),
                    TagCategory = cat,
                    SystemKey = GetSystemKey(elem),
                    SizeKey = GetSizeKey(elem)
                });
            }

            if (result.Count > 0) return result;

            // 有选中集但不是 MEP：直接提示，不再弹 LINK 拾取（避免误操作）
            if (selectedIds != null && selectedIds.Count > 0)
            {
                logger.AppendLine($"  [提示] 选中了 {selectedIds.Count} 个元素，但其中没有风管/管道/桥架，退出。");
                InfoCenterTip.Show("选中的元素里没有 MEP 管线（风管 / 管道 / 电缆桥架）。");
                return result;
            }

            // ② 没有预选：先在图面拾取一批链接元素（不限定链接），返回后按归属链接个数判定是否弹窗（口径甲）
            InfoCenterTip.Show("请在 LINK 中拾取风管/管道/桥架（可多选，按空格完成）。");
            IList<Reference> refs;
            try
            {
                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    refs = uiDoc.Selection.PickObjects(
                        ObjectType.LinkedElement,
                        new LinkMepSelectionFilter(doc, ElementId.InvalidElementId, false),
                        LinkGateResult.DefaultPickPrompt);
                }
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return result;
            }

            // 拾取后门禁：按这批 Reference 命中的链接实例个数决定锁定策略；用户取消 → 返回空表退出
            LinkGateResult linkGate = LinkGate.ResolveAfterPicked(uiDoc, "立管 TAG", refs);
            if (linkGate == null || !linkGate.Proceed)
            {
                logger.AppendLine("  [链接门禁] 用户取消选择链接，命令结束。");
                return result;
            }

            // 选完链接之后链接被卸载/关闭：提前拦住，不进入解析
            if (linkGate.FilterActive && !LinkGate.IsLinkUsable(doc, linkGate.FilterLinkInstanceId))
            {
                InfoCenterTip.Show("目标链接已卸载或已关闭，请重新运行命令。");
                return result;
            }

            // 锁定之后不丢旧结果：只把不属于锁定链接的拾取项筛掉，剩下的直接进排版
            IList<Reference> scoped = LinkGate.FilterRefsToLockedLink(doc, refs, linkGate);

            // 兜底：第一轮拾取里一个都不属于锁定链接（选错了链接）→ 才在锁定链接内补拾一次
            if (linkGate.FilterActive && scoped.Count == 0)
            {
                logger.AppendLine("  → 第一轮拾取里没有属于锁定链接的元素，改为在锁定链接内补拾一次");
                IList<Reference> repicked = LinkGate.RepickInLockedLink(uiDoc, linkGate,
                    id => new LinkMepSelectionFilter(doc, id, true));

                // ESC 视为主动放弃本次排版：直接收工，不动模型
                if (repicked == null || repicked.Count == 0)
                {
                    logger.AppendLine("  → 补拾被取消，命令结束，未做任何修改。");
                    InfoCenterTip.Show("已取消拾取，本次未做任何修改。");
                    return result;
                }

                scoped = LinkGate.FilterRefsToLockedLink(doc, repicked, linkGate);
            }

            foreach (Reference reference in scoped)
            {
                RevitLinkInstance inst = doc.GetElement(reference.ElementId) as RevitLinkInstance;
                if (inst == null || reference.LinkedElementId == ElementId.InvalidElementId) continue;

                Document linkDoc = inst.GetLinkDocument();
                Element linkedElem = linkDoc?.GetElement(reference.LinkedElementId);
                BuiltInCategory cat = GetTagCategory(linkedElem);
                if (cat == BuiltInCategory.INVALID) continue;

                LocationCurve lc = linkedElem.Location as LocationCurve;
                if (lc == null || lc.Curve == null) continue;

                Transform tf = inst.GetTotalTransform();
                result.Add(new RawMep
                {
                    Elem = linkedElem,
                    Ref = reference,
                    P0 = tf.OfPoint(lc.Curve.GetEndPoint(0)),
                    P1 = tf.OfPoint(lc.Curve.GetEndPoint(1)),
                    TagCategory = cat,
                    SystemKey = GetSystemKey(linkedElem),
                    SizeKey = GetSizeKey(linkedElem)
                });
            }

            if (result.Count == 0 && linkGate.FilterActive)
            {
                logger.AppendLine($"  [提示] 锁定的链接「{linkGate.FilterLinkLabel}」里没有可用的风管 / 管道 / 桥架。");
                InfoCenterTip.Show($"锁定的「{linkGate.FilterLinkLabel}」里没有拾取到风管 / 管道 / 桥架，请重跑命令并重新拾取。");
            }

            return result;
        }

        // ======================= 清单排序 =======================

        /// <summary>
        /// 清单排序：先按视图「从左到右」把立管分列（列容差 = 立管判定容差），列内再按「从上到下」排。
        ///
        /// 为什么列内要按 Y 排：立管常常是同一列（X 只差几毫米），只按 X 排时顺序会退化成品 Id，
        /// 清单第 1 行可能指向最低的那根立管、最后一行指向最高的那根，逐行引线必然交叉打叉。
        /// 列内按从上到下排后，清单顺序与图面上下顺序一致，引线呈扇形展开、互不交叉。
        /// </summary>
        private static List<RiserItem> SortRisers(List<RiserItem> risers, XYZ viewRight, XYZ viewUp,
            double columnTolerance, MEPLogger logger)
        {
            foreach (RiserItem r in risers)
            {
                r.SortRight = r.AxisXY.DotProduct(viewRight);
                r.SortUp = r.AxisXY.DotProduct(viewUp);
            }

            var byX = risers.OrderBy(r => r.SortRight).ThenBy(r => r.Host.Id.IntegerValue).ToList();

            var columns = new List<List<RiserItem>>();
            List<RiserItem> current = null;
            double anchorX = 0;

            foreach (RiserItem r in byX)
            {
                if (current == null || (r.SortRight - anchorX) > columnTolerance)
                {
                    current = new List<RiserItem>();
                    columns.Add(current);
                    anchorX = r.SortRight;
                }
                current.Add(r);
            }

            var result = new List<RiserItem>();
            logger.AppendLine("");
            logger.AppendLine("========== 清单排序（先按列从左到右，列内从上到下） ==========");
            logger.AppendLine($"  分列容差 = {ToMM(columnTolerance):F1} mm（沿用立管判定的 XY 容差）");

            for (int i = 0; i < columns.Count; i++)
            {
                var column = columns[i]
                    .OrderByDescending(r => r.SortUp)
                    .ThenBy(r => r.Host.Id.IntegerValue)
                    .ToList();

                logger.AppendLine(
                    $"  第 {i + 1} 列：X≈{ToMM(column[0].SortRight):F1} mm，{column.Count} 根，自上而下 " +
                    string.Join(" → ", column.Select(r => r.Host.Id.IntegerValue)));

                result.AddRange(column);
            }
            return result;
        }

        // ======================= 垂直判定 + 同类别/同系统/同尺寸/同 XY 聚类 =======================

        private static List<RiserItem> BuildRisers(List<RawMep> verticalMeps, double xyTol, MEPLogger logger)
        {
            var risers = new List<RiserItem>();
            logger.AppendLine("");
            logger.AppendLine("========== 同类别 + 同系统 + 同尺寸 + 同 XY 聚类（分段合并） ==========");
            logger.AppendLine("  合并条件：类别相同 + 系统名相同 + 尺寸相同 + 平面距离 ≤ 容差（系统/尺寸取不到时视为相同）");

            foreach (RawMep p in verticalMeps.OrderBy(x => Math.Min(x.P0.Z, x.P1.Z)))
            {
                double cx = (p.P0.X + p.P1.X) * 0.5;
                double cy = (p.P0.Y + p.P1.Y) * 0.5;
                double zMin = Math.Min(p.P0.Z, p.P1.Z);
                double zMax = Math.Max(p.P0.Z, p.P1.Z);

                RiserItem hit = null;
                RiserItem samePosButDifferent = null;   // 同一位置但系统/尺寸不同：只用于日志解释为什么没合并

                foreach (RiserItem r in risers)
                {
                    // ① 不同类别（风管/管道/桥架）绝不合并且一根，避免相邻不同专业立管被吞
                    if (r.TagCategory != p.TagCategory) continue;

                    // ② 平面位置必须落在容差内（原来唯一的条件）
                    double ddx = r.AxisXY.X - cx;
                    double ddy = r.AxisXY.Y - cy;
                    if (Math.Sqrt(ddx * ddx + ddy * ddy) > xyTol) continue;

                    // ③ 系统必须一致：管井里同位置上下换专业（给水→排水、强电桥架→弱电桥架）是两根不同的管，
                    //    并成一根会把上层那根 Tag 静默丢掉。两边都取不到系统名（空串）时视为一致。
                    // ④ 尺寸必须一致：上下换管径（DN150→DN100）同理。
                    if (!SameMergeKey(r.SystemKey, p.SystemKey) || !SameMergeKey(r.SizeKey, p.SizeKey))
                    {
                        if (samePosButDifferent == null) samePosButDifferent = r;
                        continue;
                    }

                    hit = r;
                    break;
                }

                if (hit == null)
                {
                    hit = new RiserItem
                    {
                        Host = p.Elem,
                        HostRef = p.Ref,
                        AxisXY = new XYZ(cx, cy, 0),
                        TagCategory = p.TagCategory,
                        SystemKey = p.SystemKey,
                        SizeKey = p.SizeKey
                    };
                    risers.Add(hit);
                    logger.AppendLine(
                        $"  [新立管] {CategoryLabel(p.TagCategory)} 宿主 Id={p.Elem.Id.IntegerValue} " +
                        $"位置=({ToMM(cx):F1}, {ToMM(cy):F1}) Z=[{ToMM(zMin):F0}, {ToMM(zMax):F0}] " +
                        $"系统={ShowKey(p.SystemKey)} 尺寸={ShowKey(p.SizeKey)}");

                    // 同位置但系统/尺寸对不上：说明这里真有两根不同的立管，各自出一个 Tag
                    if (samePosButDifferent != null)
                        logger.AppendLine(
                            $"  [分立] 同位置已存在立管 Id={samePosButDifferent.Host.Id.IntegerValue} " +
                            $"（系统={ShowKey(samePosButDifferent.SystemKey)} 尺寸={ShowKey(samePosButDifferent.SizeKey)}），" +
                            "与本次" + $"（系统={ShowKey(p.SystemKey)} 尺寸={ShowKey(p.SizeKey)}）不同 → 各出一根 Tag，不合并");
                }
                else
                {
                    logger.AppendLine(
                        $"  [合并] {CategoryLabel(p.TagCategory)} Id={p.Elem.Id.IntegerValue} " +
                        $"Z=[{ToMM(zMin):F0}, {ToMM(zMax):F0}] 并入宿主 Id={hit.Host.Id.IntegerValue}（同类别同系统同尺寸同平面位置）");
                }

                hit.SegmentIds.Add(p.Elem.Id);
                if (zMin < hit.ZMin) hit.ZMin = zMin;
                if (zMax > hit.ZMax) hit.ZMax = zMax;
            }

            foreach (RiserItem r in risers)
            {
                if (r.ZMin > r.ZMax) { r.ZMin = 0; r.ZMax = 0; }
            }
            return risers;
        }

        // ======================= Tag 族解析 =======================

        private static Dictionary<string, FamilySymbol> CollectTagSymbols(Document doc)
        {
            var dict = new Dictionary<string, FamilySymbol>();
            var sw = Stopwatch.StartNew();

            // 一次全文档枚举：原来按 DUCT / PIPE / TRAY 各扫一遍，大模型里等于把元素表重走三次。
            // 按 Id 升序枚举，保证「文档内首个同类族」这个兜底结论每次运行都一致。
            var symbols = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .OrderBy(s => s.Id.IntegerValue);

            foreach (FamilySymbol sym in symbols)
            {
                if (sym.Category == null) continue;
                if (ToPriorityTagCategory(sym.Category.Id) == BuiltInCategory.INVALID) continue;

                string key = sym.Family.Name + ": " + sym.Name;
                if (!dict.ContainsKey(key)) dict.Add(key, sym);
            }

            sw.Stop();
            MEPLogger.Instance.AppendLine($"  [计时] Tag 族类型收集 = {sw.ElapsedMilliseconds} ms（{dict.Count} 个，单次枚举）");
            return dict;
        }

        /// <summary>只认三类 Tag 类别（其余族类型在收集阶段直接跳过，省掉建字典开销）</summary>
        private static BuiltInCategory ToPriorityTagCategory(ElementId catId)
        {
            if (catId == null) return BuiltInCategory.INVALID;

            int id = catId.IntegerValue;
            if (id == (int)BuiltInCategory.OST_DuctTags) return BuiltInCategory.OST_DuctTags;
            if (id == (int)BuiltInCategory.OST_PipeTags) return BuiltInCategory.OST_PipeTags;
            if (id == (int)BuiltInCategory.OST_CableTrayTags) return BuiltInCategory.OST_CableTrayTags;
            return BuiltInCategory.INVALID;
        }

        /// <summary>平面 TAG 里该类别的「主行族」配置值（PIPE 与 DUCT / TRAY 同口径）</summary>
        private static string GetPlanMainTagName(BuiltInCategory cat, GroupTagConfig planCfg)
        {
            if (cat == BuiltInCategory.OST_DuctTags) return planCfg.MainDuctTagSymName;
            if (cat == BuiltInCategory.OST_CableTrayTags) return planCfg.MainTrayTagSymName;

            // PIPE 以前优先读旧键 TagGroup.MainMEPTag，而 GroupTagConfig 现在只写 TagGroup.MainPipeTag，
            // 老配置里残留的 MainMEPTag 会盖掉用户刚在「TAG排版设置」里改的管道族。
            // 改成与 DUCT / TRAY 同口径：先取平面设置里的 PIPE 主行族，旧键只做兜底。
            if (!string.IsNullOrWhiteSpace(planCfg.MainPipeTagSymName)) return planCfg.MainPipeTagSymName;

            string legacy = MEPConfig.GetString("TagGroup.MainMEPTag", "");
            return string.IsNullOrWhiteSpace(legacy) ? "" : legacy.Trim();
        }

        /// <summary>
        /// 主行族解析顺序：
        ///   ① 立管设置里该类别的族（候选 1）→ ② 平面 TAG 该类别主行族（候选 2）
        ///   → ③ 视图内已有同类 Tag → ④ 文档内首个同类族
        /// </summary>
        private static FamilySymbol ResolveMainTagSymbol(Document doc, View activeView, Dictionary<string, FamilySymbol> syms,
            List<string> candidateNames, BuiltInCategory cat, MEPLogger logger)
        {
            var keys = syms.Where(kv => IsTagCategory(kv.Value, cat)).Select(kv => kv.Key).ToList();

            if (keys.Count > 0)
            {
                foreach (string name in candidateNames.Where(n => !string.IsNullOrWhiteSpace(n)))
                {
                    string note;
                    string key = TagTypeNameMatcher.Resolve(keys, name.Trim(), out note);
                    if (key != null)
                    {
                        logger.AppendLine($"  [族] {CategoryLabel(cat)} 主行族 = {key}（来源：配置{note}）");
                        return syms[key];
                    }
                    logger.AppendLine($"  [族][警告] {CategoryLabel(cat)} 配置值 \"{name}\" 未匹配到同类 Tag 族。");
                }
            }

            FamilySymbol fromView = new FilteredElementCollector(doc, activeView.Id)
                .OfClass(typeof(IndependentTag))
                .Cast<IndependentTag>()
                .Where(t => t.Category != null && t.Category.Id.IntegerValue == (int)cat)
                .OrderByDescending(t => t.Id.IntegerValue)
                .Select(t => doc.GetElement(t.GetTypeId()) as FamilySymbol)
                .FirstOrDefault(s => IsTagCategory(s, cat));

            if (fromView != null)
            {
                logger.AppendLine($"  [族] {CategoryLabel(cat)} 主行族 = {fromView.Family.Name}: {fromView.Name}（来源：视图内已有同类 Tag）");
                return fromView;
            }

            FamilySymbol fallback = keys.Count > 0 ? syms[keys[0]] : null;
            if (fallback != null)
                logger.AppendLine($"  [族] {CategoryLabel(cat)} 主行族 = {fallback.Family.Name}: {fallback.Name}（来源：兜底-文档内首个同类族）");
            else
                logger.AppendLine($"  [族][警告] {CategoryLabel(cat)} 文档里没有任何同类 Tag 族。");
            return fallback;
        }

        private static FamilySymbol ResolveRuleSymbol(Dictionary<string, FamilySymbol> syms, string ruleName,
            FamilySymbol mainSym, BuiltInCategory cat, string ruleText, MEPLogger logger)
        {
            if (!string.IsNullOrWhiteSpace(ruleName))
            {
                var keys = syms.Where(kv => IsTagCategory(kv.Value, cat)).Select(kv => kv.Key).ToList();
                if (keys.Count > 0)
                {
                    string note;
                    string key = TagTypeNameMatcher.Resolve(keys, ruleName, out note);
                    if (key != null)
                    {
                        logger.AppendLine($"  [族] 方向行 \"{ruleText}\" 用 {CategoryLabel(cat)} 族 → {key}{note}");
                        return syms[key];
                    }
                    logger.AppendLine($"  [族][警告] 方向行 \"{ruleText}\" 指定的 \"{ruleName}\" 未匹配到 {CategoryLabel(cat)} Tag 族，改跟随主行族。");
                }
            }
            if (mainSym != null) return mainSym;

            return syms.Values.FirstOrDefault(s => IsTagCategory(s, cat));
        }

        // ======================= 引线与文字 =======================

        /// <summary>立管在平面视图里的剖切高度（找不到就用视图标高兜底）</summary>
        private static double GetCutPlaneZ(Document doc, ViewPlan viewPlan, double fallback)
        {
            try
            {
                PlanViewRange range = viewPlan.GetViewRange();
                if (range == null) return fallback;

                ElementId cutLevelId = range.GetLevelId(PlanViewPlane.CutPlane);
                double offset = range.GetOffset(PlanViewPlane.CutPlane);

                Level cutLevel = null;
                if (cutLevelId != null && cutLevelId != ElementId.InvalidElementId)
                    cutLevel = doc.GetElement(cutLevelId) as Level;
                if (cutLevel == null) cutLevel = viewPlan.GenLevel;
                if (cutLevel == null) return fallback;

                return cutLevel.Elevation + offset;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.AppendLine($"  [警告] 读取剖切平面失败（改用视图标高）：{ex.Message}");
                return fallback;
            }
        }

        /// <summary>
        /// 主行引线：LeaderEndCondition = Attached，端点由 Revit 自动贴到立管外壁，不自己算点、也不调 SetLeaderEnd。
        ///
        /// 注意：SetLeaderEnd 只对 Free 端点有效，Attached 下调它会失效/抛错，所以两条分支必须互斥。
        /// 例外：个别 Tag 族不允许 Attached 时，退回原 Free 逻辑（终点落到剖切高度轴线），
        /// 保证「勾了引线」这件事总能落地，不至于因为族限制整行建不出来。
        ///
        /// 无论哪条分支，最后都要把 Tag 头拉回清单位置 —— 改引线时 Revit 有机会把 Tag 头挪到端点上去。
        /// </summary>
        private static void ApplyAttachedLeader(IndependentTag tag, RiserItem riser, double cutZ, XYZ headPos, MEPLogger logger)
        {
            try
            {
                if (!tag.HasLeader) tag.HasLeader = true;

                if (tag.CanLeaderEndConditionBeAssigned(LeaderEndCondition.Attached))
                {
                    tag.LeaderEndCondition = LeaderEndCondition.Attached;
                    RestoreTagHead(tag, headPos, logger);
                    return;
                }

                logger.AppendLine($"  [引线][提示] Tag Id={tag.Id.IntegerValue} 不支持 Attached 端点，退回 Free（终点落到剖切高度轴线）");
                ApplyLeaderEnd(tag, riser, cutZ, headPos, logger);
            }
            catch (Exception ex)
            {
                logger.AppendLine($"  [引线][警告] Tag Id={tag.Id.IntegerValue} 打开 Attached 引线失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 把 Tag 头强制拉回清单位置，并核对 Revit 到底把它放在了哪（偏差 &gt; 1mm 就记警告）。
        /// 这一步是「清单塌成一排」那个 BUG 的兜底，任何时候都不能省。
        /// </summary>
        private static void RestoreTagHead(IndependentTag tag, XYZ headPos, MEPLogger logger)
        {
            try
            {
                tag.TagHeadPosition = headPos;

                double tol = UnitUtils.ConvertToInternalUnits(1.0, UnitTypeId.Millimeters);
                if ((tag.TagHeadPosition - headPos).GetLength() > tol)
                    logger.AppendLine(
                        $"  [引线][警告] Tag Id={tag.Id.IntegerValue} Tag 头没落在清单位置：期望 {FmtXYZ(headPos)} " +
                        $"实际 {FmtXYZ(tag.TagHeadPosition)}");
            }
            catch (Exception ex)
            {
                logger.AppendLine($"  [引线][警告] Tag Id={tag.Id.IntegerValue} 复位 Tag 头失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 把 Tag 从「无引线」改成「Free 引线」，终点落到立管在剖切高度处的轴线上。
        /// 现在只在 Tag 族不支持 Attached 时作为退路调用（主行默认不加引线）。
        ///
        /// 关键约束：**Tag 头必须留在清单的排布位置**。Revit 在改引线时有机会把 Tag 头挪到引线端点上，
        /// 所以这一步先记下期望的 Tag 头位置，改完引线再强制拉回来，并核对实际位置、有偏差就写日志。
        /// </summary>
        private static void ApplyLeaderEnd(IndependentTag tag, RiserItem riser, double cutZ, XYZ headPos, MEPLogger logger)
        {
            try
            {
                if (!tag.HasLeader) tag.HasLeader = true;
                if (tag.CanLeaderEndConditionBeAssigned(LeaderEndCondition.Free))
                    tag.LeaderEndCondition = LeaderEndCondition.Free;
                else
                    logger.AppendLine($"  [引线][提示] Tag Id={tag.Id.IntegerValue} 不支持 Free 端点，保持 Attached");

                double inset = UnitUtils.ConvertToInternalUnits(LeaderEndInsetMM, UnitTypeId.Millimeters);
                double z = cutZ;
                if (z < riser.ZMin + inset) z = riser.ZMin + inset;
                if (z > riser.ZMax - inset) z = riser.ZMax - inset;
                if (riser.ZMax - riser.ZMin <= inset * 2) z = (riser.ZMin + riser.ZMax) * 0.5;

                XYZ endPoint = new XYZ(riser.AxisXY.X, riser.AxisXY.Y, z);
                IList<Reference> refs = tag.GetTaggedReferences();
                if (refs == null || refs.Count == 0) return;

                foreach (Reference rf in refs)
                {
                    try { tag.SetLeaderEnd(rf, endPoint); }
                    catch (Exception ex)
                    {
                        logger.AppendLine($"  [引线][警告] Tag Id={tag.Id.IntegerValue} 设置引线终点失败：{ex.Message}");
                    }
                }

                // 改完引线，把 Tag 头强制拉回清单位置，并核对 Revit 到底把它放在了哪
                RestoreTagHead(tag, headPos, logger);
            }
            catch (Exception ex)
            {
                logger.AppendLine($"  [引线][警告] Tag Id={tag.Id.IntegerValue} 引线处理失败：{ex.Message}");
            }
        }


        // ======================= 方向行 =======================

        /// <summary>
        /// 方向行：横排 / 竖排二选一，图上永远只出一条，且固定排在清单第一行（表头行与主行之前）。
        ///   选哪条：清单是多列（编号从左到右）用 Multi；只有一列（编号从上到下）用 Single；
        ///   族：用选中变体内宿主类别的那一条，留空回退该类别主行族 —— 这里不写文字（L TO R / T TO B 在族类型里）；
        ///   引线：按选中变体自己的勾选，勾了就 Attached 贴宿主立管外壁。
        /// 返回：1 = 建了一个，0 = 跳过（整体未配置 / 该形态没配），-1 = 失败。
        /// </summary>
        private static int TryCreateDirectionRow(RiserDirectionRow dir, bool multiColumn, List<RiserItem> risers,
            Dictionary<string, FamilySymbol> syms, Dictionary<BuiltInCategory, FamilySymbol> mainSyms,
            Document doc, View activeView, double x, ref double y, double lineSpacingFt,
            double cutZ, List<ElementId> createdIds, MEPLogger logger)
        {
            if (dir == null || dir.IsEmpty) return 0;        // 没配方向行：静默跳过，全局参数里已写明
            if (risers == null || risers.Count == 0) return 0;

            RiserDirectionVariant v = dir.For(multiColumn);
            string shape = multiColumn ? "横排（多列清单，编号从左到右）" : "竖排（单列清单，编号从上到下）";

            if (v == null || v.IsEmpty)
            {
                logger.AppendLine($"  [方向行] 本次清单是{shape}，但该形态没配方向行（三类别族都留空）→ 跳过，图面不出方向行");
                return 0;
            }

            RiserItem host = risers[0];   // 方向行永远指向清单第 1 根（编号起点）
            if (host.HostRef == null)
            {
                logger.AppendLine("  [方向行] 跳过：清单第 1 根立管没有有效引用");
                return -1;
            }

            FamilySymbol mainSym;
            mainSyms.TryGetValue(host.TagCategory, out mainSym);

            FamilySymbol sym = ResolveRuleSymbol(syms, v.ResolveTagName(host.TagCategory), mainSym,
                                                 host.TagCategory, "方向行", logger);
            if (sym == null)
            {
                logger.AppendLine($"  [方向行] 跳过：{CategoryLabel(host.TagCategory)} 没有可用 Tag 族");
                return -1;
            }

            double zPlane = doc.ActiveView.GenLevel != null ? doc.ActiveView.GenLevel.Elevation : 0;
            XYZ createPos = new XYZ(x, y, zPlane);

            try
            {
                if (!sym.IsActive) sym.Activate();

                // 一律先按「无引线」创建，Tag 头位置在创建这一刻锁定；要不要引线后面再打开
                IndependentTag tag = IndependentTag.Create(
                    doc, sym.Id, activeView.Id, host.HostRef, false, TagOrientation.Horizontal, createPos);
                if (tag == null)
                {
                    logger.AppendLine("  [方向行] 失败：IndependentTag.Create 返回 null");
                    return -1;
                }

                createdIds.Add(tag.Id);

                if (v.HasLeader) ApplyAttachedLeader(tag, host, cutZ, createPos, logger);

                logger.AppendLine(
                    $"  [方向行] {shape} → 族 {sym.Family.Name}: {sym.Name} 宿主 {CategoryLabel(host.TagCategory)} " +
                    $"Id={host.Host.Id.IntegerValue} 引线={v.HasLeader} → TagPos={FmtXYZ(createPos)}");

                y -= lineSpacingFt;
                return 1;
            }
            catch (Exception ex)
            {
                logger.LogException("方向行", ex);
                return -1;
            }
        }


        /// <summary>数一下清单一共几列（X 方向分组，列容差与排序一致）</summary>
        private static int CountColumns(List<RiserItem> risers, double columnTolerance)
        {
            if (risers == null || risers.Count == 0) return 0;

            var xs = risers.Select(r => r.SortRight).OrderBy(v => v).ToList();
            int count = 0;
            double anchor = 0;

            foreach (double xv in xs)
            {
                if (count == 0 || xv - anchor > columnTolerance)
                {
                    count++;
                    anchor = xv;
                }
            }
            return count;
        }

        // ======================= 格式化 =======================

        private static string FmtXYZ(XYZ p)
        {
            if (p == null) return "(null)";
            return $"({ToMM(p.X):F1}, {ToMM(p.Y):F1}, {ToMM(p.Z):F1}) mm";
        }

        private static double ToMM(double internalValue)
        {
            return UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.Millimeters);
        }
    }
}
