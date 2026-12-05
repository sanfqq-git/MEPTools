using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using MEPTools.Shared;

using Point = System.Drawing.Point;
using Size = System.Drawing.Size;
using Color = System.Drawing.Color;
using Button = System.Windows.Forms.Button;
using Label = System.Windows.Forms.Label;
using Form = System.Windows.Forms.Form;
using ListView = System.Windows.Forms.ListView;
using ListViewItem = System.Windows.Forms.ListViewItem;

namespace MEPTools.MEPGroupTag
{
    /// <summary>
    /// 一次「链接门禁」的判定结果。
    ///
    /// Proceed = false  → 用户在选链接环节取消，调用方直接退出，不进拾取、不做任何修改。
    /// FilterActive = true → 后续拾取只允许 FilterLinkInstanceId 这一个链接实例里的元素。
    /// FilterActive = false → 保持旧行为（不限链接），用于「无链接 / 只有 1 个链接 / 配置关闭 / 收集失败」等情况。
    /// </summary>
    public sealed class LinkGateResult
    {
        /// <summary>是否继续往下走</summary>
        public bool Proceed { get; set; }

        /// <summary>是否启用「只允许某个链接实例」的硬过滤</summary>
        public bool FilterActive { get; set; }

        /// <summary>被锁定的链接实例 Id（FilterActive=false 时恒为 InvalidElementId）</summary>
        public ElementId FilterLinkInstanceId { get; set; }

        /// <summary>被锁定的链接显示名（日志 / 气泡 / 拾取提示用）</summary>
        public string FilterLinkLabel { get; set; }

        /// <summary>PickObjects 用的提示文案</summary>
        public string PickPrompt { get; set; }

        /// <summary>
        /// 锁定链接内「补拾」时的提示文案（FilterActive=false 时为空串）。
        /// 只在第一轮拾取里一根都不属于锁定链接时才用到 —— 属于兜底，不是常规流程。
        /// </summary>
        public string RepickPrompt { get; set; }

        public const string DefaultPickPrompt = "请选择 LINK 中的 MEP 元素，按空格完成";

        private LinkGateResult()
        {
            Proceed = true;
            FilterActive = false;
            FilterLinkInstanceId = ElementId.InvalidElementId;
            FilterLinkLabel = "";
            PickPrompt = DefaultPickPrompt;
            RepickPrompt = "";
        }

        /// <summary>用户取消</summary>
        public static LinkGateResult Cancel()
        {
            return new LinkGateResult { Proceed = false };
        }

        /// <summary>不拦截，按旧行为继续</summary>
        public static LinkGateResult NoFilter()
        {
            return new LinkGateResult { Proceed = true, FilterActive = false };
        }

        /// <summary>锁定到指定链接实例</summary>
        public static LinkGateResult CreateFilter(LinkEntry entry)
        {
            return new LinkGateResult
            {
                Proceed = true,
                FilterActive = true,
                FilterLinkInstanceId = entry.Id,
                FilterLinkLabel = entry.ShortLabel,
                PickPrompt = "仅可选择「" + entry.ShortLabel + "」内的元素（其它链接已锁定），按空格完成",
                RepickPrompt = "已锁定「" + entry.ShortLabel + "」，第一轮拾取里没有属于它的元素；请只在它里面补拾一次（ESC 结束）"
            };
        }
    }

    /// <summary>链接列表里的一行（= 一个 RevitLinkInstance，同名多实例各占一行）</summary>
    public sealed class LinkEntry
    {
        /// <summary>RevitLinkInstance 在宿主文档里的 Id</summary>
        public ElementId Id { get; set; }

        /// <summary>列表序号（1 起）</summary>
        public int Ordinal { get; set; }

        /// <summary>li.Name，形如 "MEP_A.rvt : 1 : 中心到中心"</summary>
        public string InstanceName { get; set; }

        /// <summary>文件名（云模型拿不到路径时退化为文档标题）</summary>
        public string FileLabel { get; set; }

        /// <summary>状态文案（当前候选集里恒为「已载入」，留字段便于以后扩展）</summary>
        public string StateLabel { get; set; }

        /// <summary>本轮拾取里属于该链接的元素个数（-1 = 未知，例如还没拾取时的候选集）</summary>
        public int PickedCount { get; set; } = -1;

        /// <summary>短标签：日志 / 气泡 / 状态栏提示用</summary>
        public string ShortLabel
        {
            get
            {
                string file = string.IsNullOrEmpty(FileLabel) ? "链接" : FileLabel;
                string id = (Id == null) ? "?" : Id.IntegerValue.ToString();
                return "#" + Ordinal + " " + file + "（实例 " + id + "）";
            }
        }
    }

    /// <summary>
    /// 链接门禁：多个 LINK 叠在一起时，先把「要排版的那个链接实例」定下来，
    /// 之后的元素拾取只允许这一个链接，避免混选。
    ///
    /// 规则（与需求逐条对应）：
    ///   ① 列表只列「当前视图可见 + 已载入」的链接实例，按实例 Id 排序，同名多实例各占一行；
    ///   ② 0 个可用链接 → 不拦截（保持旧行为）；
    ///   ③ 只有 1 个可用链接 → 自动锁定，不弹窗；
    ///   ④ ≥2 个 → 弹单选窗体；窗体里还能点「改在图中点选」，在模型里点该链接的任意构件来认定；
    ///   ⑤ 配置 TagGroup.LinkFilter=false 或收集异常 → 不拦截，保证命令一定能跑。
    /// 只负责「决定锁哪个链接」，不碰分组、排序、族解析、建 Tag 任何逻辑。
    /// </summary>
    public static class LinkGate
    {
        /// <summary>总开关：默认开启；置 false 可一键退回旧的「不限链接」行为</summary>
        public const string ConfigKey = "TagGroup.LinkFilter";

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>把窗口句柄包成 IWin32Window，给模态窗体当 Owner 用</summary>
        private sealed class OwnerWindow : IWin32Window
        {
            private readonly IntPtr _handle;
            public OwnerWindow(IntPtr handle) { _handle = handle; }
            public IntPtr Handle { get { return _handle; } }
        }

        /// <summary>
        /// 以 Revit 主窗口为 Owner 显示链接选择窗体，关闭后把前台交还主窗口。
        /// 不指定 Owner 时窗体不属于主窗口，关闭后主窗口拿不回激活状态，
        /// 紧接着进入的拾取会话（PickPoint / PickObject）会一直等激活，表现为卡十几到几十秒。
        /// </summary>
        private static DialogResult ShowDialogOwned(UIDocument uiDoc, Form dlg)
        {
            IntPtr main = IntPtr.Zero;
            try { if (uiDoc != null && uiDoc.Application != null) main = uiDoc.Application.MainWindowHandle; }
            catch { main = IntPtr.Zero; }

            DialogResult dr = main != IntPtr.Zero ? dlg.ShowDialog(new OwnerWindow(main)) : dlg.ShowDialog();

            // 关闭后立刻把前台还给 Revit，别让下一次拾取再去等激活
            try { if (main != IntPtr.Zero) SetForegroundWindow(main); } catch { }

            return dr;
        }

        /// <summary>判定本次是否启用链接门禁；返回 Cancel 时调用方必须直接退出</summary>
        public static LinkGateResult Resolve(UIDocument uiDoc, string commandLabel)
        {
            if (uiDoc == null || uiDoc.Document == null) return LinkGateResult.NoFilter();

            if (!MEPConfig.GetBool(ConfigKey, true))
            {
                MEPLogger.Instance.AppendLine("[链接门禁] 配置 " + ConfigKey + " = false，跳过选链接步骤（保持旧行为）。");
                return LinkGateResult.NoFilter();
            }

            Document doc = uiDoc.Document;
            Autodesk.Revit.DB.View view = uiDoc.ActiveView;

            List<LinkEntry> candidates;
            int unloadedVisible = 0;
            try
            {
                candidates = CollectVisibleLinks(doc, view, out unloadedVisible);
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("[链接门禁] 收集当前视图可见链接", ex);
                MEPLogger.Instance.AppendLine("[链接门禁] 收集失败，本次不拦截，按旧行为继续。");
                return LinkGateResult.NoFilter();
            }

            MEPLogger.Instance.AppendLine("========== 链接门禁 ==========");
            MEPLogger.Instance.AppendLine("  当前视图可见且已载入的链接 = " + candidates.Count + " 个");
            if (unloadedVisible > 0)
                MEPLogger.Instance.AppendLine("  另有 " + unloadedVisible + " 个可见但未载入的链接，已排除（点不到）");

            // ① 没有链接：不打扰，保持旧行为
            if (candidates.Count == 0)
            {
                MEPLogger.Instance.AppendLine("  → 无可用链接，跳过选链接步骤。");
                return LinkGateResult.NoFilter();
            }

            // ② 只有 1 个：自动锁定，不弹窗
            if (candidates.Count == 1)
            {
                MEPLogger.Instance.AppendLine("  → 只有 1 个可用链接，自动锁定：" + candidates[0].ShortLabel + "（不弹窗）");
                return LinkGateResult.CreateFilter(candidates[0]);
            }

            // ③ 多个：弹窗单选，循环处理「改在图中点选被取消 → 回到列表」
            while (true)
            {
                LinkEntry chosen = null;
                bool askPickInView = false;

                using (var dlg = new LinkPickerForm(candidates, unloadedVisible, commandLabel))
                {
                    DialogResult dr = ShowDialogOwned(uiDoc, dlg);
                    if (dr != DialogResult.OK)
                    {
                        MEPLogger.Instance.AppendLine("  → 用户在链接列表里取消，命令结束，未做任何修改。");
                        return LinkGateResult.Cancel();
                    }
                    askPickInView = dlg.PickInViewRequested;
                    chosen = dlg.SelectedEntry;
                }

                if (!askPickInView)
                {
                    if (chosen == null) return LinkGateResult.Cancel();
                    MEPLogger.Instance.AppendLine("  → 用户在列表中选择：" + chosen.ShortLabel);
                    return LinkGateResult.CreateFilter(chosen);
                }

                LinkEntry fromView = PickLinkInView(uiDoc, candidates);
                if (fromView != null)
                {
                    MEPLogger.Instance.AppendLine("  → 用户在图形中点选认定：" + fromView.ShortLabel);
                    return LinkGateResult.CreateFilter(fromView);
                }

                MEPLogger.Instance.AppendLine("  [链接门禁] 图形点选被取消，返回链接列表。");
            }
        }

        /// <summary>锁定的链接是否仍然可用（实例还在、链接文档已打开）；弹窗之后链接被卸载就靠这个提前拦住</summary>
        public static bool IsLinkUsable(Document doc, ElementId linkInstanceId)
        {
            if (doc == null || linkInstanceId == null) return false;
            RevitLinkInstance li = doc.GetElement(linkInstanceId) as RevitLinkInstance;
            if (li == null) return false;
            try { return li.GetLinkDocument() != null; }
            catch { return false; }
        }

        // ======================= 拾取后归组判定（口径甲） =======================

        /// <summary>
        /// 从一批拾取到的链接 Reference 里，按宿主链接实例 Id 归组。
        /// 返回：Key=链接实例 Id，Value=该实例下的 Reference 列表；解析不出来的不计入。
        /// </summary>
        public static Dictionary<ElementId, List<Reference>> GroupRefsByLink(Document doc, IList<Reference> refs)
        {
            var groups = new Dictionary<ElementId, List<Reference>>();
            if (doc == null || refs == null) return groups;

            foreach (Reference reference in refs)
            {
                if (reference == null) continue;

                ElementId instId = reference.ElementId;
                if (instId == null || instId.IntegerValue == ElementId.InvalidElementId.IntegerValue) continue;
                if (reference.LinkedElementId == null ||
                    reference.LinkedElementId.IntegerValue == ElementId.InvalidElementId.IntegerValue) continue;

                RevitLinkInstance inst = doc.GetElement(instId) as RevitLinkInstance;
                if (inst == null) continue;

                if (!groups.TryGetValue(inst.Id, out var list))
                {
                    list = new List<Reference>();
                    groups[inst.Id] = list;
                }
                list.Add(reference);
            }
            return groups;
        }

        /// <summary>
        /// 拾取后门禁：根据这批 Reference 命中的链接实例个数决定是否弹窗。
        ///   · 命中 0 个可识别链接 → NoFilter（保持旧行为，不锁）
        ///   · 命中 1 个        → CreateFilter 自动锁定，不弹窗
        ///   · 命中 ≥2 个       → 弹 LinkPickerForm 让用户锁定一个；取消返回 Cancel
        /// 仅作用于链接拾取结果；本图预选不走这里。
        /// </summary>
        public static LinkGateResult ResolveAfterPicked(UIDocument uiDoc, string commandLabel, IList<Reference> pickedRefs)
        {
            if (uiDoc == null || uiDoc.Document == null) return LinkGateResult.NoFilter();

            Document doc = uiDoc.Document;
            var groups = GroupRefsByLink(doc, pickedRefs);

            MEPLogger.Instance.AppendLine("========== 链接门禁（拾取后判定） ==========");
            MEPLogger.Instance.AppendLine("  拾取命中的链接实例 = " + groups.Count + " 个");

            // 配置总开关关闭：不拦截，保持旧行为
            if (!MEPConfig.GetBool(ConfigKey, true))
            {
                MEPLogger.Instance.AppendLine("  配置 " + ConfigKey + " = false，跳过选链接步骤（保持旧行为）。");
                return LinkGateResult.NoFilter();
            }

            // 0 个可识别链接：保持旧行为，不锁
            if (groups.Count == 0)
            {
                MEPLogger.Instance.AppendLine("  → 未识别到链接归属，不锁定，按旧行为继续。");
                return LinkGateResult.NoFilter();
            }

            // 1 个链接：自动锁定，不弹窗
            if (groups.Count == 1)
            {
                var kv = groups.First();
                RevitLinkInstance inst = doc.GetElement(kv.Key) as RevitLinkInstance;
                string label = inst != null ? SafeInstanceName(inst) : ("实例 " + kv.Key.IntegerValue);
                MEPLogger.Instance.AppendLine("  → 只命中 1 个链接，自动锁定：" + label + "（不弹窗）");
                return LinkGateResult.CreateFilter(new LinkEntry
                {
                    Id = kv.Key,
                    Ordinal = 1,
                    InstanceName = label,
                    FileLabel = SafeFileLabel(inst, inst?.GetLinkDocument()),
                    StateLabel = "已载入"
                });
            }

            // ≥2 个链接：收集当前视图可见链接作为候选，弹窗让用户认定
            Autodesk.Revit.DB.View view = uiDoc.ActiveView;
            List<LinkEntry> candidates;
            int unloadedVisible = 0;
            try
            {
                candidates = CollectVisibleLinks(doc, view, out unloadedVisible);
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("[链接门禁] 收集当前视图可见链接", ex);
                MEPLogger.Instance.AppendLine("  收集候选链接失败，本次不锁定，按旧行为继续。");
                return LinkGateResult.NoFilter();
            }

            // 把拾取命中但不在可见候选集里的链接也补进列表，避免用户认不出来
            foreach (var kv in groups)
            {
                if (candidates.Any(e => e.Id != null && e.Id.IntegerValue == kv.Key.IntegerValue)) continue;
                RevitLinkInstance inst = doc.GetElement(kv.Key) as RevitLinkInstance;
                if (inst == null) continue;
                candidates.Add(new LinkEntry
                {
                    Id = inst.Id,
                    Ordinal = candidates.Count + 1,
                    InstanceName = SafeInstanceName(inst),
                    FileLabel = SafeFileLabel(inst, inst.GetLinkDocument()),
                    StateLabel = "已载入"
                });
            }

            MEPLogger.Instance.AppendLine("  拾取来自多个链接，请锁定本次要排版的那一个。");

            // 给每个候选链接标上「本轮拾取命中几个」：用户照着数字选，不用猜哪个才是刚点的那个
            foreach (LinkEntry entry in candidates)
            {
                List<Reference> hit;
                entry.PickedCount = (entry.Id != null && groups.TryGetValue(entry.Id, out hit)) ? hit.Count : 0;
            }
            MEPLogger.Instance.AppendLine(
                "  候选链接（本轮拾取命中数）：" +
                string.Join("；", candidates.Select(e => e.ShortLabel + " = " + e.PickedCount)));

            while (true)
            {
                LinkEntry chosen = null;
                bool askPickInView = false;

                using (var dlg = new LinkPickerForm(candidates, unloadedVisible, commandLabel))
                {
                    DialogResult dr = ShowDialogOwned(uiDoc, dlg);
                    if (dr != DialogResult.OK)
                    {
                        MEPLogger.Instance.AppendLine("  → 用户在链接列表里取消，命令结束，未做任何修改。");
                        return LinkGateResult.Cancel();
                    }
                    askPickInView = dlg.PickInViewRequested;
                    chosen = dlg.SelectedEntry;
                }

                if (!askPickInView)
                {
                    if (chosen == null) return LinkGateResult.Cancel();
                    MEPLogger.Instance.AppendLine("  → 用户在列表中选择：" + chosen.ShortLabel);
                    MEPLogger.Instance.AppendLine("  → 锁定生效：只保留属于该链接的拾取项，其余链接的自动剔除");
                    return LinkGateResult.CreateFilter(chosen);
                }

                LinkEntry fromView = PickLinkInView(uiDoc, candidates);
                if (fromView != null)
                {
                    MEPLogger.Instance.AppendLine("  → 用户在图形中点选认定：" + fromView.ShortLabel);
                    MEPLogger.Instance.AppendLine("  → 锁定生效：只保留属于该链接的拾取项，其余链接的自动剔除");
                    return LinkGateResult.CreateFilter(fromView);
                }

                MEPLogger.Instance.AppendLine("  [链接门禁] 图形点选被取消，返回链接列表。");
            }
        }

        // ======================= 按锁定链接筛选旧拾取结果 =======================

        /// <summary>
        /// 把第一轮拾取结果按门禁锁定的链接筛一遍：属于锁定实例的留下，其它链接的剔除并写日志。
        /// 未锁定（NoFilter）时原样返回，等于旧行为。
        ///
        /// 刻意只筛「宿主链接实例」，不判类别 —— 风管/管道/桥架的判据两条命令并不完全一样，
        /// 交给各自的解析逻辑处理，这里不越界。
        /// </summary>
        public static List<Reference> FilterRefsToLockedLink(Document doc, IList<Reference> refs, LinkGateResult gate)
        {
            var kept = new List<Reference>();
            if (refs == null) return kept;

            if (gate == null || !gate.FilterActive)
            {
                kept.AddRange(refs.Where(r => r != null));
                return kept;
            }

            int dropped = 0;
            foreach (Reference reference in refs)
            {
                if (reference == null) continue;

                RevitLinkInstance inst = doc == null ? null : doc.GetElement(reference.ElementId) as RevitLinkInstance;
                if (inst == null) continue;

                if (inst.Id.IntegerValue != gate.FilterLinkInstanceId.IntegerValue)
                {
                    MEPLogger.Instance.AppendLine($"  [跳过] 元素来自非目标链接实例 Id={inst.Id.IntegerValue}");
                    dropped++;
                    continue;
                }

                if (reference.LinkedElementId == null ||
                    reference.LinkedElementId.IntegerValue == ElementId.InvalidElementId.IntegerValue) continue;

                kept.Add(reference);
            }

            MEPLogger.Instance.AppendLine(
                $"  [筛选] 第一轮拾取 {refs.Count} 个 → 属于「{gate.FilterLinkLabel}」的 {kept.Count} 个，剔除其它链接 {dropped} 个");
            return kept;
        }

        // ======================= 锁定链接内重新拾取 =======================

        /// <summary>
        /// 在锁定链接内重新拾取一次（只允许锁定实例的元素，其余链接在过滤器层面就点不到）。
        ///
        /// 返回：拾取到的 Reference 列表；用户 ESC / 构造过滤器失败 / 拾取异常 → 返回 null，
        /// 由调用方决定是「沿用第一轮结果」还是「提示后结束」。本方法绝不抛异常，也绝不结束命令。
        /// </summary>
        /// <param name="filterFactory">按锁定实例 Id 构造拾取过滤器（各命令用自己的 LinkMepSelectionFilter）</param>
        public static IList<Reference> RepickInLockedLink(UIDocument uiDoc, LinkGateResult gate,
            Func<ElementId, ISelectionFilter> filterFactory)
        {
            if (uiDoc == null || uiDoc.Document == null) return null;
            if (gate == null || !gate.FilterActive) return null;
            if (filterFactory == null) return null;

            ISelectionFilter filter;
            try
            {
                filter = filterFactory(gate.FilterLinkInstanceId);
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("[链接门禁] 构造锁定拾取过滤器", ex);
                return null;
            }
            if (filter == null) return null;

            string prompt = string.IsNullOrEmpty(gate.RepickPrompt)
                ? "请只在「" + gate.FilterLinkLabel + "」内拾取，按空格完成"
                : gate.RepickPrompt;

            try
            {
                InfoCenterTip.Show(prompt);

                using (var finisher = new SpaceKeyFinisher())
                {
                    finisher.Enable();
                    IList<Reference> repicked = uiDoc.Selection.PickObjects(
                        ObjectType.LinkedElement, filter, prompt);

                    if (repicked == null || repicked.Count == 0)
                    {
                        MEPLogger.Instance.AppendLine("  [链接门禁] 锁定链接内重拾为空，按取消处理。");
                        return null;
                    }

                    MEPLogger.Instance.AppendLine("  [链接门禁] 锁定链接内重拾完成：" + repicked.Count + " 个元素。");
                    return repicked;
                }
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                MEPLogger.Instance.AppendLine("  [链接门禁] 锁定链接内重拾被 ESC 取消。");
                return null;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("[链接门禁] 锁定链接内重拾", ex);
                return null;
            }
        }

        // ======================= 候选集 =======================

        /// <summary>
        /// 只收「当前视图可见 + 已载入」的链接实例。
        /// 视图相关收集器天然排除被 VG 关掉 / 未载入的链接，正好等于「用户点得到」的集合。
        /// 视图取不到时退化为全文档收集（只影响列表长度，不影响后续过滤）。
        /// </summary>
        private static List<LinkEntry> CollectVisibleLinks(Document doc, Autodesk.Revit.DB.View view, out int unloadedVisible)
        {
            unloadedVisible = 0;
            var list = new List<LinkEntry>();

            List<RevitLinkInstance> instances;
            if (view != null)
            {
                instances = new FilteredElementCollector(doc, view.Id)
                    .OfClass(typeof(RevitLinkInstance))
                    .Cast<RevitLinkInstance>()
                    .ToList();
            }
            else
            {
                instances = new FilteredElementCollector(doc)
                    .OfClass(typeof(RevitLinkInstance))
                    .Cast<RevitLinkInstance>()
                    .ToList();
            }

            // 按实例 Id 排序：每次运行顺序一致，序号稳定
            foreach (RevitLinkInstance li in instances.OrderBy(x => x.Id.IntegerValue))
            {
                Document linkDoc = null;
                try { linkDoc = li.GetLinkDocument(); } catch { }

                if (linkDoc == null)
                {
                    unloadedVisible++;
                    continue;
                }

                list.Add(new LinkEntry
                {
                    Id = li.Id,
                    Ordinal = list.Count + 1,
                    InstanceName = SafeInstanceName(li),
                    FileLabel = SafeFileLabel(li, linkDoc),
                    StateLabel = "已载入"
                });
            }

            return list;
        }

        private static string SafeInstanceName(RevitLinkInstance li)
        {
            try
            {
                string n = li.Name;
                return string.IsNullOrEmpty(n) ? "链接实例 " + li.Id.IntegerValue : n;
            }
            catch
            {
                return "链接实例 " + li.Id.IntegerValue;
            }
        }

        private static string SafeFileLabel(RevitLinkInstance li, Document linkDoc)
        {
            string path = "";
            try { path = linkDoc.PathName ?? ""; } catch { }

            string file = "";
            try { file = string.IsNullOrEmpty(path) ? linkDoc.Title : Path.GetFileName(path); } catch { }

            if (string.IsNullOrEmpty(file)) file = "链接 " + li.Id.IntegerValue;
            return file;
        }

        // ======================= 图形方式认定链接 =======================

        /// <summary>
        /// 在模型里点一下目标链接的任意构件，用该 Reference 的宿主 Id 反推是哪个链接实例。
        /// 取消 / 点到不在候选集里的链接 → 返回 null，由调用方回列表。
        /// </summary>
        private static LinkEntry PickLinkInView(UIDocument uiDoc, List<LinkEntry> candidates)
        {
            Document doc = uiDoc.Document;
            try
            {
                Reference picked = uiDoc.Selection.PickObject(
                    ObjectType.LinkedElement,
                    new AnyLinkElementFilter(doc),
                    "请点选目标链接内的任意构件（只需点一下，用来认定要锁定哪个链接）；ESC 返回列表");

                if (picked == null) return null;

                RevitLinkInstance inst = doc.GetElement(picked.ElementId) as RevitLinkInstance;
                if (inst == null) return null;

                LinkEntry hit = candidates.FirstOrDefault(e => e.Id != null && e.Id.IntegerValue == inst.Id.IntegerValue);
                if (hit == null)
                {
                    InfoCenterTip.Show("这个链接不在可选的链接列表里（可能未载入或当前视图不可见），请重新选择。");
                    return null;
                }
                return hit;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("[链接门禁] 图形点选链接", ex);
                return null;
            }
        }

        /// <summary>图形点选阶段：允许点任意已载入链接内的任意构件（只用来认定链接，不限定类别）</summary>
        private class AnyLinkElementFilter : ISelectionFilter
        {
            private readonly Document _doc;
            public AnyLinkElementFilter(Document doc) { _doc = doc; }

            public bool AllowElement(Element elem) { return elem is RevitLinkInstance; }

            public bool AllowReference(Reference reference, XYZ position)
            {
                if (reference == null) return false;

                RevitLinkInstance inst = _doc.GetElement(reference.ElementId) as RevitLinkInstance;
                if (inst == null) return false;

                Document linkDoc = inst.GetLinkDocument();
                if (linkDoc == null) return false;

                if (reference.LinkedElementId == null ||
                    reference.LinkedElementId.IntegerValue == ElementId.InvalidElementId.IntegerValue) return false;

                return linkDoc.GetElement(reference.LinkedElementId) != null;
            }
        }
    }

    /// <summary>
    /// 链接单选窗体：只做「选一个链接」，不做任何模型读写。
    /// 确定 / 双击 → SelectedEntry + DialogResult.OK
    /// 改在图中点选 → PickInViewRequested = true + DialogResult.OK（由调用方去图上拾取）
    /// 取消 / ESC / 关窗 → DialogResult.Cancel
    /// </summary>
    public class LinkPickerForm : Form
    {
        private readonly List<LinkEntry> _entries;
        private readonly int _unloadedVisible;
        private readonly string _commandLabel;

        private ListView _list;
        private Label _lblHint;
        private Button _btnOk;
        private Button _btnPickInView;
        private Button _btnCancel;

        /// <summary>列表里选中的链接（PickInViewRequested=true 时为 null）</summary>
        public LinkEntry SelectedEntry { get; private set; }

        /// <summary>用户是否点了「改在图中点选」</summary>
        public bool PickInViewRequested { get; private set; }

        public LinkPickerForm(List<LinkEntry> entries, int unloadedVisible, string commandLabel)
        {
            _entries = entries ?? new List<LinkEntry>();
            _unloadedVisible = unloadedVisible;
            _commandLabel = commandLabel;
            InitializeUI();
            FillList();
        }

        private void InitializeUI()
        {
            this.Text = "选择要排版的链接" + (string.IsNullOrEmpty(_commandLabel) ? "" : " - " + _commandLabel);
            this.ClientSize = new Size(760, 460);
            this.MinimumSize = new Size(640, 380);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.FormBorderStyle = FormBorderStyle.Sizable;
            this.MinimizeBox = false;
            this.MaximizeBox = false;
            this.ShowInTaskbar = false;
            this.Font = new Font("Microsoft YaHei", 9F, FontStyle.Regular, GraphicsUnit.Point, 134);

            _list = new ListView
            {
                Location = new Point(12, 12),
                Size = new Size(736, 356),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                View = System.Windows.Forms.View.Details,
                FullRowSelect = true,
                MultiSelect = false,
                HideSelection = false,
                GridLines = true
            };
            _list.Columns.Add("序号", 60, HorizontalAlignment.Left);
            _list.Columns.Add("链接实例", 320, HorizontalAlignment.Left);
            _list.Columns.Add("文件", 240, HorizontalAlignment.Left);
            _list.Columns.Add("本次拾取", 100, HorizontalAlignment.Left);
            _list.DoubleClick += (s, e) => AcceptCurrent();

            this.Controls.Add(_list);

            string hint = "拾取的元素来自多个链接。双击或点【确定】锁定所选链接：锁定后只保留属于它的元素，其它链接的自动剔除。看「本次拾取」列，选你刚点的那一个链接。";
            if (_unloadedVisible > 0)
                hint += "\n另有 " + _unloadedVisible + " 个链接在当前视图可见但未载入，已排除。";

            _lblHint = new Label
            {
                Text = hint,
                Location = new Point(12, 376),
                Size = new Size(736, 40),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = Color.Gray
            };
            this.Controls.Add(_lblHint);

            int btnY = this.ClientSize.Height - 44;

            _btnPickInView = new Button
            {
                Text = "改在图中点选",
                Location = new Point(12, btnY),
                Size = new Size(120, 30),
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left
            };
            _btnPickInView.Click += BtnPickInView_Click;
            this.Controls.Add(_btnPickInView);

            _btnOk = new Button
            {
                Text = "确定",
                Location = new Point(this.ClientSize.Width - 232, btnY),
                Size = new Size(100, 30),
                DialogResult = DialogResult.None,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            _btnOk.Click += (s, e) => AcceptCurrent();
            this.Controls.Add(_btnOk);

            _btnCancel = new Button
            {
                Text = "取消",
                Location = new Point(this.ClientSize.Width - 122, btnY),
                Size = new Size(100, 30),
                DialogResult = DialogResult.Cancel,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Right
            };
            this.Controls.Add(_btnCancel);

            this.AcceptButton = _btnPickInView;   // 回车/空格 = 改在图中点选（默认焦点按钮）
            this.CancelButton = _btnCancel;  // ESC = 取消
            this.Shown += (s, e) =>
            {
                this.Activate();
                this.BringToFront();
                // 默认焦点落到「改在图中点选」，按空格即可继续图面拾取；不再先聚焦列表
                _btnPickInView.Focus();
                _btnPickInView.Select();
            };
        }

        private void FillList()
        {
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                foreach (LinkEntry entry in _entries)
                {
                    var item = new ListViewItem(new[]
                    {
                        "#" + entry.Ordinal,
                        entry.InstanceName ?? "",
                        entry.FileLabel ?? "",
                        entry.PickedCount < 0 ? "-" : entry.PickedCount + " 个"
                    });
                    item.Tag = entry;
                    _list.Items.Add(item);
                }
            }
            finally
            {
                _list.EndUpdate();
            }

            if (_list.Items.Count > 0)
            {
                _list.Items[0].Selected = true;
                _list.Items[0].Focused = true;
            }
        }

        private void AcceptCurrent()
        {
            if (_list.SelectedItems.Count == 0) return;

            LinkEntry entry = _list.SelectedItems[0].Tag as LinkEntry;
            if (entry == null) return;

            PickInViewRequested = false;
            SelectedEntry = entry;
            this.DialogResult = DialogResult.OK;
        }

        private void BtnPickInView_Click(object sender, EventArgs e)
        {
            PickInViewRequested = true;
            SelectedEntry = null;
            this.DialogResult = DialogResult.OK;
        }
    }
}