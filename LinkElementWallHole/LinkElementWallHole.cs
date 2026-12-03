using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Drawing;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;

using MEPTools.Shared;

namespace MEPTools.LinkElementWallHole
{
    // ================================================================
    // 【1】Command：命令入口 / 用户交互 / 流程编排
    // ================================================================
    [Transaction(TransactionMode.Manual)]
    public class Command : IExternalCommand
    {
        public double OFFSET_MM;
        public string FAMILY_NAME;
        public string SYMBOL_NAME;
        public string LEVEL_NAME;
        public double CABLE_TRAY_EXTRA_HEIGHT_MM;
        public string PARAM_WIDTH_NAME;
        public string PARAM_HEIGHT_NAME;
        public string PARAM_DEPTH_NAME;
        public int TARGET_CATEGORY_ID;
        public string TARGET_CATEGORY_NAME;
        public double MATCH_TOLERANCE_MM;

        private const double MM_PER_FOOT = HoleCalc.MM_PER_FOOT;
        private const double EPS = HoleCalc.EPS;

        // 上一次成功解析过的 MEP 缓存（仅本次 Revit 会话内有效，跨命令调用保留最后一组）。
        // 仅新建流程在空选时复用；更新流程不读取。
        // 缓存存 (链接实例Id, 链接内MEP Id) 整数对，不绑定拾取会话的 Reference native 句柄，避免跨命令失效。
        private struct CachedMepRef
        {
            public ElementId LinkInstanceId;
            public ElementId LinkedElementId;
        }
        private static List<CachedMepRef> _lastMepCache;

        private static void Log(string s) => MEPLogger.Instance.AppendLine(s);
        private static string FmtMm(double ft) => HoleCalc.FmtMm(ft);
        private static string Fmt(XYZ p) => HoleCalc.Fmt(p);
        private static string FmtDir(XYZ d) => HoleCalc.FmtDir(d);
        private static string FmtOutline(Outline o) => HoleCalc.FmtOutline(o);

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiapp = commandData.Application;
            UIDocument uidoc = uiapp.ActiveUIDocument;
            Document doc = uidoc.Document;

            MEPLogger.Instance.StartSession("链接墙洞创建/更新");

            Log($"[诊断] Execute 进入，_lastMepCache = {(_lastMepCache == null ? "null" : _lastMepCache.Count.ToString())}");

            try
            {
                LoadConfig();

                // 族 / 类型 / 三个参数名任一缺失都不再靠字面量硬撑，先让用户在设置界面里选一次。
                EnsureConfigured(uidoc);

                // 类别不落盘：每次执行按当前文档里的族自动识别
                ResolveTargetCategory(doc);

                IList<Element> preSelectedHoles = GetPreSelectedHoles(uidoc);
                if (preSelectedHoles.Count > 0)
                {
                    Log($"[Command] 预选墙洞 {preSelectedHoles.Count} 个 → 更新流程。");
                    return RunUpdateBranch(doc, uidoc, preSelectedHoles);
                }
                else
                {
                    Log("[Command] 未预选墙洞 → 新建流程。");
                    return RunCreateBranch(doc, uidoc);
                }
            }
            catch (OperationCanceledException)
            {
                Log("[Command] 用户取消操作。");
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("Command.Execute", ex);
                message = ex.Message;
                return Result.Failed;
            }
            finally
            {
                MEPLogger.Instance.EndSession("命令结束");
            }
        }

        private Result RunUpdateBranch(Document doc, UIDocument uidoc, IList<Element> preSelectedHoles)
        {
            IList<Reference> pipeRefs;
            try
            {
                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    pipeRefs = uidoc.Selection.PickObjects(
                        ObjectType.LinkedElement,
                        new LinkMEPSelectionFilter(doc),
                        $"已识别预选的 {preSelectedHoles.Count} 个墙洞。\n请框选/点选要关联的 MEP\n按空格结束");
                }
            }
            catch (OperationCanceledException) { throw new Exception("未选择任何 MEP，无法更新。"); }

            if (!HoleBiz.ParsePipeReferences(doc, pipeRefs, out _, out var pipeElements, out var pipeTf))
                throw new Exception("未选中任何有效的 MEP，或它们不在同一个链接中。");

            // 成功解析后刷新缓存（供下次新建流程空选时复用）。
            CacheLastPipeRefs(pipeRefs);

            var holeRefs = preSelectedHoles.Select(h => new Reference(h)).ToList();
            return UpdateExistingHoles(doc, holeRefs, pipeElements, pipeTf);
        }

        private Result RunCreateBranch(Document doc, UIDocument uidoc)
        {
            IList<Reference> pipeRefs = null;
            try
            {
                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    pipeRefs = uidoc.Selection.PickObjects(
                        ObjectType.LinkedElement,
                        new LinkMEPSelectionFilter(doc),
                        "【新建洞 - 步骤 1 / 2】\n请选择 1~N 个需要开洞的 MEP，或直接按空格沿用上一次的 MEP\n按空格结束");
                }
            }
            catch (OperationCanceledException)
            {
                // 按空格/完成结束（含空选）→ 视为空选，交给下面的缓存复用逻辑；不在这里直接抛错。
                pipeRefs = null;
            }

            List<Element> pipeElements;
            Transform pipeTf;
            if (pipeRefs != null && pipeRefs.Count > 0)
            {
                if (!HoleBiz.ParsePipeReferences(doc, pipeRefs, out _, out pipeElements, out pipeTf))
                    throw new Exception("未选中任何有效的 MEP，或它们不在同一个链接中。");
                CacheLastPipeRefs(pipeRefs);
            }
            else
            {
                // 空选：尝试沿用上一次缓存的 MEP。
                if (!TryGetCachedPipes(doc, out pipeElements, out pipeTf))
                    throw new Exception("未选中任何有效的 MEP，且无可复用的上一次记录，请重新选择。");

                InfoCenterTip.Show($"沿用上一次的 {pipeElements.Count} 个 MEP。");
                Log($"[Command] 空选 → 复用缓存 MEP {pipeElements.Count} 个。");
            }

            Reference wallRef;
            try
            {
                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    wallRef = uidoc.Selection.PickObject(
                        ObjectType.LinkedElement,
                        new LinkWallSelectionFilter(doc),
                        "【新建洞 - 步骤 2 / 2】\n请选择 1 面需要开洞的链接墙");
                }
            }
            catch (OperationCanceledException) { throw new Exception("未选择墙，操作取消。"); }

            return CreateNewHole(doc, uidoc, wallRef, pipeElements, pipeTf);
        }

        /// <summary>
        /// 成功解析 MEP 后保存 (链接实例Id, 链接内MEP Id) 整数对，避免保存拾取会话绑定的 Reference 句柄。
        /// </summary>
        private static void CacheLastPipeRefs(IList<Reference> refs)
        {
            if (refs == null || refs.Count == 0) { _lastMepCache = null; Log("[诊断] CacheLastPipeRefs 入参为空，缓存置 null。"); return; }

            Log($"[诊断] CacheLastPipeRefs 入参 refs={refs.Count} 条。");
            var list = new List<CachedMepRef>(refs.Count);
            int idx = 0;
            foreach (Reference r in refs)
            {
                idx++;
                if (r == null) { Log($"[诊断]   #{idx} Reference 为 null，跳过。"); continue; }

                ElementId hid = null, lid = null;
                try { hid = r.ElementId; lid = r.LinkedElementId; }
                catch (Exception ex) { Log($"[诊断]   #{idx} 取 ElementId/LinkedElementId 抛异常：{ex.Message}，跳过。"); continue; }

                string hidStr = hid == null ? "null" : hid.IntegerValue.ToString();
                string lidStr = lid == null ? "null" : lid.IntegerValue.ToString();
                bool hidInvalid = hid == null || hid == ElementId.InvalidElementId;
                bool lidInvalid = lid == null || lid == ElementId.InvalidElementId;
                Log($"[诊断]   #{idx} ElementId={hidStr} LinkedElementId={lidStr}" +
                    (hidInvalid ? "（ElementId 无效）" : "") + (lidInvalid ? "（LinkedElementId 无效）" : ""));

                if (hidInvalid) continue;
                if (lidInvalid) continue;
                list.Add(new CachedMepRef { LinkInstanceId = hid, LinkedElementId = lid });
            }
            _lastMepCache = list.Count > 0 ? list : null;
            Log($"[诊断] CacheLastPipeRefs 完成，有效 {list.Count} 条，_lastMepCache = {(_lastMepCache == null ? "null" : _lastMepCache.Count.ToString())}。");
        }

        /// <summary>
        /// 校验缓存并直接返回解析好的 MEP 元素列表与链接变换；任一失效则清空缓存返回 false。
        /// 校验项：链接实例仍存在、链接文档已打开、LinkedElementId 对应元素仍是受支持 MEP、同属一个链接。
        /// </summary>
        private static bool TryGetCachedPipes(Document doc,
            out List<Element> pipeElements, out Transform pipeTf)
        {
            pipeElements = null; pipeTf = null;
            Log($"[诊断] TryGetCachedPipes 进入，缓存 = {(_lastMepCache == null ? "null" : _lastMepCache.Count.ToString())}");
            var cache = _lastMepCache;
            if (cache == null || cache.Count == 0) return false;

            RevitLinkInstance linkInst = null;
            Document linkDoc = null;

            // 第一轮：逐对校验有效性。
            foreach (CachedMepRef item in cache)
            {
                RevitLinkInstance inst = doc.GetElement(item.LinkInstanceId) as RevitLinkInstance;
                if (inst == null) { InvalidateCache(); return false; }

                if (linkInst == null)
                {
                    linkInst = inst;
                    linkDoc = inst.GetLinkDocument();
                    if (linkDoc == null) { InvalidateCache(); return false; }
                }
                else if (linkInst.Id != inst.Id)
                {
                    // 缓存内混入了不同链接，视为失效。
                    InvalidateCache(); return false;
                }

                Element e = linkDoc.GetElement(item.LinkedElementId);
                if (e == null || !HoleBiz.IsSupportedMep(e)) { InvalidateCache(); return false; }
            }

            // 第二轮：重新取出有效元素组。
            var elems = new List<Element>(cache.Count);
            foreach (CachedMepRef item in cache)
            {
                Element e = linkDoc.GetElement(item.LinkedElementId);
                if (e != null && HoleBiz.IsSupportedMep(e)) elems.Add(e);
            }

            if (elems.Count == 0) { InvalidateCache(); return false; }

            pipeElements = elems;
            pipeTf = linkInst.GetTotalTransform();
            return true;
        }

        private static void InvalidateCache()
        {
            if (_lastMepCache != null)
            {
                Log("[Command] 上一次 MEP 缓存已失效，需要重新选择。");
                _lastMepCache = null;
            }
        }

        private IList<Element> GetPreSelectedHoles(UIDocument uidoc)
        {
            List<Element> holes = new List<Element>();
            Document doc = uidoc.Document;
            foreach (ElementId id in uidoc.Selection.GetElementIds())
            {
                Element elem = doc.GetElement(id);
                if (!(elem is FamilyInstance fi)) continue;

                bool famOk = fi.Symbol?.Family?.Name == FAMILY_NAME;
                // 类别未识别（族未载入 / 无类别）时退化为只按族名匹配，避免配置迁移后认不出已有墙洞
                bool catOk = TARGET_CATEGORY_ID <= 0
                          || (fi.Category != null && fi.Category.Id.IntegerValue == TARGET_CATEGORY_ID);

                if (famOk && catOk) holes.Add(fi);
            }
            return holes;
        }

        // ==========================================================
        // 分支 A：创建新洞
        // ==========================================================
        private Result CreateNewHole(Document doc, UIDocument uidoc, Reference wallRef,
            List<Element> pipeElements, Transform pipeTf)
        {
            Log("[CreateNewHole] 开始创建新洞。");

            RevitLinkInstance wallLinkInstance = doc.GetElement(wallRef.ElementId) as RevitLinkInstance;
            if (wallLinkInstance == null) throw new Exception("未识别的墙体链接。");
            Document wallLinkDoc = wallLinkInstance.GetLinkDocument();
            if (wallLinkDoc == null) throw new Exception("墙体链接文档无法读取。");
            Wall targetWall = wallLinkDoc.GetElement(wallRef.LinkedElementId) as Wall;
            if (targetWall == null) throw new Exception("选中的不是墙。");

            LocationCurve wallLoc = targetWall.Location as LocationCurve;
            Line wallLine = wallLoc?.Curve as Line;
            if (wallLine == null) throw new Exception("仅支持直线墙");

            Transform wallTf = wallLinkInstance.GetTotalTransform();
            Line wallWorldLine = wallLine.CreateTransformed(wallTf) as Line;
            if (wallWorldLine == null) throw new Exception("墙线变换失败。");

            XYZ wallDir = wallWorldLine.Direction.Normalize();
            XYZ wallOrigin = wallWorldLine.GetEndPoint(0);
            double wallThickness = targetWall.Width;
            XYZ wallNormal = wallDir.CrossProduct(XYZ.BasisZ).Normalize();

            double minU = double.MaxValue, maxU = double.MinValue;
            double minZproj = double.MaxValue, maxZproj = double.MinValue;
            Element highestElement = null;

            // 按照用户图的逻辑，沿管线两端各延长预留偏移量，然后求截面的投影极值
            foreach (Element elem in pipeElements)
            {
                double tMinU, tMaxU, tMinZ, tMaxZ;
                if (HoleBiz.GetMepCrossSectionBoundary(elem, pipeTf, wallOrigin, wallDir, wallNormal, wallThickness, OFFSET_MM, out tMinU, out tMaxU, out tMinZ, out tMaxZ))
                {
                    if (tMinU < minU) minU = tMinU;
                    if (tMaxU > maxU) maxU = tMaxU;
                    if (tMinZ < minZproj) minZproj = tMinZ;
                    if (tMaxZ > maxZproj) { maxZproj = tMaxZ; highestElement = elem; }
                    
                    Log($"[CreateNewHole] MEP {elem.Id} 截面包络: u=[{FmtMm(tMinU)}, {FmtMm(tMaxU)}] z=[{FmtMm(tMinZ)}, {FmtMm(tMaxZ)}]");
                }
            }

            if (minU > maxU || minZproj > maxZproj)
                throw new Exception("无法计算出有效的洞口尺寸。");

            // 因为上面算出的极值已经把轴向的偏移算进去了，这里再加上正交方向的外围偏移量
            double offsetFeet = OFFSET_MM / MM_PER_FOOT;
            double width = (maxU - minU) + 2 * offsetFeet;
            double height = (maxZproj - minZproj) + 2 * offsetFeet;
            
            double trayExtra = (highestElement is CableTray) ? CABLE_TRAY_EXTRA_HEIGHT_MM / MM_PER_FOOT : 0.0;
            height += trayExtra;
            double depth = wallThickness;

            XYZ insertPt = wallOrigin + (minU + maxU) / 2 * wallDir;
            insertPt = new XYZ(insertPt.X, insertPt.Y, minZproj - offsetFeet);

            Log($"[CreateNewHole] 结果尺寸 width={FmtMm(width)} height={FmtMm(height)} depth={FmtMm(depth)} insertPt={Fmt(insertPt)}");

            FamilySymbol holeSymbol = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Family.Name == FAMILY_NAME && s.Name == SYMBOL_NAME);

            if (holeSymbol == null)
            {
                TaskDialog dialog = new TaskDialog("未找到墙洞族");
                dialog.MainInstruction = "当前项目未找到指定的墙洞族";
                dialog.MainContent = $"配置族：{FAMILY_NAME} - {SYMBOL_NAME}\n\n是否立即打开设置界面重新选择族？";
                dialog.CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No;

                if (dialog.Show() == TaskDialogResult.Yes)
                {
                    using (var form = new WallHoleConfigForm(doc, this, uidoc))
                    {
                        if (form.ShowDialog() == DialogResult.OK)
                        {
                            holeSymbol = new FilteredElementCollector(doc)
                                .OfClass(typeof(FamilySymbol))
                                .Cast<FamilySymbol>()
                                .FirstOrDefault(s => s.Family.Name == FAMILY_NAME && s.Name == SYMBOL_NAME);
                            if (holeSymbol == null) throw new Exception("设置完成，但仍然找不到选定的族。");
                        }
                        else throw new Exception("用户取消了设置。");
                    }
                }
                else throw new Exception($"未找到族：{FAMILY_NAME}。");
            }

            Level level = FindLevelFor(doc, insertPt.Z);

            using (Transaction tran = new Transaction(doc, "创建链接墙洞"))
            {
                tran.Start();
                if (!holeSymbol.IsActive) holeSymbol.Activate();

                FamilyInstance hole = doc.Create.NewFamilyInstance(
                    insertPt, holeSymbol, level,
                    Autodesk.Revit.DB.Structure.StructuralType.NonStructural);

                if (!(hole.Location is LocationPoint))
                    throw new Exception($"族 '{FAMILY_NAME}' 不是基于标高的可自由放置族。请更换族。");

                ElementId holeId = hole.Id;
                HoleBiz.RotateToWall(doc, holeId, wallDir, insertPt);

                FamilyInstance holeAfter = doc.GetElement(holeId) as FamilyInstance;
                
                bool okDepth = HoleBiz.SetParam(holeAfter, PARAM_DEPTH_NAME, depth);
                bool okWidth = HoleBiz.SetParam(holeAfter, PARAM_WIDTH_NAME, width);
                bool okHeight = HoleBiz.SetParam(holeAfter, PARAM_HEIGHT_NAME, height);

                if (!okWidth || !okHeight || !okDepth)
                {
                    tran.RollBack();
                    throw new Exception(
                        $"墙洞族缺少可写参数！\n" +
                        $"当前族：{FAMILY_NAME}-{SYMBOL_NAME}\n" +
                        $"宽度参数 '{PARAM_WIDTH_NAME}' 写入{(okWidth ? "成功" : "失败")}\n" +
                        $"高度参数 '{PARAM_HEIGHT_NAME}' 写入{(okHeight ? "成功" : "失败")}\n" +
                        $"深度参数 '{PARAM_DEPTH_NAME}' 写入{(okDepth ? "成功" : "失败")}\n" +
                        $"请打开面板设置确认参数名是否正确。");
                }

                // 【诊断】写参数之后，族实际生成的三向尺寸是多少（沿墙 / 竖直 / 墙厚）。只读，不影响流程。
                doc.Regenerate();
                FamilyInstance holeCheck = doc.GetElement(holeId) as FamilyInstance;
                BoundingBoxXYZ hb = holeCheck == null ? null : holeCheck.get_BoundingBox(null);
                if (hb != null)
                {
                    double sWall = HoleBiz.ExtentAlong(hb, wallDir);
                    double sVert = hb.Max.Z - hb.Min.Z;
                    double sThk = HoleBiz.ExtentAlong(hb, wallNormal);

                    Log($"[开墙洞] 实测 族={FAMILY_NAME} : {SYMBOL_NAME}" +
                        $"  沿墙={FmtMm(sWall)}（目标宽 {FmtMm(width)}）" +
                        $"  竖直={FmtMm(sVert)}（目标高 {FmtMm(height)}）" +
                        $"  墙厚={FmtMm(sThk)}（目标深 {FmtMm(depth)}）");
                }

                tran.Commit();
            }

            return Result.Succeeded;
        }

        // ==========================================================
        // 分支 B：更新现有洞
        // ==========================================================
        private Result UpdateExistingHoles(Document doc, IList<Reference> holeRefs,
            List<Element> pipeElements, Transform pipeTf)
        {
            using (Transaction tran = new Transaction(doc, "根据MEP更新墙洞"))
            {
                tran.Start();
                int updated = 0;
                int skippedNoMatch = 0;
                int paramWriteFailCount = 0;

                foreach (Reference hr in holeRefs)
                {
                    FamilyInstance hole = doc.GetElement(hr.ElementId) as FamilyInstance;
                    if (hole == null) { skippedNoMatch++; continue; }
                    
                    LocationPoint lp = hole.Location as LocationPoint;
                    if (lp == null) continue;

                    XYZ hand = hole.HandOrientation;
                    XYZ facing = hole.FacingOrientation;
                    XYZ wallDir;
                    if (Math.Abs(hand.Z) < 0.01) wallDir = new XYZ(hand.X, hand.Y, 0).Normalize();
                    else if (Math.Abs(facing.Z) < 0.01) wallDir = new XYZ(-facing.Y, facing.X, 0).Normalize();
                    else
                    {
                        var proj = new XYZ(hand.X, hand.Y, 0);
                        wallDir = proj.GetLength() > EPS ? proj.Normalize() : XYZ.BasisX;
                    }
                    XYZ wallNormal = wallDir.CrossProduct(XYZ.BasisZ).Normalize();

                    // 匹配管线
                    Dictionary<Element, Outline> pipeOutlines = new Dictionary<Element, Outline>();
                    foreach (var pipe in pipeElements)
                    {
                        BoundingBoxXYZ pb = pipe.get_BoundingBox(null);
                        if (pb != null) pipeOutlines[pipe] = HoleCalc.GetWorldOutline(pb, pipeTf);
                    }

                    List<Element> relatedPipes = (holeRefs.Count == 1) 
                        ? pipeElements 
                        : HoleBiz.MatchPipesToHole(hole, pipeOutlines, MATCH_TOLERANCE_MM);

                    if (relatedPipes.Count == 0) { skippedNoMatch++; continue; }

                    // 更新时，墙厚通常取自洞族的深度参数
                    double wallThickness = hole.LookupParameter(PARAM_DEPTH_NAME)?.AsDouble() ?? 0.2;
                    
                    XYZ wallOrigin = new XYZ(lp.Point.X, lp.Point.Y, 0);
                    double minU = double.MaxValue, maxU = double.MinValue;
                    double minZ = double.MaxValue, maxZ = double.MinValue;
                    Element highestElement = null;

                    foreach (var pipe in relatedPipes)
                    {
                        double tMinU, tMaxU, tMinZ, tMaxZ;
                        if (HoleBiz.GetMepCrossSectionBoundary(pipe, pipeTf, wallOrigin, wallDir, wallNormal, wallThickness, OFFSET_MM, out tMinU, out tMaxU, out tMinZ, out tMaxZ))
                        {
                            if (tMinU < minU) minU = tMinU;
                            if (tMaxU > maxU) maxU = tMaxU;
                            if (tMinZ < minZ) minZ = tMinZ;
                            if (tMaxZ > maxZ) { maxZ = tMaxZ; highestElement = pipe; }
                        }
                    }

                    if (minU > maxU || minZ > maxZ) { skippedNoMatch++; continue; }

                    double offsetFeet = OFFSET_MM / MM_PER_FOOT;
                    double width = (maxU - minU) + 2 * offsetFeet;
                    double height = (maxZ - minZ) + 2 * offsetFeet;
                    double trayExtra = (highestElement is CableTray) ? CABLE_TRAY_EXTRA_HEIGHT_MM / MM_PER_FOOT : 0.0;
                    height += trayExtra;

                    double depth = wallThickness;
                    if (depth <= 0.0) depth = 200.0 / MM_PER_FOOT;

                    bool okW = HoleBiz.SetParam(hole, PARAM_WIDTH_NAME, width);
                    bool okH = HoleBiz.SetParam(hole, PARAM_HEIGHT_NAME, height);
                    bool okD = HoleBiz.SetParam(hole, PARAM_DEPTH_NAME, depth);

                    if (!okW || !okH || !okD)
                    {
                        paramWriteFailCount++;
                        skippedNoMatch++;
                        continue;
                    }

                    XYZ posNow = (hole.Location as LocationPoint)?.Point ?? lp.Point;
                    XYZ targetXY = wallOrigin + ((minU + maxU) / 2) * wallDir;
                    XYZ targetPos = new XYZ(targetXY.X, targetXY.Y, minZ - offsetFeet);
                    XYZ delta = targetPos - posNow;
                    if (delta.GetLength() > EPS)
                        ElementTransformUtils.MoveElement(doc, hole.Id, delta);

                    updated++;
                }

                tran.Commit();
                if (updated == 0)
                {
                    throw new Exception($"未更新任何墙洞。\n" +
                        $"可能原因：空间不重叠，或族缺少可写参数（失败 {paramWriteFailCount} 个）。");
                }
            }
            return Result.Succeeded;
        }

        // ==========================================================
        // 配置读写
        // ==========================================================

        /// <summary>族与类型是否都已配置且非空。</summary>
        public bool HasFamily
        {
            get { return !string.IsNullOrWhiteSpace(FAMILY_NAME) && !string.IsNullOrWhiteSpace(SYMBOL_NAME); }
        }

        /// <summary>宽 / 高 / 深三个参数名是否都已配置。</summary>
        public bool HasParamNames
        {
            get
            {
                return !string.IsNullOrWhiteSpace(PARAM_WIDTH_NAME)
                    && !string.IsNullOrWhiteSpace(PARAM_HEIGHT_NAME)
                    && !string.IsNullOrWhiteSpace(PARAM_DEPTH_NAME);
            }
        }

        /// <summary>在本文档里按配置的族名 + 类型名找族类型；找不到返回 null。</summary>
        public FamilySymbol FindSymbolInDoc(Document doc)
        {
            if (doc == null || !HasFamily) return null;

            return new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Family != null && s.Family.Name == FAMILY_NAME && s.Name == SYMBOL_NAME);
        }

        /// <summary>
        /// 运行期识别目标类别：按已配置的族 + 类型在当前文档里取 FamilySymbol，用它的 Category 回填。
        /// 不再从配置文件读类别（换族 / 换项目不会残留旧类别）。识别不到时置 -1，预选识别退化为只按族名。
        /// </summary>
        public void ResolveTargetCategory(Document doc)
        {
            TARGET_CATEGORY_ID = -1;
            TARGET_CATEGORY_NAME = "";

            FamilySymbol symbol = FindSymbolInDoc(doc);
            if (symbol == null)
            {
                Log($"[类别] 族 / 类型不在当前文档（{FAMILY_NAME} : {SYMBOL_NAME}）→ 类别未识别，预选墙洞只按族名匹配。");
                return;
            }

            if (symbol.Category == null)
            {
                Log($"[类别] 族 {FAMILY_NAME} : {SYMBOL_NAME} 没有类别（FamilyCategory 为空）→ 类别未识别。");
                return;
            }

            TARGET_CATEGORY_ID = symbol.Category.Id.IntegerValue;
            TARGET_CATEGORY_NAME = symbol.Category.Name;
            Log($"[类别] 按族自动识别：{TARGET_CATEGORY_NAME}（{TARGET_CATEGORY_ID}）");
        }

        /// <summary>
        /// 开孔前自检：族 / 类型 / 三个参数名任一缺失（或族在本文档里找不到）就先弹【墙洞设置】。
        /// 不再用任何字面量兜底，缺配置就直接报错退出。
        /// </summary>
        private void EnsureConfigured(UIDocument uidoc)
        {
            Document doc = uidoc.Document;
            FamilySymbol symbol = HasFamily ? FindSymbolInDoc(doc) : null;

            if (symbol != null && HasParamNames) return;

            string title = "墙洞族未就绪";
            string instruction;
            string content;

            if (symbol == null)
            {
                instruction = HasFamily ? "当前项目未找到指定的墙洞族" : "尚未配置墙洞族 / 类型";
                content = HasFamily
                    ? $"配置族：{FAMILY_NAME} - {SYMBOL_NAME}\n\n是否立即打开【墙洞设置】重新选择族？"
                    : "首次使用需要先指定：墙洞族、族类型、放置标高、宽/高/深参数名。\n\n是否立即打开【墙洞设置】？";
            }
            else
            {
                instruction = "墙洞的宽 / 高 / 深参数名未配置";
                content = $"当前族：{FAMILY_NAME} - {SYMBOL_NAME}\n" +
                          "请为该族指定 宽度（沿墙方向）/ 高度（竖直）/ 深度（墙厚）三个参数名。" +
                          "\n\n是否立即打开【墙洞设置】？";
            }

            TaskDialog dialog = new TaskDialog(title);
            dialog.MainInstruction = instruction;
            dialog.MainContent = content;
            dialog.CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No;

            if (dialog.Show() != TaskDialogResult.Yes)
                throw new Exception("未配置可用的墙洞族或参数名，已退出。请先运行【墙洞设置】。");

            if (!WallHoleSettingsFlow.Show(uidoc, this))
                throw new Exception("用户取消了墙洞设置。");

            if (FindSymbolInDoc(doc) == null)
                throw new Exception($"设置完成，但仍然找不到选定的墙洞族：{FAMILY_NAME} - {SYMBOL_NAME}");
            if (!HasParamNames)
                throw new Exception("设置完成，但宽 / 高 / 深参数名仍不完整，已退出。");
        }

        /// <summary>
        /// 取放置用的参照标高：配置了标高名就按名字找，找不到（换项目后常见）回落取离插入点最近的标高；
        /// 未配置（空）时同样取最近标高。
        /// </summary>
        private Level FindLevelFor(Document doc, double targetZ)
        {
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            if (levels.Count == 0) throw new Exception("当前项目中没有可用标高，无法放置墙洞族。");

            Level nearest = levels.OrderBy(l => Math.Abs(l.Elevation - targetZ)).First();

            if (!string.IsNullOrWhiteSpace(LEVEL_NAME))
            {
                Level lv = levels.FirstOrDefault(l => l.Name == LEVEL_NAME);
                if (lv != null) return lv;

                Log($"[标高] 配置的标高名 “{LEVEL_NAME}” 在当前项目里找不到 → 回落最近标高：{nearest.Name}（{FmtMm(nearest.Elevation)}）");
                return nearest;
            }

            Log($"[标高] 未配置标高名 → 取最近标高：{nearest.Name}（{FmtMm(nearest.Elevation)}）");
            return nearest;
        }
        public void LoadConfig()
        {
            OFFSET_MM = 100.0;
            // 族 / 类型 / 标高 / 三个参数名一律不内置字面量：由【墙洞设置】从当前文档的实际族与标高里选
            FAMILY_NAME = ""; SYMBOL_NAME = "";
            LEVEL_NAME = ""; CABLE_TRAY_EXTRA_HEIGHT_MM = 0.0;
            PARAM_WIDTH_NAME = ""; PARAM_HEIGHT_NAME = ""; PARAM_DEPTH_NAME = "";
            // 类别不再落盘：-1 表示未识别，运行期按所选族的 FamilySymbol.Category 派生
            TARGET_CATEGORY_ID = -1; TARGET_CATEGORY_NAME = "";
            MATCH_TOLERANCE_MM = 300.0;

            try
            {
                string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location), "config.txt");
                if (System.IO.File.Exists(path))
                {
                    var validLines = System.IO.File.ReadAllLines(path)
                        .Select(l => { int idx = l.IndexOf('#'); return idx >= 0 ? l.Substring(0, idx).Trim() : l.Trim(); })
                        .Where(l => !string.IsNullOrEmpty(l)).ToList();

                    if (validLines.Count >= 5)
                    {
                        if (double.TryParse(validLines[0], out double off)) OFFSET_MM = off;
                        FAMILY_NAME = validLines[1]; SYMBOL_NAME = validLines[2]; LEVEL_NAME = validLines[3];
                        if (double.TryParse(validLines[4], out double tray)) CABLE_TRAY_EXTRA_HEIGHT_MM = tray;

                        if (validLines.Count > 5 && !string.IsNullOrEmpty(validLines[5])) PARAM_WIDTH_NAME = validLines[5];
                        if (validLines.Count > 6 && !string.IsNullOrEmpty(validLines[6])) PARAM_HEIGHT_NAME = validLines[6];
                        if (validLines.Count > 7 && !string.IsNullOrEmpty(validLines[7])) PARAM_DEPTH_NAME = validLines[7];

                        // [8] 是历史遗留的类别行（现已不落盘，写入时留 “-” 占位），读取时忽略

                        if (validLines.Count > 9 && double.TryParse(validLines[9], out double tol) && tol > 0) MATCH_TOLERANCE_MM = tol;
                    }
                }
            }
            catch { }
        }

        public void SaveConfigToFile()
        {
            try
            {
                string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location), "config.txt");
                var lines = new List<string>
                {
                    "# ============================================================",
                    "# [1]四周偏移(mm) [2]族 [3]类型 [4]标高(留空=最近标高) [5]桥架附加高(mm)",
                    "# [6]宽参数 [7]高参数 [8]深参数 [9]占位(类别已不落盘，写 -) [10]关联容差(mm)",
                    "# 族要求文档路径在 MEPTools.config 的 HoleRequirement.DocPath，地孔与墙洞共用一份。",
                    "# ============================================================",
                    OFFSET_MM.ToString(), FAMILY_NAME, SYMBOL_NAME, LEVEL_NAME, CABLE_TRAY_EXTRA_HEIGHT_MM.ToString(),
                    PARAM_WIDTH_NAME, PARAM_HEIGHT_NAME, PARAM_DEPTH_NAME, "-", MATCH_TOLERANCE_MM.ToString()
                };
                System.IO.File.WriteAllLines(path, lines);
            }
            catch { }
        }

        // ============== 选择过滤器 ==============
        private class LinkMEPSelectionFilter : ISelectionFilter
        {
            private readonly Document _doc;
            public LinkMEPSelectionFilter(Document doc) { _doc = doc; }
            public bool AllowElement(Element elem) => elem is RevitLinkInstance;
            public bool AllowReference(Reference reference, XYZ position)
            {
                var inst = _doc.GetElement(reference.ElementId) as RevitLinkInstance;
                var doc = inst?.GetLinkDocument();
                var elem = doc?.GetElement(reference.LinkedElementId);
                return HoleBiz.IsSupportedMep(elem);
            }
        }

        private class LinkWallSelectionFilter : ISelectionFilter
        {
            private readonly Document _doc;
            public LinkWallSelectionFilter(Document doc) { _doc = doc; }
            public bool AllowElement(Element elem) => elem is RevitLinkInstance;
            public bool AllowReference(Reference reference, XYZ position)
            {
                var inst = _doc.GetElement(reference.ElementId) as RevitLinkInstance;
                var doc = inst?.GetLinkDocument();
                var elem = doc?.GetElement(reference.LinkedElementId);
                return elem is Wall || elem?.Category?.Id.IntegerValue == (int)BuiltInCategory.OST_Walls;
            }
        }
    }

    // ================================================================
    // 【1.5】独立命令入口：打开设置界面
    // ================================================================
    [Transaction(TransactionMode.Manual)]
    public class Cmd_WallHoleSettings : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            var mainCmd = new Command();
            mainCmd.LoadConfig();
            mainCmd.ResolveTargetCategory(uidoc == null ? null : uidoc.Document);

            if (WallHoleSettingsFlow.Show(uidoc, mainCmd))
                InfoCenterTip.Show("配置已保存！");

            return Result.Succeeded;
        }
    }

    // ================================================================
    // 【1.5b】设置界面流程：支持“从模型选择已有墙洞”后带原内容重开窗体
    // ================================================================
    internal static class WallHoleSettingsFlow
    {
        /// <summary>
        /// 打开【墙洞设置】。用户点“从模型选择”时窗体先关（模态下无法拾取），
        /// 拾取完按所选实例回填族 / 类型 / 三个参数名，再带着已填内容重开。
        /// 返回 true = 已保存；false = 用户取消。
        /// </summary>
        public static bool Show(UIDocument uidoc, Command cmd)
        {
            while (true)
            {
                DialogResult r;

                using (var form = new WallHoleConfigForm(uidoc == null ? null : uidoc.Document, cmd, uidoc))
                {
                    r = form.ShowDialog();

                    if (r == DialogResult.OK) return true;
                    if (r != DialogResult.Retry) return false;      // 取消

                    form.ApplyToCommand();                          // 已填内容先写回内存（不落盘）
                }

                FamilyInstance picked = PickHoleInstance(uidoc);
                if (picked == null || picked.Symbol == null || picked.Symbol.Family == null)
                    continue;                                       // 拾取被取消：原样重开

                cmd.FAMILY_NAME = picked.Symbol.Family.Name;
                cmd.SYMBOL_NAME = picked.Symbol.Name;

                List<string> cands = HoleBiz.CollectInstanceLengthParams(
                    uidoc.Document, cmd.FAMILY_NAME, cmd.SYMBOL_NAME);

                string w, h, d;
                HoleBiz.GuessParamNames(picked, cands, out w, out h, out d);

                if (!string.IsNullOrWhiteSpace(w)) cmd.PARAM_WIDTH_NAME = w;
                if (!string.IsNullOrWhiteSpace(h)) cmd.PARAM_HEIGHT_NAME = h;
                if (!string.IsNullOrWhiteSpace(d)) cmd.PARAM_DEPTH_NAME = d;
            }
        }

        private static FamilyInstance PickHoleInstance(UIDocument uidoc)
        {
            if (uidoc == null) return null;

            try
            {
                Reference r = uidoc.Selection.PickObject(
                    ObjectType.Element,
                    new AnyFamilyInstanceFilter(uidoc.Document),
                    "请点选一个已有的墙洞实例\n（用于识别它的族、类型与三个参数名）");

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
            if (reference == null || _doc == null) return false;
            Element e = _doc.GetElement(reference.ElementId);
            return e is FamilyInstance;
        }
    }

    // ================================================================
    // 【1.6】UI 设置窗体
    // ================================================================
    public class WallHoleConfigForm : MEPTools.Shared.SpaceSubmitForm
    {
        private Document _doc;
        private Command _cmd;
        private readonly UIDocument _uidoc;

        private NumericUpDown nudOffset, nudTrayExtra, nudTolerance;
        private System.Windows.Forms.ComboBox cmbFamily, cmbSymbol, cmbLevel;
        private System.Windows.Forms.ComboBox cmbParamWidth, cmbParamHeight, cmbParamDepth;
        private Button btnPick;
        private Label lblParamHint;
        private Label lblCategory;
        private System.Windows.Forms.TextBox txtDocPath;
        private Button btnDocBrowse, btnDocOpen;

        private List<string> _allLevels = new List<string>();
        private bool _suppressLevelFilter;

        public WallHoleConfigForm(Document doc, Command cmd, UIDocument uidoc = null)
        {
            _doc = doc; _cmd = cmd; _uidoc = uidoc;
            InitializeComponent();
            LoadRevitData();
            LoadConfigData();
            RefreshParamCandidates();
        }

        private void InitializeComponent()
        {
            this.Text = "墙洞工具 - 参数设置";
            this.Size = new System.Drawing.Size(540, 660);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.MaximizeBox = false; this.MinimizeBox = false;

            int labelX = 25, inputX = 160, y = 20, gap = 36;
            ToolTip tip = new ToolTip { AutoPopDelay = 8000, InitialDelay = 200 };

            AddLabel("四周预留偏移(mm):", labelX, y);
            nudOffset = new NumericUpDown { Location = new System.Drawing.Point(inputX, y), Width = 230, Maximum = 1000, DecimalPlaces = 1 };
            tip.SetToolTip(nudOffset, "开出的洞口尺寸比管线大出来的边距。\n例如填 100，斜穿时沿轴线两端各延长100。");
            this.Controls.Add(nudOffset); y += gap;

            AddLabel("桥架附加高(mm):", labelX, y);
            nudTrayExtra = new NumericUpDown { Location = new System.Drawing.Point(inputX, y), Width = 230, Maximum = 1000, DecimalPlaces = 1 };
            tip.SetToolTip(nudTrayExtra, "如果在最高处遇到的是桥架（而不是管道或风管），\n顶部额外增加的高度。");
            this.Controls.Add(nudTrayExtra); y += gap;

            AddLabel("空间关联范围(mm):", labelX, y);
            nudTolerance = new NumericUpDown { Location = new System.Drawing.Point(inputX, y), Width = 230, Maximum = 5000, DecimalPlaces = 1 };
            tip.SetToolTip(nudTolerance, "更新多个墙洞时，程序会在洞口周围多大范围内寻找管线。\n如果管线离洞口太远（超过这个范围），则不会被关联更新。\n一般保持 300 即可。");
            this.Controls.Add(nudTolerance); y += gap + 10;

            AddLabel("墙洞族 (Family):", labelX, y);
            cmbFamily = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList };
            cmbFamily.SelectedIndexChanged += CmbFamily_SelectedIndexChanged;
            this.Controls.Add(cmbFamily); y += gap;

            AddLabel("族类型 (Type):", labelX, y);
            cmbSymbol = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList };
            cmbSymbol.SelectedIndexChanged += CmbSymbol_SelectedIndexChanged;
            this.Controls.Add(cmbSymbol); y += gap;

            AddLabel("放置标高 (Level):", labelX, y);
            cmbLevel = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDown };
            cmbLevel.TextUpdate += CmbLevel_TextUpdate;
            tip.SetToolTip(cmbLevel, "墙洞族的参照标高，取自当前文档。\n可直接输入关键字过滤（如输入 F1 只留含 F1 的标高）。\n留空时自动取离插入点最近的标高。");
            this.Controls.Add(cmbLevel); y += gap;

            AddLabel("目标类别 (Category):", labelX, y);
            lblCategory = new Label
            {
                Text = "未识别",
                Location = new System.Drawing.Point(inputX, y + 3),
                AutoSize = true,
                ForeColor = System.Drawing.Color.DimGray
            };
            tip.SetToolTip(lblCategory, "类别不手工填写、也不写入配置文件：\n按上面选中的族/类型自动读取它的族类别。\n用于预选识别已有墙洞，换族换项目都不会残留旧值。");
            this.Controls.Add(lblCategory); y += gap + 10;

            AddLabel("宽度参数名:", labelX, y);
            cmbParamWidth = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDown };
            tip.SetToolTip(cmbParamWidth, "墙洞族的宽度参数（= 沿墙方向）。\n下拉里只列该族已有实例上“可写、长度型、自定义”的实例参数；\n列表为空说明文档里还没有该族实例，可直接手工输入。");
            this.Controls.Add(cmbParamWidth); y += gap;

            AddLabel("高度参数名:", labelX, y);
            cmbParamHeight = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDown };
            tip.SetToolTip(cmbParamHeight, "墙洞族的高度参数（= 竖直方向）。");
            this.Controls.Add(cmbParamHeight); y += gap;

            AddLabel("深度参数名:", labelX, y);
            cmbParamDepth = new System.Windows.Forms.ComboBox { Location = new System.Drawing.Point(inputX, y), Width = 230, DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDown };
            tip.SetToolTip(cmbParamDepth, "墙洞族的深度参数（= 墙厚方向）。\n必须填对！填错或族里没有此参数，生成的洞口将没有厚度（表现为看不见或是一条白线）。");
            this.Controls.Add(cmbParamDepth); y += gap;

            btnPick = new Button
            {
                Text = "从模型选择已有墙洞（自动识别族 / 类型 / 参数名）",
                Location = new System.Drawing.Point(labelX, y),
                Width = 380,
                Height = 30
            };
            tip.SetToolTip(btnPick, "点选一个已有的墙洞实例，程序按它包围盒的 沿墙 / 竖直 / 墙厚 尺寸\n去匹配该实例上的长度型参数，回填三个参数名。");
            btnPick.Click += BtnPick_Click;
            this.Controls.Add(btnPick); y += 40;

            lblParamHint = new Label { Text = "", Location = new System.Drawing.Point(labelX, y), AutoSize = true };
            this.Controls.Add(lblParamHint); y += 26;

            // 族要求文档（与地孔共用同一份，路径存在 MEPTools.config）
            AddLabel("族要求文档:", labelX, y);
            txtDocPath = new System.Windows.Forms.TextBox { Location = new System.Drawing.Point(inputX, y), Width = 160 };
            tip.SetToolTip(txtDocPath, "族要求说明文档（md）。留空则用插件目录下的 族要求.md。\n路径保存在 MEPTools.config 的 HoleRequirement.DocPath，地孔与墙洞共用一份。");
            this.Controls.Add(txtDocPath);

            btnDocBrowse = new Button { Text = "浏览", Location = new System.Drawing.Point(inputX + 170, y - 1), Width = 55, Height = 24 };
            btnDocBrowse.Click += BtnDocBrowse_Click;
            this.Controls.Add(btnDocBrowse);

            btnDocOpen = new Button { Text = "打开", Location = new System.Drawing.Point(inputX + 230, y - 1), Width = 55, Height = 24 };
            btnDocOpen.Click += BtnDocOpen_Click;
            this.Controls.Add(btnDocOpen); y += 34;

            var btnOK = new Button { Text = "保存并应用", Location = new System.Drawing.Point(80, y), Width = 100, Height = 32 };
            btnOK.Click += BtnOK_Click;
            this.Controls.Add(btnOK); this.AcceptButton = btnOK;

            var btnCancel = new Button { Text = "取消", Location = new System.Drawing.Point(230, y), Width = 100, Height = 32, DialogResult = DialogResult.Cancel };
            this.Controls.Add(btnCancel);
        }

        private void AddLabel(string text, int x, int y) => this.Controls.Add(new Label { Text = text, Location = new System.Drawing.Point(x, y + 3), AutoSize = true });

        private void LoadRevitData()
        {
            if (_doc == null) return;

            _allLevels = new FilteredElementCollector(_doc).OfClass(typeof(Level)).Cast<Level>()
                .Select(l => l.Name).Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

            cmbLevel.BeginUpdate();
            cmbLevel.Items.Clear();
            foreach (string n in _allLevels) cmbLevel.Items.Add(n);
            cmbLevel.EndUpdate();

            List<string> families = new FilteredElementCollector(_doc).OfClass(typeof(Family)).Cast<Family>()
                .Where(f => f.IsEditable && f.FamilyCategory != null)
                .Select(f => f.Name).Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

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

            List<string> types = new FilteredElementCollector(_doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                .Where(s => s.Family != null && s.Family.Name == famName)
                .Select(s => s.Name).Distinct().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

            cmbSymbol.BeginUpdate();
            cmbSymbol.Items.Clear();
            foreach (string n in types) cmbSymbol.Items.Add(n);
            cmbSymbol.EndUpdate();

            int i = cmbSymbol.FindStringExact(keep);
            if (i >= 0) cmbSymbol.SelectedIndex = i;
            else if (cmbSymbol.Items.Count > 0) cmbSymbol.SelectedIndex = 0;

            RefreshParamCandidates();
        }

        private void CmbSymbol_SelectedIndexChanged(object sender, EventArgs e)
        {
            RefreshParamCandidates();
        }

        private void LoadConfigData()
        {
            nudOffset.Value = Clamp((decimal)_cmd.OFFSET_MM, nudOffset);
            nudTrayExtra.Value = Clamp((decimal)_cmd.CABLE_TRAY_EXTRA_HEIGHT_MM, nudTrayExtra);
            nudTolerance.Value = Clamp((decimal)_cmd.MATCH_TOLERANCE_MM, nudTolerance);

            // 族 / 类型：配置值即使当前文档里找不到也保留在下拉中，避免“一保存就被顶成别的值”
            EnsureItem(cmbFamily, _cmd.FAMILY_NAME);
            EnsureItem(cmbSymbol, _cmd.SYMBOL_NAME);            // 必须放在族之后：族变了会重建类型列表

            // 标高 / 参数名：允许为空，空值含义见各自 tooltip
            cmbLevel.Text = _cmd.LEVEL_NAME ?? "";
            cmbParamWidth.Text = _cmd.PARAM_WIDTH_NAME ?? "";
            cmbParamHeight.Text = _cmd.PARAM_HEIGHT_NAME ?? "";
            cmbParamDepth.Text = _cmd.PARAM_DEPTH_NAME ?? "";

            txtDocPath.Text = MEPTools.Shared.HoleRequirementDoc.GetPath();
        }

        private static decimal Clamp(decimal v, NumericUpDown nud)
        {
            if (v < nud.Minimum) return nud.Minimum;
            if (v > nud.Maximum) return nud.Maximum;
            return v;
        }

        /// <summary>把界面值写回 Command（只写内存，不落盘）。点“从模型选择”和点“保存并应用”都走这里。</summary>
        public void ApplyToCommand()
        {
            _cmd.OFFSET_MM = (double)nudOffset.Value;
            _cmd.CABLE_TRAY_EXTRA_HEIGHT_MM = (double)nudTrayExtra.Value;
            _cmd.MATCH_TOLERANCE_MM = (double)nudTolerance.Value;

            _cmd.FAMILY_NAME = cmbFamily.Text; _cmd.SYMBOL_NAME = cmbSymbol.Text;
            _cmd.LEVEL_NAME = cmbLevel.Text;
            // 类别不在这里写：由 Command.ResolveTargetCategory 按族识别

            _cmd.PARAM_WIDTH_NAME = cmbParamWidth.Text.Trim();
            _cmd.PARAM_HEIGHT_NAME = cmbParamHeight.Text.Trim();
            _cmd.PARAM_DEPTH_NAME = cmbParamDepth.Text.Trim();
        }

        private void BtnOK_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(cmbFamily.Text) || string.IsNullOrWhiteSpace(cmbSymbol.Text))
            { InfoCenterTip.Show("族和类型不能为空！"); return; }
            if (string.IsNullOrWhiteSpace(cmbParamWidth.Text) || string.IsNullOrWhiteSpace(cmbParamHeight.Text) || string.IsNullOrWhiteSpace(cmbParamDepth.Text))
            { InfoCenterTip.Show("宽/高/深参数名不能为空！\n可点“从模型选择已有墙洞”自动识别，或从下拉里选。"); return; }

            if (cmbParamWidth.Text.Trim() == cmbParamHeight.Text.Trim()
                || cmbParamWidth.Text.Trim() == cmbParamDepth.Text.Trim()
                || cmbParamHeight.Text.Trim() == cmbParamDepth.Text.Trim())
            { InfoCenterTip.Show("宽 / 高 / 深不能用同一个参数名！\n请分别指定三个不同的参数。"); return; }

            ApplyToCommand();

            // 保存前校验：族必须在本项目里，且必须带类别（FamilyCategory 不能为空）
            FamilySymbol sym = FindSymbolInDoc();
            if (sym == null)
            {
                InfoCenterTip.Show(
                    "所选族 / 类型不在当前文档里，禁止保存。\n" +
                    "请先在 Revit 里【载入族】，再回到本界面重新选择：\n" +
                    _cmd.FAMILY_NAME + " : " + _cmd.SYMBOL_NAME);
                return;
            }
            if (sym.Category == null)
            {
                InfoCenterTip.Show("该族没有类别（FamilyCategory 为空），禁止保存。\n请先在族里设置族类别。");
                return;
            }

            // 类别不落盘：只在本进程内记下识别结果，供预选已有墙洞使用
            _cmd.TARGET_CATEGORY_ID = sym.Category.Id.IntegerValue;
            _cmd.TARGET_CATEGORY_NAME = sym.Category.Name;

            MEPTools.Shared.HoleRequirementDoc.SavePath(txtDocPath.Text);

            _cmd.SaveConfigToFile();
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
            InfoCenterTip.Show(MEPTools.Shared.HoleRequirementDoc.Open(txtDocPath.Text));
        }

        // ---------------- 从模型选择 / 参数名候选 / 标高过滤 ----------------

        /// <summary>模态窗体里不能拾取：先关窗，由 WallHoleSettingsFlow 拾取后带原内容重开。</summary>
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
            List<string> names = HoleBiz.CollectInstanceLengthParams(_doc, cmbFamily.Text, cmbSymbol.Text);

            FillCombo(cmbParamWidth, names, cmbParamWidth.Text);
            FillCombo(cmbParamHeight, names, cmbParamHeight.Text);
            FillCombo(cmbParamDepth, names, cmbParamDepth.Text);

            RefreshCategoryLabel();

            if (lblParamHint == null) return;

            if (string.IsNullOrWhiteSpace(cmbFamily.Text))
            {
                lblParamHint.Text = "请先选择墙洞族（或点下方按钮从模型识别）。";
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

    // ================================================================
    // 【2】HoleCalc：纯计算 / 格式化
    // ================================================================
    public static class HoleCalc
    {
        public const double MM_PER_FOOT = 304.8;
        public const double EPS = 1e-6;
        public static string FmtMm(double ft) => $"{ft * MM_PER_FOOT:F1}mm";
        public static string Fmt(XYZ p) => p == null ? "<null>" : $"({p.X * MM_PER_FOOT:F1}, {p.Y * MM_PER_FOOT:F1}, {p.Z * MM_PER_FOOT:F1})mm";
        public static string FmtDir(XYZ d) => d == null ? "<null>" : $"({d.X:F3}, {d.Y:F3}, {d.Z:F3})";
        public static string FmtOutline(Outline o) => o == null ? "<null>" : $"Min={Fmt(o.MinimumPoint)} Max={Fmt(o.MaximumPoint)}";

        public static IEnumerable<XYZ> EnumerateCorners(Outline o)
        {
            for (int i = 0; i <= 1; i++)
                for (int j = 0; j <= 1; j++)
                    for (int k = 0; k <= 1; k++)
                        yield return new XYZ(
                            i == 0 ? o.MinimumPoint.X : o.MaximumPoint.X,
                            j == 0 ? o.MinimumPoint.Y : o.MaximumPoint.Y,
                            k == 0 ? o.MinimumPoint.Z : o.MaximumPoint.Z);
        }

        public static Outline GetWorldOutline(BoundingBoxXYZ bbox, Transform linkTf)
        {
            if (bbox == null) return null;
            Transform bboxTf = bbox.Transform ?? Transform.Identity;
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;

            for (int i = 0; i <= 1; i++)
                for (int j = 0; j <= 1; j++)
                    for (int k = 0; k <= 1; k++)
                    {
                        XYZ local = new XYZ(i == 0 ? bbox.Min.X : bbox.Max.X, j == 0 ? bbox.Min.Y : bbox.Max.Y, k == 0 ? bbox.Min.Z : bbox.Max.Z);
                        XYZ inLinkDoc = bboxTf.OfPoint(local);
                        XYZ world = (linkTf == null) ? inLinkDoc : linkTf.OfPoint(inLinkDoc);
                        if (world.X < minX) minX = world.X; if (world.X > maxX) maxX = world.X;
                        if (world.Y < minY) minY = world.Y; if (world.Y > maxY) maxY = world.Y;
                        if (world.Z < minZ) minZ = world.Z; if (world.Z > maxZ) maxZ = world.Z;
                    }
            return new Outline(new XYZ(minX, minY, minZ), new XYZ(maxX, maxY, maxZ));
        }
    }

    // ================================================================
    // 【3】HoleBiz：需要 Document/Element 的业务操作
    // ================================================================
    public static class HoleBiz
    {
        public const double MATCH_TOLERANCE_MM = 300.0;
        public const double MM_PER_FOOT = 304.8;
        private static void Log(string s) => MEPLogger.Instance.AppendLine(s);

        public static bool IsSupportedMep(Element e) => e is Duct || e is Pipe || e is CableTray;

        public static bool ParsePipeReferences(Document doc, IList<Reference> refs, out RevitLinkInstance pipeLinkInstance, out List<Element> pipeElements, out Transform pipeTf)
        {
            pipeLinkInstance = null; pipeElements = new List<Element>(); pipeTf = null; Document pipeLinkDoc = null;
            foreach (Reference pref in refs)
            {
                RevitLinkInstance inst = doc.GetElement(pref.ElementId) as RevitLinkInstance;
                if (inst == null) continue;
                if (pipeLinkInstance == null) { pipeLinkInstance = inst; pipeLinkDoc = inst.GetLinkDocument(); }
                else if (pipeLinkInstance.Id != inst.Id) throw new Exception("所有管线必须来自同一个链接");

                Element e = pipeLinkDoc?.GetElement(pref.LinkedElementId);
                if (e != null && IsSupportedMep(e)) pipeElements.Add(e);
            }
            if (pipeElements.Count == 0) return false;
            pipeTf = pipeLinkInstance.GetTotalTransform();
            return true;
        }

        /// <summary>
        /// 【核心算法修正】根据管线与墙的交点，沿管线延伸设定距离求包络投影。
        /// </summary>
        public static bool GetMepCrossSectionBoundary(
            Element e, Transform tf, XYZ wallOrigin, XYZ wallDir, XYZ wallNormal,
            double wallThickness, double offsetMm,
            out double minU, out double maxU, out double minZ, out double maxZ)
        {
            minU = double.MaxValue; maxU = double.MinValue;
            minZ = double.MaxValue; maxZ = double.MinValue;

            LocationCurve lc = e.Location as LocationCurve;
            if (lc == null || lc.Curve == null) return false;
            Curve curve = lc.Curve;

            XYZ p0 = tf.OfPoint(curve.GetEndPoint(0));
            XYZ p1 = tf.OfPoint(curve.GetEndPoint(1));
            XYZ axis = (p1 - p0);
            if (axis.GetLength() < 1e-6) return false;
            axis = axis.Normalize();

            // 1. 求轴线与墙中心面的交点
            double d = (wallOrigin - p0).DotProduct(wallNormal);
            double denom = axis.DotProduct(wallNormal);
            
            if (Math.Abs(denom) < 1e-6) return false; 
            
            XYZ centerPt = p0 + (d / denom) * axis;

            // 2. 计算延伸距离：穿墙所需长度的一半 + 配置的偏移量
            double halfThickness = (wallThickness / 2) / Math.Abs(denom);
            double halfOffset = (offsetMm / MM_PER_FOOT);
            double extendDist = halfThickness + halfOffset;

            // 前后两个延伸点
            XYZ ptA = centerPt - axis * extendDist;
            XYZ ptB = centerPt + axis * extendDist;

            // 3. 获取截面尺寸
            double W = 0, H = 0;
            if (e is Pipe pipe) { W = pipe.Diameter; H = pipe.Diameter; }
            else if (e is Duct duct) { W = duct.Width; H = duct.Height; }
            else if (e is CableTray tray) { W = tray.Width; H = tray.Height; }
            else return false;

            if (W <= 0 || H <= 0) return false;

            // 4. 构造截面局部坐标轴
            XYZ wDir = axis.CrossProduct(XYZ.BasisZ);
            if (wDir.GetLength() < 1e-6) wDir = XYZ.BasisX; // 立管
            wDir = wDir.Normalize();

            XYZ hDir = wDir.CrossProduct(axis).Normalize();
            if (hDir.Z < 0) hDir = -hDir; // 确保向上

            // 5. 生成 8 个关键点
            XYZ[] pts = new XYZ[8];
            int idx = 0;
            foreach (var c in new[] { ptA, ptB })
            {
                pts[idx++] = c + wDir * (W / 2) + hDir * (H / 2);
                pts[idx++] = c + wDir * (W / 2) - hDir * (H / 2);
                pts[idx++] = c - wDir * (W / 2) + hDir * (H / 2);
                pts[idx++] = c - wDir * (W / 2) - hDir * (H / 2);
            }

            // 6. 投影到墙面上求极值
            foreach (var pt in pts)
            {
                double dist = (pt - wallOrigin).DotProduct(wallNormal);
                XYZ ptOnPlane = pt - dist * wallNormal;
                double u = (ptOnPlane - wallOrigin).DotProduct(wallDir);
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                
                if (ptOnPlane.Z < minZ) minZ = ptOnPlane.Z;
                if (ptOnPlane.Z > maxZ) maxZ = ptOnPlane.Z;
            }
            return true;
        }

        public static List<Element> MatchPipesToHole(FamilyInstance hole, Dictionary<Element, Outline> pipeOutlines, double matchToleranceMm = MATCH_TOLERANCE_MM)
        {
            BoundingBoxXYZ holeBbox = hole.get_BoundingBox(null);
            if (holeBbox == null) return new List<Element>();
            double tol = matchToleranceMm / MM_PER_FOOT;
            Outline holeOutline = new Outline(holeBbox.Min - new XYZ(tol, tol, tol), holeBbox.Max + new XYZ(tol, tol, tol));
            List<Element> result = new List<Element>();
            foreach (var kvp in pipeOutlines)
                if (holeOutline.Intersects(kvp.Value, tol) || holeOutline.Contains((kvp.Value.MinimumPoint + kvp.Value.MaximumPoint) / 2, tol))
                    result.Add(kvp.Key);
            return result;
        }

        // ==========================================================
        // 参数名识别：从当前文档里该族的已有实例读取，供【墙洞设置】下拉选择
        // ==========================================================

        /// <summary>
        /// 收集该族在当前文档里所有已有实例的“自定义 + 长度型 + 可写”实例参数名（去重、排序）。
        /// 只读扫描，不新建、不改模型；族还没放过实例时返回空表。
        /// </summary>
        public static List<string> CollectInstanceLengthParams(Document doc, string familyName, string symbolName)
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (doc == null || string.IsNullOrWhiteSpace(familyName)) return names;

            IEnumerable<FamilyInstance> insts = new FilteredElementCollector(doc)
                .OfClass(typeof(FamilyInstance))
                .Cast<FamilyInstance>()
                .Where(fi => fi.Symbol != null
                          && fi.Symbol.Family != null
                          && fi.Symbol.Family.Name == familyName
                          && (string.IsNullOrWhiteSpace(symbolName) || fi.Symbol.Name == symbolName));

            foreach (FamilyInstance fi in insts)
            {
                foreach (Parameter p in fi.Parameters)
                {
                    string n = TryGetInstanceLengthParamName(p);
                    if (n != null && seen.Add(n)) names.Add(n);
                }
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        /// <summary>只认“自定义参数 + 长度型 + 非只读”；系统参数（Volume / Area / 标高偏移等）一律排除。</summary>
        private static string TryGetInstanceLengthParamName(Parameter p)
        {
            if (p == null || p.StorageType != StorageType.Double || p.IsReadOnly) return null;

            Definition def = p.Definition;
            if (def == null) return null;

            InternalDefinition idf = def as InternalDefinition;
            if (idf != null && idf.BuiltInParameter != BuiltInParameter.INVALID) return null;   // 系统参数

            string name = def.Name;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        /// <summary>
        /// 从已有实例反推三个参数名（只作建议值，界面仍可改）：
        /// 墙洞的 宽 = 沿墙方向、高 = 竖直、深 = 墙厚；
        /// 拿实例包围盒这三个实测尺寸去候选参数里找数值相等（±1mm）的那个，
        /// 竖直匹配不上时把剩下的那个归为深度。
        /// </summary>
        public static void GuessParamNames(FamilyInstance inst, IList<string> candidates,
            out string widthName, out string heightName, out string depthName)
        {
            widthName = null;
            heightName = null;
            depthName = null;

            if (inst == null || candidates == null || candidates.Count == 0) return;

            BoundingBoxXYZ bb = inst.get_BoundingBox(null);
            if (bb == null) return;

            XYZ hand = inst.HandOrientation;
            XYZ facing = inst.FacingOrientation;

            XYZ uDir = (hand != null && Math.Abs(hand.Z) < 0.01 && hand.GetLength() > HoleCalc.EPS)
                ? new XYZ(hand.X, hand.Y, 0).Normalize()
                : XYZ.BasisX;
            XYZ nDir = (facing != null && Math.Abs(facing.Z) < 0.01 && facing.GetLength() > HoleCalc.EPS)
                ? new XYZ(facing.X, facing.Y, 0).Normalize()
                : uDir.CrossProduct(XYZ.BasisZ).Normalize();

            double sWall = ExtentAlong(bb, uDir);          // 沿墙方向
            double sZ = bb.Max.Z - bb.Min.Z;               // 竖直
            double sThk = ExtentAlong(bb, nDir);           // 墙厚方向

            double tolFt = 1.0 / MM_PER_FOOT;              // 1mm
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            widthName = MatchParamByValue(inst, candidates, used, sWall, tolFt);
            heightName = MatchParamByValue(inst, candidates, used, sZ, tolFt);
            depthName = MatchParamByValue(inst, candidates, used, sThk, tolFt);

            if (depthName == null)
            {
                foreach (string n in candidates)
                {
                    if (used.Contains(n)) continue;
                    depthName = n;
                    break;
                }
            }

            Log($"[墙洞参数] 实例 {inst.Id.IntegerValue} 实测 沿墙={HoleCalc.FmtMm(sWall)} 竖直={HoleCalc.FmtMm(sZ)} 墙厚={HoleCalc.FmtMm(sThk)}" +
                $" → 宽={widthName ?? "-"} 高={heightName ?? "-"} 深={depthName ?? "-"}");
        }

        private static string MatchParamByValue(FamilyInstance inst, IList<string> candidates,
            HashSet<string> used, double target, double tolFt)
        {
            foreach (string n in candidates)
            {
                if (used.Contains(n)) continue;

                Parameter p = inst.LookupParameter(n);
                if (p == null || p.StorageType != StorageType.Double) continue;

                double v;
                try { v = p.AsDouble(); } catch { continue; }
                if (Math.Abs(v - target) > tolFt) continue;

                used.Add(n);
                return n;
            }
            return null;
        }

        /// <summary>包围盒 8 个角点在某方向上的投影跨度。</summary>
        public static double ExtentAlong(BoundingBoxXYZ bb, XYZ dir)
        {
            double min = double.MaxValue, max = double.MinValue;

            for (int i = 0; i <= 1; i++)
                for (int j = 0; j <= 1; j++)
                    for (int k = 0; k <= 1; k++)
                    {
                        XYZ p = new XYZ(
                            i == 0 ? bb.Min.X : bb.Max.X,
                            j == 0 ? bb.Min.Y : bb.Max.Y,
                            k == 0 ? bb.Min.Z : bb.Max.Z);
                        double t = p.DotProduct(dir);
                        if (t < min) min = t;
                        if (t > max) max = t;
                    }

            return max - min;
        }

        public static bool SetParam(FamilyInstance inst, string name, double val)
        {
            Parameter p = inst.LookupParameter(name);
            if (p != null && !p.IsReadOnly) { p.Set(val); return true; }
            return false;
        }

        public static void RotateToWall(Document doc, ElementId holeId, XYZ targetDir, XYZ org)
        {
            FamilyInstance fi = doc.GetElement(holeId) as FamilyInstance;
            if (fi == null) return;
            XYZ current = fi.HandOrientation;
            double ang = current.AngleTo(targetDir);
            if (current.CrossProduct(targetDir).Z < 0) ang = -ang;

            if (Math.Abs(ang) > 1e-3)
                ElementTransformUtils.RotateElement(doc, holeId, Line.CreateUnbound(org, XYZ.BasisZ), ang);
        }
    }
}