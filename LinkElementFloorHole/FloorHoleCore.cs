// ============================================================
// 文件  ：FloorHoleCore.cs
// 位置  ：LinkElementFloorHole 目录
// 功能  ：地孔核心 —— 配置存取 / 楼板实体求取 / 平面包络计算 / 新建 / 更新 / 选择过滤器
// 复用  ：Shared（MEPConfig / MEPLogger / InfoCenterTip）
//         墙洞的公共静态工具（HoleCalc / HoleBiz，只调用，不修改）
// 约束  ：不改动 LinkElementWallHole.cs、Cmd_HoleCheck.cs 任何逻辑
// 说明  ：楼板无天然方向，平面 U 轴取“所选中平面投影最长的那根 MEP 的走向”；
//         全部为立管时 U 轴取世界 X。所有 MEP 合并为 1 个洞口。
// ============================================================
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using MEPTools.Shared;

using WallCalc = MEPTools.LinkElementWallHole.HoleCalc;
using WallBiz = MEPTools.LinkElementWallHole.HoleBiz;

namespace MEPTools.LinkElementFloorHole
{
    // ================================================================
    // 【1】配置：独立 config_floor.txt + 镜像到 MEPTools.config
    // ================================================================
    public static class FloorHoleConfig
    {
        public const string KOffsetMm = "FloorHole.OffsetMm";
        public const string KFamilyName = "FloorHole.FamilyName";
        public const string KSymbolName = "FloorHole.SymbolName";
        public const string KLevelName = "FloorHole.LevelName";
        public const string KTrayExtraMm = "FloorHole.CableTrayExtraHeightMm";
        public const string KParamWidth = "FloorHole.ParamWidthName";
        public const string KParamHeight = "FloorHole.ParamHeightName";
        public const string KParamDepth = "FloorHole.ParamDepthName";
        public const string KCategoryName = "FloorHole.CategoryName";
        public const string KMatchTolMm = "FloorHole.MatchToleranceMm";
        public const string KVerticalAlign = "FloorHole.VerticalAlign";

        public static double OffsetMm = 100.0;
        public static string FamilyName = "";
        public static string SymbolName = "";
        // 不再内置任何标高名：留空时由【地孔设置】从当前文档的标高里挑，找不到再回落“离板顶最近的标高”
        public static string LevelName = "";
        public static double CableTrayExtraHeightMm = 0.0;
        // 三个参数名一律不内置字面量：由【地孔设置】从所选族的实际参数里选
        public static string ParamWidthName = "";
        public static string ParamHeightName = "";
        public static string ParamDepthName = "";
        // 目标类别不落盘：每次命令开始时按“当前文档里该族的 FamilySymbol.Category”实时派生，
        // -1 表示未识别（族未载入 / 无类别），此时预选识别退化为只按族名匹配。
        public static int TargetCategoryId = -1;
        public static string TargetCategoryName = "";
        public static double MatchToleranceMm = 300.0;
        public static string VerticalAlign = "middle";   // bottom / middle / top：孔在板厚方向的对齐方式（只挪位置，不改参数）

        /// <summary>族与类型是否都已配置且非空。</summary>
        public static bool HasFamily
        {
            get { return !string.IsNullOrWhiteSpace(FamilyName) && !string.IsNullOrWhiteSpace(SymbolName); }
        }

        /// <summary>宽 / 高 / 深三个参数名是否都已配置。</summary>
        public static bool HasParamNames
        {
            get
            {
                return !string.IsNullOrWhiteSpace(ParamWidthName)
                    && !string.IsNullOrWhiteSpace(ParamHeightName)
                    && !string.IsNullOrWhiteSpace(ParamDepthName);
            }
        }

        /// <summary>族、类型、三个参数名是否齐全；缺任何一项都要弹【地孔设置】，不允许用字面量兜底。</summary>
        public static bool IsComplete { get { return HasFamily && HasParamNames; } }

        public static string ConfigFilePath
        {
            get
            {
                return System.IO.Path.Combine(
                    System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location),
                    "config_floor.txt");
            }
        }

        private static void ResetToDefault()
        {
            OffsetMm = 100.0;
            FamilyName = "";
            SymbolName = "";
            LevelName = "";
            CableTrayExtraHeightMm = 0.0;
            ParamWidthName = "";
            ParamHeightName = "";
            ParamDepthName = "";
            TargetCategoryId = -1;
            TargetCategoryName = "";
            MatchToleranceMm = 300.0;
            VerticalAlign = "middle";
        }

        public static void Load()
        {
            ResetToDefault();

            Dictionary<string, string> file = ReadKeyValueFile(ConfigFilePath);

            double d;
            string s;

            s = GetVal(file, KOffsetMm);
            if (s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) OffsetMm = d;

            s = GetVal(file, KFamilyName); if (s != null) FamilyName = s;
            s = GetVal(file, KSymbolName); if (s != null) SymbolName = s;
            s = GetVal(file, KLevelName); if (s != null) LevelName = s;

            s = GetVal(file, KTrayExtraMm);
            if (s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) CableTrayExtraHeightMm = d;

            s = GetVal(file, KParamWidth); if (s != null && s.Trim().Length > 0) ParamWidthName = s.Trim();
            s = GetVal(file, KParamHeight); if (s != null && s.Trim().Length > 0) ParamHeightName = s.Trim();
            s = GetVal(file, KParamDepth); if (s != null && s.Trim().Length > 0) ParamDepthName = s.Trim();

            // 类别不再从文件读：旧文件里的 FloorHole.CategoryName 一律忽略，运行时按族的 FamilySymbol.Category 派生

            s = GetVal(file, KMatchTolMm);
            if (s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) && d > 0) MatchToleranceMm = d;

            s = GetVal(file, KVerticalAlign);
            if (s != null)
            {
                string m = s.Trim().ToLowerInvariant();
                if (m == "bottom" || m == "middle" || m == "top") VerticalAlign = m;
            }
        }

        public static void Save()
        {
            try
            {
                var lines = new List<string>
                {
                    "# ============================================================",
                    "# MEPTools - 链接地孔（开地孔）配置文件",
                    "# 与【地孔设置】界面双向同步；也可手工修改本文件后重开命令生效。",
                    "# 格式：键=值，# 开头为注释",
                    "# ============================================================",
                    "# 四周预留偏移(mm)：洞口比 MEP 截面外扩的边距",
                    KOffsetMm + "=" + OffsetMm.ToString(CultureInfo.InvariantCulture),
                    "# 地孔族名称（Family Name）",
                    KFamilyName + "=" + (FamilyName ?? ""),
                    "# 地孔族类型名称（Symbol / Type Name）",
                    KSymbolName + "=" + (SymbolName ?? ""),
                    "# 放置标高名称（找不到时自动取离板顶最近的标高）",
                    KLevelName + "=" + (LevelName ?? ""),
                    "# 桥架附加高(mm)：最高处为桥架时，在平面内【桥架高度方向】两侧各外扩 extra/2（竖直深度恒等于板厚）",
                    KTrayExtraMm + "=" + CableTrayExtraHeightMm.ToString(CultureInfo.InvariantCulture),
                    "# 参数名完全按此写入，插件不做任何换算/换绑（宽、高的数值由插件算出的洞口尺寸写入）",
                    KParamWidth + "=" + (ParamWidthName ?? ""),
                    KParamHeight + "=" + (ParamHeightName ?? ""),
                    KParamDepth + "=" + (ParamDepthName ?? ""),
                    "# 目标类别已改为随族自动识别（symbol.Category），不再保存；识别结果显示在【地孔设置】里",
                    "# 地孔族要求文档路径写在 MEPTools.config 的 HoleRequirement.DocPath，本文件不再保存路径",
                    "# 更新时地孔与 MEP 的空间关联范围(mm)",
                    KMatchTolMm + "=" + MatchToleranceMm.ToString(CultureInfo.InvariantCulture),
                    "# 孔在板厚方向的对齐：bottom=底面贴板底 / middle=竖直居中于板厚（推荐）/ top=顶面贴板顶",
                    KVerticalAlign + "=" + (VerticalAlign ?? "middle")
                };
                System.IO.File.WriteAllLines(ConfigFilePath, lines, new UTF8Encoding(false));
            }
            catch { }

            // 镜像到全局配置，便于其它工具（如将来的地孔体检）统一读取
            try
            {
                MEPConfig.SetValue(KOffsetMm, OffsetMm.ToString(CultureInfo.InvariantCulture));
                MEPConfig.SetValue(KFamilyName, FamilyName ?? "");
                MEPConfig.SetValue(KSymbolName, SymbolName ?? "");
                MEPConfig.SetValue(KLevelName, LevelName ?? "");
                MEPConfig.SetValue(KTrayExtraMm, CableTrayExtraHeightMm.ToString(CultureInfo.InvariantCulture));
                MEPConfig.SetValue(KParamWidth, ParamWidthName ?? "");
                MEPConfig.SetValue(KParamHeight, ParamHeightName ?? "");
                MEPConfig.SetValue(KParamDepth, ParamDepthName ?? "");
                MEPConfig.SetValue(KMatchTolMm, MatchToleranceMm.ToString(CultureInfo.InvariantCulture));
                MEPConfig.SetValue(KVerticalAlign, VerticalAlign ?? "middle");

                // 清掉历史上镜像过的类别键，避免旧值长期残留在全局配置里
                MEPConfig.Remove(KCategoryName);
                MEPConfig.Remove("FloorHole.FamilyAxisMode");

                MEPConfig.Save();
            }
            catch { }
        }

        // ---------- 内部 ----------
        /// <summary>
        /// 只读 config_floor.txt。不再回落到 MEPTools.config：
        /// 否则删掉本文件里的键，插件仍会从全局配置把旧值读回来（例如 NDH_Width / WCS 0.0）。
        /// </summary>
        private static string GetVal(Dictionary<string, string> file, string key)
        {
            string v;
            if (file != null && file.TryGetValue(key, out v) && !string.IsNullOrEmpty(v)) return v;
            return null;
        }

        private static Dictionary<string, string> ReadKeyValueFile(string path)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!System.IO.File.Exists(path)) return dict;
                foreach (string line in System.IO.File.ReadAllLines(path))
                {
                    string l = line.Trim();
                    if (l.Length == 0 || l.StartsWith("#") || l.StartsWith("//")) continue;
                    int idx = l.IndexOf('=');
                    if (idx <= 0) continue;
                    string k = l.Substring(0, idx).Trim();
                    string v = l.Substring(idx + 1).Trim();
                    if (k.Length > 0) dict[k] = v;
                }
            }
            catch { }
            return dict;
        }
    }

    // ================================================================
    // 【2】楼板实体封装：上下表面 + 竖直射线（求局部板厚）
    // ================================================================
    public class FloorCover
    {
        public double TopZ;
        public double BottomZ;
        public double RayMinZ;
        public double RayMaxZ;
        public readonly List<Solid> Solids = new List<Solid>();   // 已转换到主文档坐标

        public double Thickness { get { return TopZ - BottomZ; } }

        /// <summary>在指定平面位置打一根竖直射线，取该处真实板顶 / 板底（处理台阶板、多层构造）。</summary>
        public bool TryGetLocalVertical(XYZ planPoint, out double top, out double bottom)
        {
            top = TopZ;
            bottom = BottomZ;
            if (Solids.Count == 0) return false;

            try
            {
                Line ray = Line.CreateBound(
                    new XYZ(planPoint.X, planPoint.Y, RayMinZ),
                    new XYZ(planPoint.X, planPoint.Y, RayMaxZ));

                double t = double.MinValue;
                double b = double.MaxValue;

                var opt = new SolidCurveIntersectionOptions();
                foreach (Solid s in Solids)
                {
                    SolidCurveIntersection r = s.IntersectWithCurve(ray, opt);
                    if (r == null) continue;
                    for (int i = 0; i < r.SegmentCount; i++)
                    {
                        Curve seg = r.GetCurveSegment(i);
                        if (seg == null) continue;
                        double z0 = seg.GetEndPoint(0).Z;
                        double z1 = seg.GetEndPoint(1).Z;
                        t = Math.Max(t, Math.Max(z0, z1));
                        b = Math.Min(b, Math.Min(z0, z1));
                    }
                }

                if (t > b && t - b > 1e-6)
                {
                    top = t;
                    bottom = b;
                    return true;
                }
            }
            catch { }
            return false;
        }
    }

    // ================================================================
    // 【3】地孔业务：新建 / 更新
    // ================================================================
    public static class FloorHoleBiz
    {
        private const double MM = WallCalc.MM_PER_FOOT;
        private const double EPS = 1e-6;

        private static void Log(string s) { MEPLogger.Instance.AppendLine(s); }
        private static string Fmt(XYZ p) { return WallCalc.Fmt(p); }
        private static string FmtMm(double ft) { return WallCalc.FmtMm(ft); }
        private static string FmtDir(XYZ d) { return WallCalc.FmtDir(d); }

        // ============================================================
        // 入口 A：新建
        // ============================================================
        public static Result RunCreate(Document doc, UIDocument uidoc)
        {
            IList<Reference> mepRefs;
            try
            {
                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    mepRefs = uidoc.Selection.PickObjects(
                        ObjectType.LinkedElement,
                        new LinkMepSelectionFilter(doc),
                        "【开地孔 - 步骤 1 / 2】\n请选择 1~N 根穿越楼板的 MEP（管道 / 风管 / 桥架）\n按空格结束");
                }
            }
            catch (OperationCanceledException) { throw new Exception("未选择任何 MEP，操作取消。"); }

            List<Element> meps;
            Transform mepTf;
            if (!WallBiz.ParsePipeReferences(doc, mepRefs, out _, out meps, out mepTf))
                throw new Exception("未选中任何有效的 MEP，或它们不在同一个链接中。");

            Reference floorRef;
            try
            {
                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    floorRef = uidoc.Selection.PickObject(
                        ObjectType.LinkedElement,
                        new LinkFloorSelectionFilter(doc),
                        "【开地孔 - 步骤 2 / 2】\n请选择 1 面需要开孔的链接楼板");
                }
            }
            catch (OperationCanceledException) { throw new Exception("未选择楼板，操作取消。"); }

            return CreateHole(doc, uidoc, floorRef, meps, mepTf);
        }

        private static Result CreateHole(Document doc, UIDocument uidoc, Reference floorRef, List<Element> meps, Transform mepTf)
        {
            FloorCover cover = GetFloorCover(doc, floorRef);
            Log("[开地孔] 板顶=" + FmtMm(cover.TopZ) + "  板底=" + FmtMm(cover.BottomZ) + "  板厚=" + FmtMm(cover.Thickness));

            double zRef = (cover.TopZ + cover.BottomZ) / 2.0;
            XYZ uDir = ResolvePlanDirection(meps, mepTf);
            XYZ vDir = uDir.CrossProduct(XYZ.BasisZ).Normalize();
            Log("[开地孔] U 轴=" + FmtDir(uDir) + "  V 轴=" + FmtDir(vDir));

            double offFt = FloorHoleConfig.OffsetMm / MM;

            double minU = double.MaxValue, maxU = double.MinValue;
            double minV = double.MaxValue, maxV = double.MinValue;
            Element highest = null;
            double highestZ = double.MinValue;
            int counted = 0;

            foreach (Element mep in meps)
            {
                double aMinU, aMaxU, aMinV, aMaxV, maxZ;
                if (!TryGetPlanBoundary(mep, mepTf, zRef, uDir, vDir, cover.Thickness, offFt,
                        out aMinU, out aMaxU, out aMinV, out aMaxV, out maxZ))
                {
                    Log("[开地孔] 跳过 MEP " + mep.Id.IntegerValue + "：与楼板平行或不穿板。");
                    continue;
                }

                if (aMinU < minU) minU = aMinU;
                if (aMaxU > maxU) maxU = aMaxU;
                if (aMinV < minV) minV = aMinV;
                if (aMaxV > maxV) maxV = aMaxV;
                if (maxZ > highestZ) { highestZ = maxZ; highest = mep; }
                counted++;

                Log("[开地孔] MEP " + mep.Id.IntegerValue + " (" + DescribeMep(mep) + ") 包络 u=[" + FmtMm(aMinU) + "," + FmtMm(aMaxU) +
                    "] v=[" + FmtMm(aMinV) + "," + FmtMm(aMaxV) + "]");
            }

            if (counted == 0 || minU > maxU || minV > maxV)
                throw new Exception("选中的 MEP 都没有穿越该楼板（可能与楼板平行），未生成地孔。");

            // 桥架附加高：只放宽平面内“桥架高度方向”的包络（截面 Height 那一侧），
            // 竖直深度始终等于板厚，不再把附加高加到深度上。
            bool tray = highest is CableTray;
            double extraFt = tray ? FloorHoleConfig.CableTrayExtraHeightMm / MM : 0.0;

            bool extraOnU = false;
            if (extraFt > EPS)
                ExpandTrayExtra(highest, mepTf, zRef, uDir, vDir, cover.Thickness, offFt, extraFt,
                                ref minU, ref maxU, ref minV, ref maxV, out extraOnU);

            double width = (maxU - minU) + 2 * offFt;
            double height = (maxV - minV) + 2 * offFt;
            if (width <= EPS || height <= EPS) throw new Exception("计算出的洞口尺寸无效，未生成地孔。");

            double cu = (minU + maxU) / 2.0;
            double cv = (minV + maxV) / 2.0;
            XYZ center = uDir * cu + vDir * cv;
            XYZ centerXY = new XYZ(center.X, center.Y, 0);

            double topZ, botZ;
            if (!cover.TryGetLocalVertical(centerXY, out topZ, out botZ))
            {
                topZ = cover.TopZ;
                botZ = cover.BottomZ;
            }
            double thickness = topZ - botZ;
            if (thickness <= EPS) throw new Exception("洞口处板厚识别失败，未生成地孔。");

            // 附加高只作用在平面（桥架高度方向），竖直深度就是该处真实板厚
            double depth = thickness;

            Log("[开地孔] 结果 宽=" + FmtMm(width) + " 高=" + FmtMm(height) + " 深=" + FmtMm(depth) +
                "  中心=" + Fmt(centerXY) + "  板顶=" + FmtMm(topZ) + " 桥架附加=" + FmtMm(extraFt) +
                (extraFt > EPS ? "（平面" + (extraOnU ? "U" : "V") + "向，两侧各 " + FmtMm(extraFt / 2.0) + "）" : "") +
                "  族=" + FloorHoleConfig.FamilyName + " : " + FloorHoleConfig.SymbolName);

            FamilySymbol symbol = EnsureSymbol(uidoc);
            Level level = FindLevel(doc, topZ);

            XYZ insertPt = new XYZ(centerXY.X, centerXY.Y, botZ);

            using (Transaction tran = new Transaction(doc, "创建链接地孔"))
            {
                tran.Start();

                if (!symbol.IsActive) symbol.Activate();

                FamilyInstance hole = doc.Create.NewFamilyInstance(
                    insertPt, symbol, level,
                    Autodesk.Revit.DB.Structure.StructuralType.NonStructural);

                if (!(hole.Location is LocationPoint))
                {
                    tran.RollBack();
                    throw new Exception("族 '" + FloorHoleConfig.FamilyName + "' 不是基于标高的可自由放置族，无法用于地孔。请更换族。");
                }

                ElementId holeId = hole.Id;
                WallBiz.RotateToWall(doc, holeId, uDir, insertPt);

                FamilyInstance after = doc.GetElement(holeId) as FamilyInstance;

                bool okDepth = WallBiz.SetParam(after, FloorHoleConfig.ParamDepthName, depth);
                bool okWidth = WallBiz.SetParam(after, FloorHoleConfig.ParamWidthName, width);
                bool okHeight = WallBiz.SetParam(after, FloorHoleConfig.ParamHeightName, height);

                if (!okWidth || !okHeight || !okDepth)
                {
                    tran.RollBack();
                    throw new Exception(
                        "地孔族缺少可写参数！\n" +
                        "当前族：" + FloorHoleConfig.FamilyName + " - " + FloorHoleConfig.SymbolName + "\n" +
                        "宽度参数 '" + FloorHoleConfig.ParamWidthName + "' 写入" + (okWidth ? "成功" : "失败") + "\n" +
                        "高度参数 '" + FloorHoleConfig.ParamHeightName + "' 写入" + (okHeight ? "成功" : "失败") + "\n" +
                        "深度参数 '" + FloorHoleConfig.ParamDepthName + "' 写入" + (okDepth ? "成功" : "失败") + "\n" +
                        "请打开【地孔设置】核对族与参数名。");
                }

                // 参数按配置原样写入（不做任何换算/换绑/旋转），只把实例摆到楼板上
                Log("[开地孔] 参数回读 宽(" + FloorHoleConfig.ParamWidthName + ")=" + ReadParamText(after, FloorHoleConfig.ParamWidthName) +
                    "  高(" + FloorHoleConfig.ParamHeightName + ")=" + ReadParamText(after, FloorHoleConfig.ParamHeightName) +
                    "  深(" + FloorHoleConfig.ParamDepthName + ")=" + ReadParamText(after, FloorHoleConfig.ParamDepthName));

                PlaceOnSlab(doc, holeId, centerXY, botZ, thickness, depth, width, height, uDir, vDir);

                tran.Commit();
            }

            InfoCenterTip.Show("已创建地孔：" + FmtMm(width) + " × " + FmtMm(height) + " × " + FmtMm(depth));
            return Result.Succeeded;
        }

        // ============================================================
        // 入口 B：更新
        // ============================================================
        public static Result RunUpdate(Document doc, UIDocument uidoc, IList<Element> preHoles)
        {
            // 参数名是写参数的前提，缺了先让用户配好，不要带着空名字去扫描
            EnsureParamNames(uidoc);

            IList<Reference> mepRefs;
            try
            {
                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    mepRefs = uidoc.Selection.PickObjects(
                        ObjectType.LinkedElement,
                        new LinkMepSelectionFilter(doc),
                        "已识别预选的 " + preHoles.Count + " 个地孔。\n请选择要关联的 MEP\n按空格结束");
                }
            }
            catch (OperationCanceledException) { throw new Exception("未选择任何 MEP，无法更新。"); }

            List<Element> meps;
            Transform mepTf;
            if (!WallBiz.ParsePipeReferences(doc, mepRefs, out _, out meps, out mepTf))
                throw new Exception("未选中任何有效的 MEP，或它们不在同一个链接中。");

            return UpdateHoles(doc, preHoles, meps, mepTf);
        }

        private static Result UpdateHoles(Document doc, IList<Element> preHoles, List<Element> meps, Transform mepTf)
        {
            // MEP 世界包围盒，用于按空间位置关联
            var outlines = new Dictionary<Element, Outline>();
            foreach (Element m in meps)
            {
                BoundingBoxXYZ pb = m.get_BoundingBox(null);
                if (pb != null) outlines[m] = WallCalc.GetWorldOutline(pb, mepTf);
            }

            int updated = 0, skipped = 0, fail = 0;

            using (Transaction tran = new Transaction(doc, "根据MEP更新地孔"))
            {
                tran.Start();

                foreach (Element he in preHoles)
                {
                    FamilyInstance hole = he as FamilyInstance;
                    if (hole == null) { skipped++; continue; }

                    LocationPoint lp = hole.Location as LocationPoint;
                    if (lp == null) { skipped++; continue; }

                    BoundingBoxXYZ hb = hole.get_BoundingBox(null);
                    if (hb == null) { skipped++; continue; }

                    // 反推平面 U 轴：优先手方向，其次朝向
                    XYZ hand = hole.HandOrientation;
                    XYZ uDir;
                    if (Math.Abs(hand.Z) < 0.01) uDir = new XYZ(hand.X, hand.Y, 0).Normalize();
                    else
                    {
                        XYZ facing = hole.FacingOrientation;
                        uDir = Math.Abs(facing.Z) < 0.01
                            ? new XYZ(facing.X, facing.Y, 0).Normalize()
                            : XYZ.BasisX;
                    }
                    XYZ vDir = uDir.CrossProduct(XYZ.BasisZ).Normalize();

                    double thickness = hb.Max.Z - hb.Min.Z;
                    if (thickness <= EPS)
                    {
                        Parameter pd = hole.LookupParameter(FloorHoleConfig.ParamDepthName);
                        thickness = (pd != null && pd.AsDouble() > 0) ? pd.AsDouble() : 200.0 / MM;
                    }
                    double zRef = (hb.Max.Z + hb.Min.Z) / 2.0;
                    double offFt = FloorHoleConfig.OffsetMm / MM;

                    List<Element> related = (preHoles.Count == 1)
                        ? meps
                        : WallBiz.MatchPipesToHole(hole, outlines, FloorHoleConfig.MatchToleranceMm);

                    if (related.Count == 0) { skipped++; continue; }

                    double minU = double.MaxValue, maxU = double.MinValue;
                    double minV = double.MaxValue, maxV = double.MinValue;
                    double highestZ = double.MinValue;
                    Element highest = null;
                    int counted = 0;

                    foreach (Element mep in related)
                    {
                        double aMinU, aMaxU, aMinV, aMaxV, maxZ;
                        if (!TryGetPlanBoundary(mep, mepTf, zRef, uDir, vDir, thickness, offFt,
                                out aMinU, out aMaxU, out aMinV, out aMaxV, out maxZ))
                            continue;

                        if (aMinU < minU) minU = aMinU;
                        if (aMaxU > maxU) maxU = aMaxU;
                        if (aMinV < minV) minV = aMinV;
                        if (aMaxV > maxV) maxV = aMaxV;
                        if (maxZ > highestZ) { highestZ = maxZ; highest = mep; }
                        counted++;
                    }

                    if (counted == 0 || minU > maxU || minV > maxV) { skipped++; continue; }

                    // 与新建流程同一条规则：桥架附加高只放宽平面“桥架高度方向”，竖直深度仍是板厚
                    double extraFt = (highest is CableTray) ? FloorHoleConfig.CableTrayExtraHeightMm / MM : 0.0;
                    bool extraOnU = false;
                    if (extraFt > EPS)
                        ExpandTrayExtra(highest, mepTf, zRef, uDir, vDir, thickness, offFt, extraFt,
                                        ref minU, ref maxU, ref minV, ref maxV, out extraOnU);

                    double width = (maxU - minU) + 2 * offFt;
                    double height = (maxV - minV) + 2 * offFt;
                    if (width <= EPS || height <= EPS) { skipped++; continue; }

                    bool okW = WallBiz.SetParam(hole, FloorHoleConfig.ParamWidthName, width);
                    bool okH = WallBiz.SetParam(hole, FloorHoleConfig.ParamHeightName, height);
                    // 深度 = 板厚方向，实例已定位在板上，更新时不改写（避免把孔拉离楼板）
                    if (!okW || !okH) { fail++; skipped++; continue; }

                    XYZ cur = lp.Point;
                    XYZ center = uDir * ((minU + maxU) / 2.0) + vDir * ((minV + maxV) / 2.0);
                    XYZ delta = new XYZ(center.X - cur.X, center.Y - cur.Y, 0);
                    if (delta.GetLength() > EPS)
                        ElementTransformUtils.MoveElement(doc, hole.Id, delta);

                    updated++;
                    Log("[更新地孔] " + hole.Id.IntegerValue + " → 宽=" + FmtMm(width) + " 高=" + FmtMm(height) +
                        (extraFt > EPS ? "  桥架附加=" + FmtMm(extraFt) + "（平面" + (extraOnU ? "U" : "V") + "向）" : ""));
                }

                tran.Commit();
            }

            if (updated == 0)
                throw new Exception(
                    "未更新任何地孔。\n" +
                    "可能原因：MEP 与地孔在平面上不重叠（当前关联范围 " + FloorHoleConfig.MatchToleranceMm.ToString("F0") + "mm），" +
                    "或族缺少可写参数（失败 " + fail + " 个，跳过 " + skipped + " 个）。");

            InfoCenterTip.Show("地孔更新完成：" + updated + " 个");
            return Result.Succeeded;
        }

        // ============================================================
        // 取样 / 求值
        // ============================================================
        public static IList<Element> GetPreSelectedHoles(UIDocument uidoc)
        {
            var holes = new List<Element>();
            Document doc = uidoc.Document;
            foreach (ElementId id in uidoc.Selection.GetElementIds())
            {
                FamilyInstance fi = doc.GetElement(id) as FamilyInstance;
                if (fi == null || fi.Symbol == null || fi.Symbol.Family == null) continue;

                bool famOk = !string.IsNullOrEmpty(FloorHoleConfig.FamilyName)
                          && fi.Symbol.Family.Name == FloorHoleConfig.FamilyName;

                // 类别未识别（族未载入 / 无类别）时退化为只按族名匹配，避免配置迁移后认不出已有地孔
                bool catOk = FloorHoleConfig.TargetCategoryId <= 0
                          || (fi.Category != null && fi.Category.Id.IntegerValue == FloorHoleConfig.TargetCategoryId);

                if (famOk && catOk) holes.Add(fi);
            }
            return holes;
        }

        /// <summary>楼板上下表面 + 实体（自动处理链接变换）。仅支持水平楼板。</summary>
        public static FloorCover GetFloorCover(Document doc, Reference floorRef)
        {
            Element picked = doc.GetElement(floorRef.ElementId);
            RevitLinkInstance inst = picked as RevitLinkInstance;

            Document srcDoc;
            Transform tf;
            ElementId id;

            if (inst != null)
            {
                srcDoc = inst.GetLinkDocument();
                tf = inst.GetTotalTransform();
                id = floorRef.LinkedElementId;
            }
            else
            {
                srcDoc = doc;
                tf = Transform.Identity;
                id = floorRef.ElementId;
            }

            if (srcDoc == null) throw new Exception("楼板所在链接文档读取失败，请检查链接状态。");

            Floor floor = srcDoc.GetElement(id) as Floor;
            if (floor == null) throw new Exception("选中的不是楼板（Floor）。");

            var opt = new Options();
            opt.ComputeReferences = false;
            opt.DetailLevel = ViewDetailLevel.Fine;

            var srcSolids = new List<Solid>();
            GeometryElement ge = floor.get_Geometry(opt);
            if (ge != null)
            {
                foreach (GeometryObject go in ge)
                {
                    Solid s = go as Solid;
                    if (s != null && s.Volume > 1e-9) srcSolids.Add(s);
                }
            }
            if (srcSolids.Count == 0) throw new Exception("未能读取楼板实体几何（可能是示意/楼板边缘类图元）。");

            var cover = new FloorCover();
            foreach (Solid s in srcSolids)
            {
                if (tf.IsIdentity) { cover.Solids.Add(s); continue; }
                try { cover.Solids.Add(SolidUtils.CreateTransformed(s, tf)); }
                catch { }
            }
            if (cover.Solids.Count == 0) throw new Exception("楼板实体的坐标转换失败。");

            double topZ = double.MinValue, botZ = double.MaxValue;
            foreach (Solid s in cover.Solids)
            {
                foreach (Face f in s.Faces)
                {
                    PlanarFace pf = f as PlanarFace;
                    if (pf == null) continue;
                    XYZ n = pf.FaceNormal;
                    if (Math.Abs(Math.Abs(n.Z) - 1.0) > 1e-3) continue;   // 只认水平面
                    if (n.Z > 0) { if (pf.Origin.Z > topZ) topZ = pf.Origin.Z; }
                    else { if (pf.Origin.Z < botZ) botZ = pf.Origin.Z; }
                }
            }

            Outline o = WallCalc.GetWorldOutline(floor.get_BoundingBox(null), tf);
            if (o == null) throw new Exception("楼板包围盒读取失败。");
            double pad = 1000.0 / MM;
            cover.RayMinZ = o.MinimumPoint.Z - pad;
            cover.RayMaxZ = o.MaximumPoint.Z + pad;

            if (topZ == double.MinValue || botZ == double.MaxValue)
                throw new Exception("未能识别楼板上下表面，当前版本仅支持水平楼板（坡板/异形板暂不支持）。");

            if (topZ - botZ < EPS) throw new Exception("楼板厚度计算异常（顶底重合），请换一块楼板。");

            cover.TopZ = topZ;
            cover.BottomZ = botZ;
            return cover;
        }

        /// <summary>平面 U 轴：取所选中平面投影最长的那根 MEP 的走向；全立管时取世界 X。</summary>
        private static XYZ ResolvePlanDirection(List<Element> meps, Transform tf)
        {
            XYZ best = null;
            double bestLen = 0;

            foreach (Element e in meps)
            {
                LocationCurve lc = e.Location as LocationCurve;
                if (lc == null || lc.Curve == null) continue;

                XYZ p0 = tf.OfPoint(lc.Curve.GetEndPoint(0));
                XYZ p1 = tf.OfPoint(lc.Curve.GetEndPoint(1));
                XYZ d = p1 - p0;
                XYZ plan = new XYZ(d.X, d.Y, 0);
                double len = plan.GetLength();
                if (len > bestLen + EPS)
                {
                    bestLen = len;
                    best = plan.Normalize();
                }
            }
            return best ?? XYZ.BasisX;
        }

        /// <summary>
        /// 单根 MEP 的穿板包络：轴线与板中面交点，沿轴向两侧各延伸 半厚/|轴·Z| + 偏移，
        /// 取截面 8 角点后投影到平面，得到 U / V 极值与最高角点 Z。
        /// </summary>
        private static bool TryGetPlanBoundary(
            Element e, Transform tf, double planeZ, XYZ uDir, XYZ vDir,
            double thicknessFt, double offsetFt,
            out double minU, out double maxU, out double minV, out double maxV, out double maxCornerZ)
        {
            minU = double.MaxValue; maxU = double.MinValue;
            minV = double.MaxValue; maxV = double.MinValue;
            maxCornerZ = double.MinValue;

            LocationCurve lc = e.Location as LocationCurve;
            if (lc == null || lc.Curve == null) return false;

            XYZ p0 = tf.OfPoint(lc.Curve.GetEndPoint(0));
            XYZ p1 = tf.OfPoint(lc.Curve.GetEndPoint(1));
            XYZ axis = p1 - p0;
            if (axis.GetLength() < EPS) return false;
            axis = axis.Normalize();

            double denom = axis.Z;
            if (Math.Abs(denom) < 1e-6) return false;     // 与楼板平行，不穿板

            // 截面尺寸
            double W, H;
            if (e is Pipe pipe) { W = pipe.Diameter; H = pipe.Diameter; }
            else if (e is Duct duct) { W = duct.Width; H = duct.Height; }
            else if (e is CableTray tray) { W = tray.Width; H = tray.Height; }
            else return false;
            if (W <= 0 || H <= 0) return false;

            // 截面方向：优先用连接件坐标系（立管 / 旋转风管的宽高方向才正确）
            XYZ wDir = null, hDir = null;
            try
            {
                MEPCurve mc = e as MEPCurve;
                if (mc != null && mc.ConnectorManager != null)
                {
                    foreach (Connector c in mc.ConnectorManager.Connectors)
                    {
                        Transform cs = c.CoordinateSystem;
                        if (cs == null) continue;
                        XYZ bx = tf.OfVector(cs.BasisX);
                        XYZ by = tf.OfVector(cs.BasisY);
                        if (bx.GetLength() < EPS || by.GetLength() < EPS) continue;
                        bx = bx.Normalize();
                        by = by.Normalize();
                        if (Math.Abs(bx.DotProduct(axis)) > 0.01) continue;   // 必须是截面轴
                        wDir = bx; hDir = by;
                        break;
                    }
                }
            }
            catch { wDir = null; hDir = null; }

            if (wDir == null || hDir == null)
            {
                wDir = axis.CrossProduct(XYZ.BasisZ);
                if (wDir.GetLength() < EPS) wDir = uDir;                   // 立管兜底
                wDir = wDir.Normalize();
                hDir = wDir.CrossProduct(axis).Normalize();
                if (hDir.Z < 0) hDir = -hDir;
            }

            // 板中面交点 + 沿轴延伸
            double dz = planeZ - p0.Z;
            double t = dz / denom;
            XYZ centerPt = p0 + t * axis;

            double halfThickness = (thicknessFt / 2.0) / Math.Abs(denom);
            double extendDist = halfThickness + offsetFt;

            XYZ ptA = centerPt - axis * extendDist;
            XYZ ptB = centerPt + axis * extendDist;

            XYZ[] pts = new XYZ[8];
            int idx = 0;
            XYZ[] centers = new XYZ[] { ptA, ptB };
            foreach (XYZ c in centers)
            {
                pts[idx++] = c + wDir * (W / 2) + hDir * (H / 2);
                pts[idx++] = c + wDir * (W / 2) - hDir * (H / 2);
                pts[idx++] = c - wDir * (W / 2) + hDir * (H / 2);
                pts[idx++] = c - wDir * (W / 2) - hDir * (H / 2);
            }

            foreach (XYZ pt in pts)
            {
                double u = pt.DotProduct(uDir);
                double v = pt.DotProduct(vDir);
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
                if (pt.Z > maxCornerZ) maxCornerZ = pt.Z;
            }

            return true;
        }

        /// <summary>
        /// 桥架附加高：只放宽平面包络，竖直方向不参与。
        /// 先单独求该桥架的平面包络，U / V 哪个方向的尺寸更接近截面 Height，就认定那是“桥架高度方向”，
        /// 再在该方向两侧各外扩 extra/2 —— 洞口中心始终与桥架轴线重合。
        /// 斜放桥架（U、V 都无法匹配 Height）时退回“取差值小的那一边”，不会扩大错方向的其他 MEP。
        /// </summary>
        private static void ExpandTrayExtra(
            Element tray, Transform tf, double planeZ, XYZ uDir, XYZ vDir,
            double thicknessFt, double offsetFt, double extraFt,
            ref double minU, ref double maxU, ref double minV, ref double maxV, out bool onU)
        {
            onU = true;
            if (extraFt <= EPS) return;

            CableTray ct = tray as CableTray;
            if (ct == null || ct.Height <= 0) return;

            double aMinU, aMaxU, aMinV, aMaxV, dummyZ;
            if (!TryGetPlanBoundary(tray, tf, planeZ, uDir, vDir, thicknessFt, offsetFt,
                    out aMinU, out aMaxU, out aMinV, out aMaxV, out dummyZ))
                return;

            double du = aMaxU - aMinU;
            double dv = aMaxV - aMinV;
            double h = ct.Height;

            onU = Math.Abs(du - h) <= Math.Abs(dv - h);

            if (onU) { minU -= extraFt / 2.0; maxU += extraFt / 2.0; }
            else { minV -= extraFt / 2.0; maxV += extraFt / 2.0; }

            Log("[开地孔] 桥架附加高 " + FmtMm(extraFt) + " 加在平面" + (onU ? "U" : "V") +
                "向（桥架宽 " + FmtMm(ct.Width) + "，高 " + FmtMm(h) + "，包络 U=" + FmtMm(du) + " V=" + FmtMm(dv) + "）");
        }

        /// <summary>
        /// 把实例放到楼板上：平面中心对齐洞口中心，高度方向按配置对齐（默认竖直居中于板厚）。
        /// 只挪位置，不改任何族参数、不做旋转。族的“宽/高/深”按用户配置原样写入，
        /// 竖直尺寸由族的参数定义决定；若该族的高度方向不是板厚方向，把配置里的“高/深”参数名互换即可。
        /// </summary>
        private static void PlaceOnSlab(Document doc, ElementId holeId, XYZ centerXY, double bottomZ, double slabThickness, double depth,
                                        double uTarget, double vTarget, XYZ uDir, XYZ vDir)
        {
            try
            {
                doc.Regenerate();

                FamilyInstance hole = doc.GetElement(holeId) as FamilyInstance;
                if (hole == null) return;

                BoundingBoxXYZ bb = hole.get_BoundingBox(null);
                if (bb == null) return;

                string mode = (FloorHoleConfig.VerticalAlign ?? "middle").Trim().ToLowerInvariant();
                double dz;

                if (mode == "bottom") dz = bottomZ - bb.Min.Z;
                else if (mode == "top") dz = (bottomZ + slabThickness) - bb.Max.Z;
                else dz = (bottomZ + slabThickness / 2.0) - (bb.Min.Z + bb.Max.Z) / 2.0;

                XYZ curCenter = (bb.Min + bb.Max) * 0.5;
                XYZ delta = new XYZ(centerXY.X - curCenter.X, centerXY.Y - curCenter.Y, dz);

                if (delta.GetLength() > EPS)
                {
                    ElementTransformUtils.MoveElement(doc, holeId, delta);
                    doc.Regenerate();
                }

                FamilyInstance fin = doc.GetElement(holeId) as FamilyInstance;
                BoundingBoxXYZ fb = fin == null ? null : fin.get_BoundingBox(null);
                if (fb != null)
                {
                    // 【诊断】写参数之后，族实际生成的三向尺寸是多少（U/V 为平面两向，Z 为竖直）
                    double su, sv;
                    MeasureUV(fb, uDir, vDir, out su, out sv);
                    double sz = fb.Max.Z - fb.Min.Z;

                    Log("[开地孔] 实测 族=" + FloorHoleConfig.FamilyName + " : " + FloorHoleConfig.SymbolName +
                        "  平面U=" + FmtMm(su) + "（目标宽 " + FmtMm(uTarget) + "）" +
                        "  平面V=" + FmtMm(sv) + "（目标高 " + FmtMm(vTarget) + "）" +
                        "  竖直=" + FmtMm(sz) + "（目标深/板厚 " + FmtMm(depth) + "）");

                    if (Math.Abs(sz - depth) > Math.Max(2.0 / MM, 0.02 * depth))
                    {
                        Log("[开地孔] 提醒：族的竖直厚度不等于深度参数值（差 " + FmtMm(sz - depth) +
                            "），位置已按楼板对齐，厚度请通过族的参数定义调整。");
                        Log("[开地孔] 详见【族要求】第 1 节第 2 条（参数须为可写实例长度参数）与第 2 节（深度=竖直板厚）");
                        LogParamSnapshot(fin);
                    }

                    Log("[开地孔] 装配 最终 Z 范围 " + FmtMm(fb.Min.Z) + " ~ " + FmtMm(fb.Max.Z) +
                        "（板底 " + FmtMm(bottomZ) + "，板顶 " + FmtMm(bottomZ + slabThickness) + "，" +
                        (mode == "bottom" ? "底对齐" : (mode == "top" ? "顶对齐" : "竖直居中")) + "）");
                }
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("FloorHole.PlaceOnSlab", ex);
                throw new Exception("地孔族定位失败：\n" + ex.Message);
            }
        }

        /// <summary>把世界轴对齐的包围盒投影到 U / V 两个平面方向，得到平面两向尺寸。</summary>
        private static void MeasureUV(BoundingBoxXYZ bb, XYZ uDir, XYZ vDir, out double uSize, out double vSize)
        {
            double minU = double.MaxValue, maxU = double.MinValue;
            double minV = double.MaxValue, maxV = double.MinValue;

            for (int i = 0; i <= 1; i++)
                for (int j = 0; j <= 1; j++)
                    for (int k = 0; k <= 1; k++)
                    {
                        XYZ p = new XYZ(i == 0 ? bb.Min.X : bb.Max.X,
                                        j == 0 ? bb.Min.Y : bb.Max.Y,
                                        k == 0 ? bb.Min.Z : bb.Max.Z);
                        double u = p.DotProduct(uDir);
                        double v = p.DotProduct(vDir);
                        if (u < minU) minU = u;
                        if (u > maxU) maxU = u;
                        if (v < minV) minV = v;
                        if (v > maxV) maxV = v;
                    }

            uSize = maxU - minU;
            vSize = maxV - minV;
        }

        /// <summary>读参数当前值（诊断用）。</summary>
        private static string ReadParamText(FamilyInstance inst, string name)
        {
            if (inst == null || string.IsNullOrEmpty(name)) return "-";
            Parameter p = inst.LookupParameter(name);
            if (p == null) return "未找到";
            string s = null;
            try { s = p.AsValueString(); } catch { }
            if (string.IsNullOrEmpty(s))
            {
                try { s = Math.Round(p.AsDouble() * MM, 1).ToString("0.#") + "mm"; } catch { s = "?"; }
            }
            return s;
        }

        /// <summary>诊断：打印实例与类型上所有长度型参数（不改任何东西）。</summary>
        private static void LogParamSnapshot(FamilyInstance inst)
        {
            try
            {
                Log("[开地孔] 实例参数：" + CollectParams(inst));
                FamilySymbol sym = inst.Symbol;
                if (sym != null) Log("[开地孔] 类型参数：" + CollectParams(sym));
            }
            catch (Exception ex)
            {
                Log("[开地孔] 参数快照失败：" + ex.Message);
            }
        }

        private static string CollectParams(Element e)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            int n = 0;
            foreach (Parameter p in e.Parameters)
            {
                if (p == null || p.StorageType != StorageType.Double) continue;
                if (p.Definition == null) continue;

                string val;
                try { val = p.AsValueString(); } catch { val = null; }
                if (string.IsNullOrEmpty(val))
                {
                    try { val = Math.Round(p.AsDouble() * MM, 1).ToString("0.#") + "mm"; } catch { val = "?"; }
                }

                sb.Append("[" + p.Definition.Name + "=" + val + (p.IsReadOnly ? "·只读" : "") + "] ");
                if (++n >= 30) { sb.Append("..."); break; }
            }
            return sb.Length == 0 ? "（无长度型参数）" : sb.ToString();
        }

        /// <summary>
        /// 取可用的地孔族类型；族 / 类型 / 三个参数名任一缺失都先弹【地孔设置】，不用任何字面量兜底。
        /// </summary>
        private static FamilySymbol EnsureSymbol(UIDocument uidoc)
        {
            Document doc = uidoc.Document;

            FamilySymbol symbol = FloorHoleConfig.HasFamily ? FindSymbol(doc) : null;

            bool familyOk = symbol != null;
            bool paramOk = FloorHoleConfig.HasParamNames;
            if (familyOk && paramOk) return symbol;

            string title = "地孔族未就绪";
            string instruction;
            string content;

            if (!familyOk)
            {
                instruction = FloorHoleConfig.HasFamily ? "当前项目未找到指定的地孔族" : "尚未配置地孔族 / 类型";
                content = FloorHoleConfig.HasFamily
                    ? "配置族：" + FloorHoleConfig.FamilyName + " - " + FloorHoleConfig.SymbolName +
                      "\n\n是否立即打开【地孔设置】重新选择族？"
                    : "首次使用需要先指定：地孔族、族类型、放置标高、宽/高/深参数名。\n\n是否立即打开【地孔设置】？";
            }
            else
            {
                instruction = "地孔的宽 / 高 / 深参数名未配置";
                content = "当前族：" + FloorHoleConfig.FamilyName + " - " + FloorHoleConfig.SymbolName +
                          "\n请为该族指定 宽度（平面U）/ 高度（平面V）/ 深度（板厚）三个参数名。" +
                          "\n\n是否立即打开【地孔设置】？";
            }

            TaskDialog dialog = new TaskDialog(title);
            dialog.MainInstruction = instruction;
            dialog.MainContent = content;
            dialog.CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No;

            if (dialog.Show() != TaskDialogResult.Yes)
                throw new Exception("未配置可用的地孔族或参数名，已退出。请先运行【地孔设置】。");

            if (!FloorHoleSettingsFlow.Show(uidoc))
                throw new Exception("用户取消了地孔设置。");

            symbol = FindSymbol(doc);
            if (symbol == null)
                throw new Exception("设置完成，但仍然找不到选定的地孔族："
                    + FloorHoleConfig.FamilyName + " - " + FloorHoleConfig.SymbolName);
            if (!FloorHoleConfig.HasParamNames)
                throw new Exception("设置完成，但宽 / 高 / 深参数名仍不完整，已退出。");
            return symbol;
        }

        /// <summary>三个参数名缺失时先让用户补，补不齐就不往下走。</summary>
        private static void EnsureParamNames(UIDocument uidoc)
        {
            if (FloorHoleConfig.HasParamNames) return;

            if (!FloorHoleSettingsFlow.Show(uidoc))
                throw new Exception("地孔的宽 / 高 / 深参数名未配置，已退出。请在【地孔设置】里选择族并指定三个参数名。");

            if (!FloorHoleConfig.HasParamNames)
                throw new Exception("地孔的宽 / 高 / 深参数名仍不完整，无法继续。");
        }

        // ============================================================
        // 参数名识别：从当前文档里该族的已有实例读取，供【地孔设置】下拉选择
        // ============================================================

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
        /// 用实例包围盒的 平面U / 平面V / 竖直 三个实测尺寸，去候选参数里找数值相等（±1mm）的那个；
        /// 竖直匹配不上（族的竖直不跟参数走）时，把剩下的那个归为深度。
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
            XYZ uDir = (Math.Abs(hand.Z) < 0.01 && hand.GetLength() > EPS)
                ? new XYZ(hand.X, hand.Y, 0).Normalize()
                : XYZ.BasisX;
            XYZ vDir = uDir.CrossProduct(XYZ.BasisZ).Normalize();

            double su, sv;
            MeasureUV(bb, uDir, vDir, out su, out sv);
            double sz = bb.Max.Z - bb.Min.Z;

            double tolFt = 1.0 / MM;   // 1mm
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            widthName = MatchParamByValue(inst, candidates, used, su, tolFt);
            heightName = MatchParamByValue(inst, candidates, used, sv, tolFt);
            depthName = MatchParamByValue(inst, candidates, used, sz, tolFt);

            if (depthName == null)
            {
                foreach (string n in candidates)
                {
                    if (used.Contains(n)) continue;
                    depthName = n;
                    break;
                }
            }

            Log("[地孔参数] 实例 " + inst.Id.IntegerValue + " 实测 U=" + FmtMm(su) + " V=" + FmtMm(sv) + " 竖直=" + FmtMm(sz) +
                " → 宽=" + (widthName ?? "-") + " 高=" + (heightName ?? "-") + " 深=" + (depthName ?? "-"));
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

        /// <summary>日志用：MEP 类型与截面尺寸。</summary>
        private static string DescribeMep(Element e)
        {
            if (e == null) return "null";
            if (e is Pipe p) return "Pipe DN" + (p.Diameter * MM).ToString("F0");
            if (e is Duct d) return "Duct " + (d.Width * MM).ToString("F0") + "x" + (d.Height * MM).ToString("F0");
            if (e is CableTray t) return "CableTray " + (t.Width * MM).ToString("F0") + "x" + (t.Height * MM).ToString("F0");
            return e.GetType().Name;
        }

        private static FamilySymbol FindSymbol(Document doc)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .FirstOrDefault(s => s.Family != null
                                  && s.Family.Name == FloorHoleConfig.FamilyName
                                  && s.Name == FloorHoleConfig.SymbolName);
        }

        /// <summary>
        /// 目标类别不落盘：按当前文档里「配置的族 + 类型」实时派生。
        /// 族未载入或类别为空 → 置为未识别（-1），预选识别退化为只按族名匹配。
        /// </summary>
        public static void ResolveTargetCategory(Document doc)
        {
            FloorHoleConfig.TargetCategoryId = -1;
            FloorHoleConfig.TargetCategoryName = "";

            if (doc == null || !FloorHoleConfig.HasFamily) return;

            FamilySymbol s = FindSymbol(doc);
            if (s == null)
            {
                Log("[类别] 族未载入当前文档 → 类别未识别：" + FloorHoleConfig.FamilyName + " : " + FloorHoleConfig.SymbolName);
                return;
            }

            if (s.Category == null)
            {
                Log("[类别] 族没有类别（FamilyCategory 为空）→ 类别未识别：" + s.Family.Name);
                return;
            }

            FloorHoleConfig.TargetCategoryId = s.Category.Id.IntegerValue;
            FloorHoleConfig.TargetCategoryName = s.Category.Name;
            Log("[类别] 由族派生 → " + s.Category.Name + "（" + s.Category.Id.IntegerValue + "）");
        }

        private static Level FindLevel(Document doc, double targetZ)
        {
            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            if (levels.Count == 0) throw new Exception("当前项目中没有可用标高，无法放置地孔族。");

            Level lv = null;
            if (!string.IsNullOrEmpty(FloorHoleConfig.LevelName))
                lv = levels.FirstOrDefault(l => l.Name == FloorHoleConfig.LevelName);

            if (lv == null)
                lv = levels.OrderBy(l => Math.Abs(l.Elevation - targetZ)).First();

            return lv;
        }
    }

    // ================================================================
    // 【4】选择过滤器
    // ================================================================
    internal class LinkMepSelectionFilter : ISelectionFilter
    {
        private readonly Document _doc;
        public LinkMepSelectionFilter(Document doc) { _doc = doc; }

        public bool AllowElement(Element elem) { return elem is RevitLinkInstance; }

        public bool AllowReference(Reference reference, XYZ position)
        {
            RevitLinkInstance inst = _doc.GetElement(reference.ElementId) as RevitLinkInstance;
            Document ld = inst == null ? null : inst.GetLinkDocument();
            Element e = ld == null ? null : ld.GetElement(reference.LinkedElementId);
            return WallBiz.IsSupportedMep(e);
        }
    }

    internal class LinkFloorSelectionFilter : ISelectionFilter
    {
        private readonly Document _doc;
        public LinkFloorSelectionFilter(Document doc) { _doc = doc; }

        public bool AllowElement(Element elem)
        {
            if (elem is RevitLinkInstance) return true;
            return IsFloor(elem);
        }

        public bool AllowReference(Reference reference, XYZ position)
        {
            RevitLinkInstance inst = _doc.GetElement(reference.ElementId) as RevitLinkInstance;
            if (inst != null)
            {
                Document ld = inst.GetLinkDocument();
                if (ld == null) return false;
                return IsFloor(ld.GetElement(reference.LinkedElementId));
            }
            return IsFloor(_doc.GetElement(reference.ElementId));
        }

        private static bool IsFloor(Element e)
        {
            if (e == null) return false;
            if (e is Floor) return true;
            return e.Category != null && e.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Floors;
        }
    }
}
