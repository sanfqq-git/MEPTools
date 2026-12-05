using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using MEPTools.Shared;

namespace MEPTools.BoxLeader
{
    /// <summary>
    /// 方形引线：选择一根或多根 MEP（本图预选 / LINK 框选），按整组外包盒生成闭合矩形框 + 两段式引线。
    /// u = 管线走向，v = 平面内垂直于走向；长边 L = D + 2·EQ 沿 v 包住整排，短边 W 沿 u 为总窄带宽。
    /// 引线接垂直于管线的侧边：先点 P1 生成 P3→P1 桩线预览，再点 P2 生成 P1→P2 尾线。
    /// 点 P2 时 P2 取用户的点击点本身（不吸附）；默认正交是指沿桩线方向微调折点 P1，
    /// 使 P1P2 尾线段严格水平或垂直；按住 Shift 取消正交，折点不动、尾线按点击方向走。
    ///
    /// 配置（MEPTools.config，前缀 Leader.*）：
    ///   Leader.W / Leader.EQ / Leader.LineStyle      几何与线样式
    ///   Leader.PickPrompt.P1 / .P2 / .Link           拾取提示
    ///   Leader.Tip.PickLink                          框选前的右上角气泡
    ///   Leader.Msg.*                                 各类提示文案
    ///   Leader.Txn.Box / .Tail / Leader.SessionTitle 撤销栏与日志标题
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class BoxLeaderCmd : IExternalCommand
    {
        // ======================= 几何退化容差（内部单位：英尺） =======================
        // 说明：这两项属于“退化判定阈值”，不是业务参数，故意不开放到配置文件，
        //       避免用户误调导致立管误判 / 零长线漏判。
        private const double VerticalDegenerateTol = 1e-6;   // ≈0.0003 mm，平面投影小于此值视为立管
        private const double SizeDegenerateTol     = 1e-9;   // ≈0.0000003 mm，尺寸小于此值视为包围盒退化
        private const double StubMinLenTol         = 1.0 / 304.8;  // 1 mm，折点微调后桩线的最短保留长度
        private const double CurveDegenerateTol    = 1e-9;   // 两端点距离小于此值视为零长线
        private const double AxisDegenerateTol     = 1e-6;   // 桩线方向在某个视图轴向的分量小于此值，视为该轴向不可解

        // ======================= 配置键（集中一处，便于热重载清缓存） =======================
        private static class K
        {
            public const string SessionTitle       = "Leader.SessionTitle";
            public const string TxnBox             = "Leader.Txn.Box";
            public const string TxnTail            = "Leader.Txn.Tail";
            public const string W                  = "Leader.W";
            public const string EQ                 = "Leader.EQ";
            public const string LineStyle          = "Leader.LineStyle";
            public const string PromptP1           = "Leader.PickPrompt.P1";
            public const string PromptP2           = "Leader.PickPrompt.P2";
            public const string PromptLink         = "Leader.PickPrompt.Link";
            public const string TipPickLink        = "Leader.Tip.PickLink";
            public const string MsgViewUnsupported = "Leader.Msg.View.Unsupported";
            public const string MsgNoHorizontal    = "Leader.Msg.NoHorizontal";
            public const string MsgSizeZero        = "Leader.Msg.SizeZero";
            public const string MsgWidthZero       = "Leader.Msg.WidthZero";
            public const string MsgNegativeConfig  = "Leader.Msg.NegativeConfig";
            public const string MsgFailed          = "Leader.Msg.Failed";
            public const string MsgDone            = "Leader.Msg.Done";
        }

        /// <summary>本命令用到的全部配置键（反射自 K，新增键不会漏清缓存）。</summary>
        private static readonly string[] ConfigKeys = typeof(K)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue())
            .ToArray();

        // ======================= 内置默认文案（配置文件缺失该项时使用） =======================
        private const string DefSessionTitle    = "方形引线";
        private const string DefTxnBox          = "方形引线-框与引线桩";
        private const string DefTxnTail         = "方形引线-尾线";
        private const string DefPromptP1        = "请点击引线落点 P1";
        private const string DefPromptP2        = "请点击引线外端点 P2";
        private const string DefPromptLink      = "请框选 LINK 中的 MEP 元素，按空格结束";
        private const string DefTipPickLink     = "请框选 LINK 文件中的多个 MEP 元素，按空格结束。";
        private const string DefViewUnsupported = "当前视图不支持方形引线，请在楼层平面 / 结构平面 / 天花板平面 / 工程平面中运行。";
        private const string DefNoHorizontal    = "所选均为立管（竖向管线），不支持方形引线，请选择水平/斜向管线。";
        private const string DefSizeZero        = "参考元素尺寸计算失败，请换一组 MEP 重试。";
        private const string DefWidthZero       = "配置项 Leader.W 必须大于 0（当前 {0}），请修改 MEPTools.config 后重试。";
        private const string DefNegativeConfig  = "配置项 {0}={1} 无效（需 ≥ 0），已按 0 处理。";
        private const string DefFailed          = "方形引线生成失败，请查看日志。";
        private const string DefDone            = "方形引线已生成（{0} 段）。日志：{1}";

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData.Application;
            UIDocument uiDoc = uiApp.ActiveUIDocument;
            Document doc = uiDoc.Document;
            View activeView = doc.ActiveView;

            // 0. 配置热重载：配置文件保存后下次运行即生效，无需重启 Revit
            string reloadInfo = RefreshConfigIfChanged();

            MEPLogger.Instance.StartSession(MEPConfig.GetString(K.SessionTitle, DefSessionTitle));
            if (!string.IsNullOrEmpty(reloadInfo))
                MEPLogger.Instance.AppendLine("[配置] " + reloadInfo);

            try
            {
                // 1. 视图类型校验：框按世界 XY 平面构造，只保证平面类视图下正确
                if (!IsSupportedPlanView(activeView))
                {
                    string viewName = activeView == null ? "null" : activeView.ViewType.ToString();
                    InfoCenterTip.Show(Fmt(MEPConfig.GetString(K.MsgViewUnsupported, DefViewUnsupported), viewName));
                    MEPLogger.Instance.AppendLine($"[退出] 视图类型 {viewName} 不支持方形引线。");
                    MEPLogger.Instance.EndSession("已取消：视图类型不支持。");
                    return Result.Cancelled;
                }

                // 2. 读取配置（缺失项回落到内置默认值）
                double wRaw = MEPConfig.GetDouble(K.W, 50.0);
                double eqRaw = MEPConfig.GetDouble(K.EQ, 50.0);
                string lineStyleName = MEPConfig.GetString(K.LineStyle, "") ?? "";

                if (wRaw < 0)
                    MEPLogger.Instance.AppendLine(Fmt(MEPConfig.GetString(K.MsgNegativeConfig, DefNegativeConfig), K.W, wRaw));
                if (eqRaw < 0)
                    MEPLogger.Instance.AppendLine(Fmt(MEPConfig.GetString(K.MsgNegativeConfig, DefNegativeConfig), K.EQ, eqRaw));

                double wFt = UnitUtils.ConvertToInternalUnits(Math.Max(0, wRaw), UnitTypeId.Millimeters);
                double eqFt = UnitUtils.ConvertToInternalUnits(Math.Max(0, eqRaw), UnitTypeId.Millimeters);

                // 框宽为 0 生成出来只剩两条竖边，属于无效输出，直接拦下
                if (wFt <= SizeDegenerateTol)
                {
                    InfoCenterTip.Show(Fmt(MEPConfig.GetString(K.MsgWidthZero, DefWidthZero), wRaw));
                    MEPLogger.Instance.AppendLine($"[退出] Leader.W={wRaw} 无效，框宽为 0。");
                    MEPLogger.Instance.EndSession("已取消：Leader.W 配置无效。");
                    return Result.Cancelled;
                }

                MEPLogger.Instance.AppendLine($"[配置] W={wRaw:F1} mm, EQ={eqRaw:F1} mm, LineStyle=\"{lineStyleName}\"");

                // 3. 取参考 MEP 整组：预选本图（可多选）；无预选则框选 LINK 内多个 MEP
                List<RefItem> items = PickReferences(uiDoc, doc);
                if (items.Count == 0)
                {
                    MEPLogger.Instance.AppendLine("[退出] 未选择有效 MEP 元素。");
                    MEPLogger.Instance.EndSession("已取消：未选择有效 MEP 元素。");
                    return Result.Cancelled;
                }

                MEPLogger.Instance.AppendLine(
                    $"[参考] 共 {items.Count} 个 MEP 元素：" +
                    string.Join("，", items.Select(i => $"{i.Element.GetType().Name} Id={i.Element.Id.IntegerValue}{(i.IsLink ? "(LINK)" : "")}")));

                // 4. 解析管线方向 u（以第一根有效水平/斜向管线为准）、法向 v；全部为立管则退出
                if (!TryGetAxes(items, activeView, out XYZ u, out XYZ v))
                {
                    InfoCenterTip.Show(MEPConfig.GetString(K.MsgNoHorizontal, DefNoHorizontal));
                    MEPLogger.Instance.EndSession("已取消：立管方向退化。");
                    return Result.Cancelled;
                }
                MEPLogger.Instance.AppendLine($"[方向] u=({FmtAxis(u)}), v=({FmtAxis(v)})");

                // 5. 整组外包盒：
                //    D 取垂直管线(v)方向的整组总宽；长边 L = D + 2·EQ（沿 v 包住整排）；
                //    W 为沿管线(u)方向的总窄带宽，接引线侧边过 P1，另一边向 MEP 中心偏 W。
                GetUnionExtent(items, u, v, out double uMin, out double uMax,
                    out double vMin, out double vMax, out XYZ groupCenter);

                // 框中心改取 v 向极值中点：两侧严格各留 EQ。
                // 原来用角点均值，多根管粗细不一时会整体偏心（一侧 70、一侧 30）。
                double groupCv = (vMin + vMax) * 0.5;

                double dFt = vMax - vMin;
                if (dFt <= SizeDegenerateTol) dFt = GetMaxSectionSize(items); // 包围盒退化时按截面尺寸兜底
                double lFt = dFt + 2.0 * eqFt;
                double halfV = lFt * 0.5;

                if (lFt <= SizeDegenerateTol)
                {
                    InfoCenterTip.Show(MEPConfig.GetString(K.MsgSizeZero, DefSizeZero));
                    MEPLogger.Instance.AppendLine($"[退出] 垂直方向尺寸为 0，D={ToMM(dFt):F1} mm。");
                    MEPLogger.Instance.EndSession("已取消：管线尺寸为 0。");
                    return Result.Cancelled;
                }

                double groupCu = groupCenter.DotProduct(u);
                MEPLogger.Instance.AppendLine(
                    $"[尺寸] D(v向整组总宽)={ToMM(dFt):F1} mm, L={ToMM(lFt):F1} mm, " +
                    $"框半长v={ToMM(halfV):F1} mm, 窄带宽W={wRaw:F1} mm");
                MEPLogger.Instance.AppendLine(
                    $"[尺寸] 框中心(v向)={groupCv:F3} ft, v范围=[{vMin:F3}, {vMax:F3}] ft, EQ={eqRaw:F1} mm");
                MEPLogger.Instance.AppendLine($"[尺寸] 整组中心={FmtXYZ(groupCenter)}");

                // 6. 先点 P1（P1 保持不动）：接引线的侧边过 P1 的 u，再向 MEP 中心方向偏移 W 得到另一边
                XYZ p1;
                try
                {
                    p1 = uiDoc.Selection.PickPoint(MEPConfig.GetString(K.PromptP1, DefPromptP1));
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    MEPLogger.Instance.EndSession("已取消：用户未点 P1。");
                    return Result.Cancelled;
                }

                double p1U = p1.DotProduct(u);
                double p1V = p1.DotProduct(v);
                bool sideNegU = (p1U - groupCu) <= 0;

                double vLo = groupCv - halfV;
                double vHi = groupCv + halfV;
                double uAttach = p1U;                                   // 接引线侧边的 u（过 P1）
                double uOther = sideNegU ? p1U + wFt : p1U - wFt;       // 另一侧边，向 MEP 中心偏 W

                // 由 (u 标量, v 标量) 还原到世界平面坐标。
                // 必须直接用正交基还原：u、v 是平面内单位正交向量，u*su + v*sv 即精确解。
                // 不能拿 groupCenter 当锚点——groupCv 取的是 v 向极值中点，与 groupCenter 的 v 分量
                // 不是同一个点，相减会留下 (groupCenter·v − groupCv) 的固定偏移，
                // 表现为整个框横向平移（实测 25mm，框边距变成一侧 25、一侧 75）。
                XYZ Pt(double su, double sv) => u.Multiply(su) + v.Multiply(sv);

                XYZ attachLo = Pt(uAttach, vLo);
                XYZ attachHi = Pt(uAttach, vHi);
                XYZ otherLo = Pt(uOther, vLo);
                XYZ otherHi = Pt(uOther, vHi);

                // P3：接引线侧边上靠近 P1 v 向的框角；P3 与 P1 同 u，桩线沿 v 垂直 MEP（单段）
                XYZ p3 = p1V >= groupCv ? attachHi : attachLo;

                MEPLogger.Instance.AppendLine(
                    $"[点位] P1={FmtXYZ(p1)} 侧边={(sideNegU ? "-u" : "+u")} P3={FmtXYZ(p3)}");
                MEPLogger.Instance.AppendLine(
                    $"[框角] 侧边(attach) {FmtXYZ(attachLo)} ~ {FmtXYZ(attachHi)}；" +
                    $"另一边(other) {FmtXYZ(otherLo)} ~ {FmtXYZ(otherHi)}");

                // 7. 解析线样式（找不到回退默认）
                GraphicsStyle lineStyle = ResolveLineStyle(doc, lineStyleName);
                double planeZ = GetViewPlaneZ(activeView);

                // 事务一：方框 4 边 + 引线桩线 P3→P1（单段，垂直 MEP），先提交给用户看效果
                int created = 0;
                DetailCurve stubCurve = null;   // 桩线句柄：P2 阶段微调折点时要改它的端点
                using (Transaction t = new Transaction(doc, MEPConfig.GetString(K.TxnBox, DefTxnBox)))
                {
                    t.Start();

                    created += CreateDetailCurve(doc, activeView, planeZ, "框边下横", attachLo, otherLo, lineStyle);
                    created += CreateDetailCurve(doc, activeView, planeZ, "框边侧边other", otherLo, otherHi, lineStyle);
                    created += CreateDetailCurve(doc, activeView, planeZ, "框边上横", attachHi, otherHi, lineStyle);
                    created += CreateDetailCurve(doc, activeView, planeZ, "框边侧边attach", attachLo, attachHi, lineStyle);
                    created += CreateDetailCurveEx(doc, activeView, planeZ, "引线P3-P1", p3, p1, lineStyle, out stubCurve);

                    t.Commit();
                }

                // 8. 再点 P2：P2 取用户点击点本身（不做吸附），正交改为沿桩线方向微调折点 P1
                //    默认正交：折点 P1 沿桩线方向（v）滑动到与 P2 对齐的位置，使 P1P2 严格水平或垂直；
                //    P1 只允许沿 v 动 —— 沿 u 动会带着框沿管线滑动，破坏“P1 定位框与管的关系”。
                //    按住 Shift = 自由模式：折点不动，尾线按点击方向直接走。
                //    用户取消 P2 则保留已生成的框与桩线（刻意设计）
                XYZ p2;
                XYZ p1Bend = p1;                 // 尾线起点（折点），正交模式下可能被微调
                bool tailCreated = false;
                try
                {
                    XYZ p2Raw = uiDoc.Selection.PickPoint(MEPConfig.GetString(K.PromptP2, DefPromptP2));
                    p2 = p2Raw;                  // P2 恒等于点击点，不再吸附

                    bool freeMode = IsShiftDown();
                    if (freeMode)
                    {
                        MEPLogger.Instance.AppendLine(
                            $"[自由] 按住 Shift：P2 {FmtXYZ(p2)}，折点 P1 不动、尾线走自由方向。");
                    }
                    else if (TryFitBendPoint(p1, p2, v, activeView, p3,
                             out XYZ bend, out string axisName, out string rejectReason))
                    {
                        p1Bend = bend;
                        MEPLogger.Instance.AppendLine(
                            $"[正交] P2 保持 {FmtXYZ(p2)}，折点 P1 {FmtXYZ(p1)} → {FmtXYZ(p1Bend)}（尾线轴向：{axisName}），" +
                            $"桩线 {ToMM(p1.DistanceTo(p3)):F1} → {ToMM(p1Bend.DistanceTo(p3)):F1} mm。");
                    }
                    else
                    {
                        // 折点挪不动（桩线会反向 / 退化 / 轴向不可解）：退回吸附 P2，保证仍出一个正交引线
                        p2 = SnapToOrtho(p2Raw, p1, activeView);
                        MEPLogger.Instance.AppendLine(
                            $"[回退] {rejectReason}，改为吸附 P2 {FmtXYZ(p2Raw)} → {FmtXYZ(p2)}，折点保持不动。");
                    }

                    using (Transaction t2 = new Transaction(doc, MEPConfig.GetString(K.TxnTail, DefTxnTail)))
                    {
                        t2.Start();

                        // 桩线端点必须先同步到新折点，否则尾线会和桩线错开
                        if (p1Bend.DistanceTo(p1) > CurveDegenerateTol &&
                            !UpdateStubEnd(doc, activeView, planeZ, stubCurve, p3, p1Bend))
                        {
                            p1Bend = p1;
                            p2 = SnapToOrtho(p2, p1, activeView);
                            MEPLogger.Instance.AppendLine(
                                $"[回退] 桩线未能同步到新折点，折点复位、尾线改为吸附 P2 → {FmtXYZ(p2)}。");
                        }

                        created += CreateDetailCurve(doc, activeView, planeZ, "引线P1-P2", p1Bend, p2, lineStyle);
                        t2.Commit();
                        tailCreated = true;
                    }
                }
                catch (Autodesk.Revit.Exceptions.OperationCanceledException)
                {
                    MEPLogger.Instance.AppendLine("[提示] 未点 P2，尾线段 P1-P2 未生成。");
                }

                MEPLogger.Instance.AppendLine(
                    $"[完成] 共生成 {created} 段详图线（尾线{(tailCreated ? "已生成" : "未生成")}）。");
                MEPLogger.Instance.Flush();
                string logName = System.IO.Path.GetFileName(MEPLogger.Instance.LogFilePath);
                InfoCenterTip.Show(Fmt(MEPConfig.GetString(K.MsgDone, DefDone), created, logName));
                MEPLogger.Instance.EndSession("完成。");
                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                MEPLogger.Instance.AppendLine("[取消] 用户终止操作。");
                MEPLogger.Instance.Flush();
                MEPLogger.Instance.EndSession("已取消。");
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("BoxLeaderCmd.Execute", ex);
                InfoCenterTip.Show(MEPConfig.GetString(K.MsgFailed, DefFailed));
                MEPLogger.Instance.EndSession("失败：" + ex.Message);
                message = ex.Message;
                return Result.Failed;
            }
        }

        // ======================= 配置热重载 =======================

        private static DateTime _cfgStampUtc = DateTime.MinValue;

        /// <summary>
        /// 配置文件写入时间发生变化时，重新读取 Leader.* 段落，免去改配置后重启 Revit。
        /// 只作用于本命令用到的键，不修改 Shared 的 MEPConfig 行为。
        /// 返回一段说明文字（无需重载时返回 null）。
        /// </summary>
        private static string RefreshConfigIfChanged()
        {
            try
            {
                string path = MEPConfig.ConfigPath;   // 首次访问会自动生成默认配置文件
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

                DateTime stamp = File.GetLastWriteTimeUtc(path);
                if (stamp == _cfgStampUtc) return null;

                // ① 先清掉本命令的键：避免“文件里已删除的键”继续沿用旧缓存值
                foreach (string key in ConfigKeys) MEPConfig.Remove(key);

                // ② 再读文件里的 Leader.* 覆盖值（规则与 MEPConfig 一致：# 与 // 为注释）
                int applied = 0;
                foreach (string line in File.ReadAllLines(path))
                {
                    string text = line.Trim();
                    if (text.Length == 0 || text.StartsWith("#") || text.StartsWith("//")) continue;
                    int idx = text.IndexOf('=');
                    if (idx <= 0) continue;

                    string key = text.Substring(0, idx).Trim();
                    if (!key.StartsWith("Leader.", StringComparison.OrdinalIgnoreCase)) continue;

                    MEPConfig.SetValue(key, text.Substring(idx + 1).Trim());
                    applied++;
                }

                _cfgStampUtc = stamp;
                return $"已重新读取 {System.IO.Path.GetFileName(path)}（{stamp.ToLocalTime():HH:mm:ss}），应用 {applied} 项。";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("[BoxLeader] 配置热重载失败：" + ex.Message);
                return "配置热重载失败，沿用当前值：" + ex.Message;
            }
        }

        // ======================= 选择 =======================

        private class RefItem
        {
            public Element Element { get; set; }
            public Transform LinkTransform { get; set; }
            public bool IsLink { get; set; }
        }

        private class LinkMEPFilter : ISelectionFilter
        {
            private readonly Document _doc;
            public LinkMEPFilter(Document doc) { _doc = doc; }

            public bool AllowElement(Element elem) => elem is RevitLinkInstance;
            public bool AllowReference(Reference reference, XYZ position)
            {
                var inst = _doc.GetElement(reference.ElementId) as RevitLinkInstance;
                var linkDoc = inst?.GetLinkDocument();
                var elem = linkDoc?.GetElement(reference.LinkedElementId);
                return IsLocalMep(elem);
            }
        }

        /// <summary>可处理的 MEP 类型：风管、管道、桥架、线管（宿主与 LINK 通用）。</summary>
        private static bool IsLocalMep(Element elem)
        {
            return elem is Pipe || elem is Duct || elem is CableTray || elem is Conduit;
        }

        private static List<RefItem> PickReferences(UIDocument uiDoc, Document doc)
        {
            var result = new List<RefItem>();

            // ① 预选：仅取本图 MEP（可多选）
            ICollection<ElementId> selectedIds = uiDoc.Selection.GetElementIds();
            if (selectedIds != null && selectedIds.Count > 0)
            {
                foreach (var id in selectedIds)
                {
                    Element elem = doc.GetElement(id);
                    if (IsLocalMep(elem))
                    {
                        result.Add(new RefItem { Element = elem, LinkTransform = null, IsLink = false });
                    }
                }
                if (result.Count > 0) return result;
            }

            // ② 无预选：框选 LINK 内多个 MEP，空格键结束（沿用共享 SpaceKeyFinisher）
            InfoCenterTip.Show(MEPConfig.GetString(K.TipPickLink, DefTipPickLink));
            try
            {
                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    IList<Reference> refs = uiDoc.Selection.PickObjects(
                        ObjectType.LinkedElement, new LinkMEPFilter(doc),
                        MEPConfig.GetString(K.PromptLink, DefPromptLink));

                    foreach (Reference reference in refs)
                    {
                        RevitLinkInstance inst = doc.GetElement(reference.ElementId) as RevitLinkInstance;
                        if (inst == null || reference.LinkedElementId == ElementId.InvalidElementId) continue;

                        Document linkDoc = inst.GetLinkDocument();
                        Element linkedElem = linkDoc?.GetElement(reference.LinkedElementId);
                        if (!IsLocalMep(linkedElem)) continue;

                        Transform tf = inst.GetTotalTransform();
                        result.Add(new RefItem { Element = linkedElem, LinkTransform = tf, IsLink = true });
                    }
                }
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return new List<RefItem>();
            }

            return result;
        }

        // ======================= 视图校验 =======================

        /// <summary>
        /// 本命令按世界 XY 平面构造框与引线，仅在平面类视图中保证正确。
        /// 剖面 / 立面 / 三维视图下 u、v 会跑出视图平面，必出歪框或建线失败，故入口拦下。
        /// </summary>
        private static bool IsSupportedPlanView(View view)
        {
            if (view == null || view.IsTemplate) return false;
            // Revit 2022 没有 ViewType.StructuralPlan：结构平面在 API 里同样是 FloorPlan（靠 Discipline 区分）
            switch (view.ViewType)
            {
                case ViewType.FloorPlan:        // 楼层平面 / 结构平面
                case ViewType.CeilingPlan:      // 天花板平面
                case ViewType.EngineeringPlan:  // 工程平面
                    return true;
                default:
                    return false;
            }
        }

        // ======================= 几何解析 =======================

        /// <summary>
        /// 以第一根有效水平/斜向管线为准，取平面投影方向 u、视图平面内法向 v。
        /// v 必须落在视图平面内：用 u × ViewDirection（叉乘结果同时垂直于 u 和视线方向，即在平面内），
        /// 不能用 viewUp × u（viewUp 本身在平面内，叉乘会跑到平面外的标高方向）。
        /// 全部为立管/无方向曲线时返回 false。
        /// </summary>
        private static bool TryGetAxes(List<RefItem> items, View view, out XYZ u, out XYZ v)
        {
            u = XYZ.Zero;
            v = XYZ.Zero;

            foreach (var item in items)
            {
                if (!(item.Element.Location is LocationCurve lc)) continue;

                XYZ start = lc.Curve.GetEndPoint(0);
                XYZ end = lc.Curve.GetEndPoint(1);
                if (item.LinkTransform != null)
                {
                    start = item.LinkTransform.OfPoint(start);
                    end = item.LinkTransform.OfPoint(end);
                }

                XYZ planar = new XYZ(end.X - start.X, end.Y - start.Y, 0.0);
                if (planar.GetLength() < VerticalDegenerateTol) continue; // 立管，跳过取下一根

                u = planar.Normalize();

                // 视图平面内的法向：u × 视线方向（结果在平面内且垂直于 u）
                XYZ viewDir = view.ViewDirection;
                v = u.CrossProduct(viewDir);
                if (v.GetLength() < VerticalDegenerateTol) v = view.UpDirection.CrossProduct(u);
                if (v.GetLength() < VerticalDegenerateTol) return false;
                v = v.Normalize();
                return true;
            }

            return false;
        }

        /// <summary>
        /// 整组外包盒：把每个元素包围盒角点（先套 bbox.Transform，再套 linkTf 变换到世界坐标）
        /// 投影到 u / v 取极值；同时累加角点 XY 质心作为整组中心。
        /// 包围盒取不到的元素，用截面尺寸按中心外扩半个截面兜底。
        /// </summary>
        private static void GetUnionExtent(List<RefItem> items, XYZ u, XYZ v,
            out double uMin, out double uMax, out double vMin, out double vMax, out XYZ center)
        {
            uMin = double.MaxValue; uMax = double.MinValue;
            vMin = double.MaxValue; vMax = double.MinValue;
            double cx = 0.0, cy = 0.0;
            int cornerCount = 0;
            bool any = false;

            foreach (var item in items)
            {
                List<XYZ> corners = GetWorldCorners(item);
                if (corners.Count == 0) continue;

                foreach (XYZ c in corners)
                {
                    double pu = c.DotProduct(u);
                    double pv = c.DotProduct(v);
                    if (pu < uMin) uMin = pu;
                    if (pu > uMax) uMax = pu;
                    if (pv < vMin) vMin = pv;
                    if (pv > vMax) vMax = pv;

                    cx += c.X;
                    cy += c.Y;
                    cornerCount++;
                    any = true;
                }
            }

            if (!any)
            {
                uMin = uMax = vMin = vMax = 0.0;
                center = XYZ.Zero;
                return;
            }

            center = new XYZ(cx / cornerCount, cy / cornerCount, 0.0);
        }

        private static List<XYZ> GetWorldCorners(RefItem item)
        {
            var corners = new List<XYZ>();
            Transform tf = item.LinkTransform;

            BoundingBoxXYZ bb = item.Element.get_BoundingBox(null);
            if (bb != null)
            {
                Transform bbTf = bb.Transform ?? Transform.Identity;
                XYZ min = bbTf.OfPoint(bb.Min);
                XYZ max = bbTf.OfPoint(bb.Max);
                if (tf != null)
                {
                    min = tf.OfPoint(min);
                    max = tf.OfPoint(max);
                }

                corners.Add(new XYZ(min.X, min.Y, min.Z));
                corners.Add(new XYZ(max.X, min.Y, min.Z));
                corners.Add(new XYZ(min.X, max.Y, min.Z));
                corners.Add(new XYZ(max.X, max.Y, min.Z));
                corners.Add(new XYZ(min.X, min.Y, max.Z));
                corners.Add(new XYZ(max.X, min.Y, max.Z));
                corners.Add(new XYZ(min.X, max.Y, max.Z));
                corners.Add(new XYZ(max.X, max.Y, max.Z));
                return corners;
            }

            // 兜底：取位置中心，按截面尺寸外扩半个截面作为角点
            XYZ center = GetWorldCenter(item);
            double section = GetElementSectionSize(item.Element);
            if (center == null || section <= 1e-9) return corners;

            double half = section * 0.5;
            corners.Add(center + new XYZ(half, half, 0));
            corners.Add(center + new XYZ(-half, half, 0));
            corners.Add(center + new XYZ(half, -half, 0));
            corners.Add(center + new XYZ(-half, -half, 0));
            return corners;
        }

        private static XYZ GetWorldCenter(RefItem item)
        {
            XYZ center = XYZ.Zero;
            if (item.Element.Location is LocationCurve lc)
            {
                center = lc.Curve.Evaluate(0.5, true);
            }
            else if (item.Element.Location is LocationPoint lp)
            {
                center = lp.Point;
            }
            if (item.LinkTransform != null) center = item.LinkTransform.OfPoint(center);
            return center;
        }

        private static double GetElementSectionSize(Element elem)
        {
            if (elem is Pipe pipe) return pipe.Diameter;
            if (elem is Duct duct) return Math.Min(duct.Width, duct.Height);
            if (elem is CableTray tray) return Math.Min(tray.Width, tray.Height);
            if (elem is Conduit conduit) return conduit.Diameter;
            return 0.0;
        }

        /// <summary>包围盒退化时：取整组最大截面尺寸作为垂直方向兜底宽度。</summary>
        private static double GetMaxSectionSize(List<RefItem> items)
        {
            double max = 0.0;
            foreach (var it in items)
            {
                double s = GetElementSectionSize(it.Element);
                if (s > max) max = s;
            }
            return max;
        }

        // ======================= 线样式与建线 =======================

        private static GraphicsStyle ResolveLineStyle(Document doc, string styleName)
        {
            if (string.IsNullOrWhiteSpace(styleName)) return null;
            string target = styleName.Trim();

            // 优先在“线样式”范围内取：对象样式 → 线（OST_Lines）的子类别。
            // 类别/子类别的图形样式可能存在同名项，先按线样式精确取，避免套错样式。
            GraphicsStyle fromLines = FindLineStyleInLinesCategory(doc, target);
            if (fromLines != null) return fromLines;

            // 兜底：全文档按名称匹配 Projection 类型的线样式（原逻辑，保持兼容）
            foreach (GraphicsStyle gs in new FilteredElementCollector(doc)
                .OfClass(typeof(GraphicsStyle))
                .Cast<GraphicsStyle>())
            {
                if (gs.GraphicsStyleType != GraphicsStyleType.Projection) continue;
                if (string.Equals(gs.Name, target, StringComparison.OrdinalIgnoreCase))
                    return gs;
            }

            MEPLogger.Instance.AppendLine($"[警告] 线样式 \"{styleName}\" 未找到，回退默认线样式。");
            return null;
        }

        /// <summary>在“对象样式 → 线”的子类别里按名称取 Projection 图形样式；取不到返回 null。</summary>
        private static GraphicsStyle FindLineStyleInLinesCategory(Document doc, string styleName)
        {
            try
            {
                Category lines = doc.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
                if (lines == null) return null;

                foreach (Category sub in lines.SubCategories)
                {
                    if (sub == null) continue;
                    if (!string.Equals(sub.Name, styleName, StringComparison.OrdinalIgnoreCase)) continue;

                    GraphicsStyle gs = sub.GetGraphicsStyle(GraphicsStyleType.Projection);
                    if (gs != null) return gs;
                }
            }
            catch
            {
                // 取不到就走兜底逻辑
            }
            return null;
        }

        /// <summary>取当前视图平面标高：平面视图取标高标高，其余视图退回视图原点 Z。</summary>
        private static double GetViewPlaneZ(View view)
        {
            if (view is ViewPlan vp && vp.GenLevel != null) return vp.GenLevel.Elevation;
            return view.Origin.Z;
        }

        private static int CreateDetailCurve(Document doc, View view, double planeZ, string label,
            XYZ p1, XYZ p2, GraphicsStyle lineStyle)
        {
            return CreateDetailCurveEx(doc, view, planeZ, label, p1, p2, lineStyle, out _);
        }

        /// <summary>同上，额外把生成的详图线带出来（桩线阶段要回头改端点）。</summary>
        private static int CreateDetailCurveEx(Document doc, View view, double planeZ, string label,
            XYZ p1, XYZ p2, GraphicsStyle lineStyle, out DetailCurve curve)
        {
            curve = null;

            // 详图线必须落在视图平面内：统一贴到平面 Z，避免 "Curve must be in the plane"
            XYZ a = new XYZ(p1.X, p1.Y, planeZ);
            XYZ b = new XYZ(p2.X, p2.Y, planeZ);

            double len = a.DistanceTo(b);
            if (len < CurveDegenerateTol)
            {
                MEPLogger.Instance.AppendLine($"[跳过] {label}：两端点重合，长度 {ToMM(len):F3} mm。");
                return 0;
            }

            try
            {
                Line line = Line.CreateBound(a, b);
                DetailCurve dc = doc.Create.NewDetailCurve(view, line);

                if (lineStyle != null)
                {
                    try { dc.LineStyle = lineStyle; }
                    catch (Exception ex)
                    {
                        MEPLogger.Instance.AppendLine($"[警告] {label} 应用线样式失败：{ex.Message}");
                    }
                }

                MEPLogger.Instance.AppendLine($"[建线] {label}，长度 {ToMM(len):F1} mm。");
                curve = dc;
                return 1;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.AppendLine($"[错误] {label} 创建失败：{ex.Message}");
                MEPLogger.Instance.LogException("CreateDetailCurve." + label, ex);
                return 0;
            }
        }

        // ======================= 正交辅助 =======================

        /// <summary>当前是否按住 Shift（正交辅助键）。</summary>
        private static bool IsShiftDown()
        {
            try
            {
                return (System.Windows.Forms.Control.ModifierKeys & System.Windows.Forms.Keys.Shift)
                       == System.Windows.Forms.Keys.Shift;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 以 anchor 为基点，把 raw 吸附到视图平面的“水平”（沿视图右向）或“垂直”（沿视图上向）方向，
        /// 取偏移量更大的那根轴，等效 CAD 的正交模式。
        /// 返回结果与 anchor 处于同一视图平面内，方向严格水平或垂直。
        /// </summary>
        private static XYZ SnapToOrtho(XYZ raw, XYZ anchor, View view)
        {
            XYZ right = view.RightDirection;
            XYZ up = view.UpDirection;
            XYZ viewDir = view.ViewDirection;

            // 去掉垂直于视图平面的分量，保证吸附结果仍落在视图平面内
            double offPlane = (raw - anchor).DotProduct(viewDir);
            XYZ flat = raw - viewDir.Multiply(offPlane);

            XYZ d = flat - anchor;
            double alongRight = d.DotProduct(right);
            double alongUp = d.DotProduct(up);

            return Math.Abs(alongRight) >= Math.Abs(alongUp)
                ? anchor + right.Multiply(alongRight)
                : anchor + up.Multiply(alongUp);
        }

        /// <summary>
        /// 默认正交模式下的“折点微调”：P2 保持不动，把折点 P1 沿桩线方向（v）滑到某个位置，
        /// 使 P1→P2 严格平行于视图右向或视图上向。
        ///
        /// 数学：P1' = P1 + t·v，要求 (P2 − P1 − t·v) 在某一根视图轴上的分量为 0。
        ///   · 尾线水平（平行 right）→ 吃掉 up 分量：t = (Δ·up)    / (v·up)
        ///   · 尾线垂直（平行 up）  → 吃掉 right 分量：t = (Δ·right) / (v·right)
        /// 两个候选都算，取 |t| 小的那个：折点位移最小，也最接近用户原本的意图方向。
        /// 某一个分母趋近 0（桩线几乎平行于那根轴）时该候选自动失效，不会算出天文数字位移。
        ///
        /// 返回 false 表示这个落点无法沿桩线微调，调用方应回退到吸附 P2。
        /// </summary>
        private static bool TryFitBendPoint(XYZ p1, XYZ p2, XYZ v, View view, XYZ p3,
            out XYZ p1New, out string axisName, out string rejectReason)
        {
            p1New = p1;
            axisName = null;
            rejectReason = null;

            XYZ right = view.RightDirection;
            XYZ up = view.UpDirection;
            XYZ viewDir = view.ViewDirection;

            // P2 先压回视图平面，再求相对 P1 的平面内偏移
            double offPlane = (p2 - p1).DotProduct(viewDir);
            XYZ d = (p2 - viewDir.Multiply(offPlane)) - p1;

            double vRight = v.DotProduct(right);
            double vUp = v.DotProduct(up);

            double bestT = 0.0;
            bool hasBest = false;
            XYZ bestPt = p1;
            string bestAxis = null;

            // 候选一：尾线平行视图右向
            if (Math.Abs(vUp) > AxisDegenerateTol)
            {
                double t = d.DotProduct(up) / vUp;
                if (!hasBest || Math.Abs(t) < Math.Abs(bestT))
                {
                    bestT = t;
                    hasBest = true;
                    bestPt = p1 + v.Multiply(t);
                    bestAxis = "水平（平行视图右向）";
                }
            }

            // 候选二：尾线平行视图上向
            if (Math.Abs(vRight) > AxisDegenerateTol)
            {
                double t = d.DotProduct(right) / vRight;
                if (!hasBest || Math.Abs(t) < Math.Abs(bestT))
                {
                    bestT = t;
                    hasBest = true;
                    bestPt = p1 + v.Multiply(t);
                    bestAxis = "垂直（平行视图上向）";
                }
            }

            if (!hasBest)
            {
                rejectReason = "桩线方向与视图两轴都重合，折点无解";
                return false;
            }

            // 桩线必须仍在 P3 外侧：方向不能反转，长度不能退化
            XYZ oldVec = p1 - p3;
            XYZ newVec = bestPt - p3;
            double newLen = newVec.GetLength();

            if (newLen < StubMinLenTol)
            {
                rejectReason = $"微调后桩线只剩 {ToMM(newLen):F1} mm";
                return false;
            }
            if (oldVec.GetLength() > CurveDegenerateTol && newVec.DotProduct(oldVec) <= 0)
            {
                rejectReason = "微调后折点越过框角，桩线会反向穿进框里";
                return false;
            }

            p1New = bestPt;
            axisName = bestAxis;
            return true;
        }

        /// <summary>
        /// 折点微调后同步桩线端点：P3 不动，只把 P1 侧端点挪到新折点。
        /// 先尝试原地改几何（元素 Id 不变）；失败再“删旧建新”。
        /// 返回 false 表示桩线同步不了，调用方必须把折点复位，否则会出现错开的断头线。
        /// </summary>
        private static bool UpdateStubEnd(Document doc, View view, double planeZ,
            DetailCurve stub, XYZ p3, XYZ p1New)
        {
            if (stub == null)
            {
                MEPLogger.Instance.AppendLine("[警告] 未拿到桩线句柄，无法同步端点。");
                return false;
            }

            XYZ a = new XYZ(p3.X, p3.Y, planeZ);
            XYZ b = new XYZ(p1New.X, p1New.Y, planeZ);
            double len = a.DistanceTo(b);
            if (len < StubMinLenTol)
            {
                MEPLogger.Instance.AppendLine($"[警告] 新桩线长度 {ToMM(len):F1} mm 不足 1 mm，放弃同步。");
                return false;
            }

            try
            {
                stub.SetGeometryCurve(Line.CreateBound(a, b), false);
                MEPLogger.Instance.AppendLine($"[改线] 桩线端点已同步到新折点，长度 {ToMM(len):F1} mm。");
                return true;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.AppendLine($"[警告] 桩线原地改几何失败：{ex.Message}，改为删旧建新。");
            }

            try
            {
                GraphicsStyle style = stub.LineStyle as GraphicsStyle;
                doc.Delete(stub.Id);
                return CreateDetailCurveEx(doc, view, planeZ, "引线P3-P1(重建)", p3, p1New, style, out _) > 0;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.AppendLine($"[错误] 桩线重建失败：{ex.Message}");
                return false;
            }
        }

        // ======================= 小工具 =======================

        /// <summary>安全格式化：配置文案里的花括号写错时不抛异常，原样返回。</summary>
        private static string Fmt(string template, params object[] args)
        {
            if (string.IsNullOrEmpty(template)) return string.Empty;
            try { return string.Format(template, args); }
            catch (FormatException) { return template; }
        }

        private static string FmtXYZ(XYZ p)
        {
            if (p == null) return "(null)";
            double x = UnitUtils.ConvertFromInternalUnits(p.X, UnitTypeId.Millimeters);
            double y = UnitUtils.ConvertFromInternalUnits(p.Y, UnitTypeId.Millimeters);
            double z = UnitUtils.ConvertFromInternalUnits(p.Z, UnitTypeId.Millimeters);
            return $"({x:F1}, {y:F1}, {z:F1}) mm";
        }

        private static string FmtAxis(XYZ v)
        {
            if (v == null) return "(null)";
            return $"{v.X:F3}, {v.Y:F3}, {v.Z:F3}";
        }

        private static double ToMM(double internalValue)
        {
            return UnitUtils.ConvertFromInternalUnits(internalValue, UnitTypeId.Millimeters);
        }
    }
}