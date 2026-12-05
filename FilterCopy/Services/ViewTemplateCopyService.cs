using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using MEPTools.FilterCopy.Models;

namespace MEPTools.FilterCopy.Services
{
    /// <summary>一个可复制的视图样板（纯数据，供列表绑定）。</summary>
    public class ViewTemplateInfo
    {
        public Document SourceDocument { get; set; }
        public ElementId TemplateId { get; set; }
        public string TemplateName { get; set; }
        public string ViewTypeName { get; set; }
        public int FilterCount { get; set; }
        public bool IsSelected { get; set; }
    }

    /// <summary>
    /// 跨文档复制视图样板：
    /// 1) 列样板来源：当前会话其它已打开的文档 + 当前文档里的 RVT 链接（已载入的取链接文档）；
    /// 2) 列来源文档里全部 IsTemplate 的视图；
    /// 3) ElementTransformUtils.CopyElements(源文档 → 当前文档) 复制样板本体；
    /// 4) 把样板上的过滤器对齐回来：目标文档没同名过滤器就先跨文档复制过滤器，
    ///    再对新样板 AddFilter + SetFilterVisibility + SetFilterOverrides。
    /// 源文档无论是「打开的文档」还是「链接文档」走的是同一套流程；链接只读，
    /// 所以只能从链接复制出来，不能往里写。
    /// 异常隔离到“单个样板 / 单个过滤器”粒度，单个失败不影响其它。
    /// </summary>
    public class ViewTemplateCopyService
    {
        private readonly Document _targetDoc;

        private sealed class FilterSnap
        {
            public ElementId Id;
            public string Name;
            public bool IsVisible;
            public OverrideGraphicSettings Overrides;
        }

        public ViewTemplateCopyService(Document targetDoc)
        {
            _targetDoc = targetDoc;
        }

        // ==================== 1. 源文档 / 样板列表 ====================

        /// <summary>当前会话里所有可作为样板来源的文档（当前文档除外）。</summary>
        public List<Document> CollectSourceDocuments()
        {
            var list = new List<Document>();
            try
            {
                var app = _targetDoc == null ? null : _targetDoc.Application;
                if (app == null) return list;

                foreach (Document d in app.Documents)
                {
                    if (d == null || d.IsLinked || d.IsFamilyDocument) continue;
                    if (IsSameDocument(d, _targetDoc)) continue;
                    if (string.IsNullOrEmpty(d.Title)) continue;
                    list.Add(d);
                }

                list.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception)
            {
                // 枚举失败就返回已收集到的部分
            }

            return list;
        }

        private static bool IsSameDocument(Document a, Document b)
        {
            if (a == null || b == null) return false;
            if (ReferenceEquals(a, b)) return true;
            try
            {
                if (a.Equals(b)) return true;
            }
            catch (Exception)
            {
                // 忽略
            }

            string pa = null, pb = null;
            try
            {
                pa = a.PathName;
                pb = b.PathName;
            }
            catch (Exception)
            {
                // 忽略
            }

            return !string.IsNullOrEmpty(pa) && !string.IsNullOrEmpty(pb) &&
                   string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 样板来源总表：已打开的文档在前，当前文档里的 RVT 链接在后。
        /// 同一个文件既被打开又被链接时只保留一次（优先「已打开」那份）。
        /// </summary>
        public List<SourceDocumentItem> CollectSourceItems()
        {
            var items = new List<SourceDocumentItem>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (Document d in CollectSourceDocuments())
                {
                    string path = SafePath(d);
                    items.Add(new SourceDocumentItem
                    {
                        Doc = d,
                        IsLink = false,
                        Display = DisplayTitle(d),
                        FilePath = path
                    });

                    if (!string.IsNullOrEmpty(path)) seenPaths.Add(path);
                }
            }
            catch (Exception)
            {
                // 枚举打开文档失败就用已收集到的部分
            }

            foreach (SourceDocumentItem link in CollectLinkSources())
            {
                if (!string.IsNullOrEmpty(link.FilePath) && seenPaths.Contains(link.FilePath)) continue;

                items.Add(link);
                if (!string.IsNullOrEmpty(link.FilePath)) seenPaths.Add(link.FilePath);
            }

            return items;
        }

        /// <summary>
        /// 列出当前文档里的 RVT 链接。
        /// 已载入的链接直接带出链接文档（GetLinkDocument），可随即读样板、跨文档复制；
        /// 未载入的也列出来（Doc = null），让用户知道这个文件需要先在「管理链接」里载入。
        /// </summary>
        public List<SourceDocumentItem> CollectLinkSources()
        {
            var list = new List<SourceDocumentItem>();
            if (_targetDoc == null) return list;

            try
            {
                // 同一链接类型可能挂多个实例，取第一个能拿到文档的实例
                var loadedByType = new Dictionary<ElementId, Document>();
                foreach (RevitLinkInstance inst in new FilteredElementCollector(_targetDoc)
                             .OfClass(typeof(RevitLinkInstance))
                             .Cast<RevitLinkInstance>())
                {
                    if (inst == null) continue;

                    Document linkDoc = null;
                    try
                    {
                        linkDoc = inst.GetLinkDocument();
                    }
                    catch (Exception)
                    {
                        linkDoc = null;
                    }

                    if (linkDoc == null || linkDoc.IsFamilyDocument) continue;

                    ElementId typeId = inst.GetTypeId();
                    if (typeId == null || typeId == ElementId.InvalidElementId) continue;
                    if (!loadedByType.ContainsKey(typeId)) loadedByType[typeId] = linkDoc;
                }

                foreach (RevitLinkType linkType in new FilteredElementCollector(_targetDoc)
                             .OfClass(typeof(RevitLinkType))
                             .Cast<RevitLinkType>())
                {
                    if (linkType == null) continue;

                    Document linkDoc;
                    loadedByType.TryGetValue(linkType.Id, out linkDoc);

                    if (linkDoc != null)
                    {
                        list.Add(new SourceDocumentItem
                        {
                            Doc = linkDoc,
                            IsLink = true,
                            Display = DisplayTitle(linkDoc) + "（链接）",
                            FilePath = SafePath(linkDoc)
                        });
                    }
                    else
                    {
                        list.Add(new SourceDocumentItem
                        {
                            Doc = null,
                            IsLink = true,
                            Display = LinkTypeName(linkType) + "（链接·未载入）",
                            FilePath = LinkTypePath(linkType)
                        });
                    }
                }

                // 已载入的排前面，同类按名称排，和打开文档的分组习惯一致
                list.Sort((a, b) =>
                {
                    if (a.IsAvailable != b.IsAvailable) return a.IsAvailable ? -1 : 1;
                    return string.Compare(a.Display, b.Display, StringComparison.OrdinalIgnoreCase);
                });
            }
            catch (Exception)
            {
                // 链接列不出来就返回已收集到的部分，由界面提示
            }

            return list;
        }

        /// <summary>收集指定文档里的全部视图样板。</summary>
        public List<ViewTemplateInfo> CollectTemplates(Document sourceDoc)
        {
            var list = new List<ViewTemplateInfo>();
            if (sourceDoc == null) return list;

            try
            {
                foreach (View v in new FilteredElementCollector(sourceDoc)
                             .OfClass(typeof(View))
                             .Cast<View>()
                             .Where(v => v != null && v.IsTemplate)
                             .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
                {
                    int filterCount = 0;
                    try
                    {
                        filterCount = v.GetFilters().Count;
                    }
                    catch (Exception)
                    {
                        filterCount = 0;
                    }

                    list.Add(new ViewTemplateInfo
                    {
                        SourceDocument = sourceDoc,
                        TemplateId = v.Id,
                        TemplateName = v.Name,
                        ViewTypeName = v.ViewType.ToString(),
                        FilterCount = filterCount,
                        IsSelected = false
                    });
                }
            }
            catch (Exception)
            {
                // 列不出来就返回空列表，由 UI 提示
            }

            return list;
        }

        // ==================== 2. 复制（一个事务内完成） ====================

        public TransferResult CopyTemplates(IList<ViewTemplateInfo> templates)
        {
            var result = new TransferResult();
            if (templates == null || templates.Count == 0 || _targetDoc == null) return result;

            HashSet<string> usedNames = CollectTemplateNames(_targetDoc);
            var filterMap = CollectFilters(_targetDoc);

            using (var tx = new Transaction(_targetDoc, "复制视图样板"))
            {
                tx.Start();
                bool committed = false;
                try
                {
                    foreach (ViewTemplateInfo info in templates)
                    {
                        try
                        {
                            CopyOne(info, usedNames, filterMap, result);
                        }
                        catch (Exception ex)
                        {
                            result.FailCount++;
                            result.Log.Add("[样板失败] " + SafeName(info) + " — " + ex.Message + LinkHint(info));
                        }
                    }

                    tx.Commit();
                    committed = true;
                }
                catch (Exception ex)
                {
                    result.Log.Add("[事务失败] 复制视图样板提交失败，已回滚 — " + ex.Message);
                }
                finally
                {
                    if (!committed)
                    {
                        try
                        {
                            if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack();
                        }
                        catch (Exception)
                        {
                            // 忽略
                        }
                    }
                }
            }

            return result;
        }

        private void CopyOne(ViewTemplateInfo info,
                             HashSet<string> usedNames,
                             Dictionary<string, ElementId> filterMap,
                             TransferResult result)
        {
            Document srcDoc = info.SourceDocument;
            Document dstDoc = _targetDoc;

            View srcTpl = srcDoc == null ? null : srcDoc.GetElement(info.TemplateId) as View;
            if (srcTpl == null || !srcTpl.IsTemplate)
            {
                result.FailCount++;
                result.Log.Add("[样板失败] " + SafeName(info) + " — 源文档里找不到该样板（可能已被删除）。");
                return;
            }

            List<FilterSnap> snaps = ReadFilterSnaps(srcDoc, srcTpl);

            // 跨文档复制样板本体（源可以是打开的文档，也可以是链接文档）
            ICollection<ElementId> copied = ElementTransformUtils.CopyElements(
                srcDoc, new List<ElementId> { info.TemplateId }, dstDoc, Transform.Identity, CreateCopyOptions());

            View newTpl = null;
            if (copied != null)
            {
                // 复制可能连带生成依赖元素，所以按类型挑出真正的新样板，不盲取第一个
                foreach (ElementId id in copied)
                {
                    View v = dstDoc.GetElement(id) as View;
                    if (v != null && v.IsTemplate)
                    {
                        newTpl = v;
                        break;
                    }
                }
            }

            if (newTpl == null)
            {
                result.FailCount++;
                result.Log.Add("[样板失败] " + SafeName(info) + " — 复制后没有拿到新样板元素。");
                return;
            }

            EnsureUniqueName(newTpl, usedNames);   // 当前文档已有同名样板时给副本加后缀

            int applied = ApplyFilters(srcDoc, dstDoc, newTpl, snaps, filterMap, result);

            result.SuccessCount++;
            result.Log.Add("[样板已复制] " + DocLabel(srcDoc) + " / " + srcTpl.Name +
                           " → 当前文档「" + newTpl.Name + "」，过滤器 " + applied + " 个。");
        }

        // ==================== 2.5 只把过滤器写到指定视图 ====================

        /// <summary>
        /// 把某个视图样板（可来自其它文档 / 链接）的过滤器直接写到指定视图上：
        /// 只搬 过滤器 + 可见性 + 图形替换，不创建样板、不绑样板、不动视图其它设置；
        /// 目标视图原有过滤器保留，同名过滤器只更新设置（与「复制视图过滤器」的默认合并模式一致）。
        /// 注意：返回值的 SuccessCount 是「成功写入的过滤器个数」，不是视图个数（这里只有一个目标视图）。
        /// </summary>
        public TransferResult CopyFiltersToView(ViewTemplateInfo info, View targetView)
        {
            var result = new TransferResult();
            if (info == null || targetView == null || _targetDoc == null) return result;

            Document srcDoc = info.SourceDocument;
            View srcTpl = srcDoc == null ? null : srcDoc.GetElement(info.TemplateId) as View;
            if (srcTpl == null || !srcTpl.IsTemplate)
            {
                result.FailCount = 1;
                result.Log.Add("[过滤器复制失败] " + SafeName(info) + " — 源文档里找不到该样板（可能已被删除）。");
                return result;
            }

            List<FilterSnap> snaps = ReadFilterSnaps(srcDoc, srcTpl);
            if (snaps.Count == 0)
            {
                result.Log.Add("[无可复制] " + srcTpl.Name + " — 该样板里没有任何过滤器。");
                return result;
            }

            Dictionary<string, ElementId> filterMap = CollectFilters(_targetDoc);
            int applied = 0;

            using (var tx = new Transaction(_targetDoc, "复制视图过滤器到当前视图"))
            {
                tx.Start();
                bool committed = false;
                try
                {
                    applied = ApplySnapsToView(srcDoc, _targetDoc, targetView, snaps, filterMap, result);
                    result.SuccessCount = applied;

                    result.Log.Add(applied > 0
                        ? "[过滤器已复制] " + DocLabel(srcDoc) + " / " + srcTpl.Name +
                          " → 视图「" + targetView.Name + "」，成功 " + applied + " / 共 " + snaps.Count + " 个过滤器。"
                        : "[过滤器未写入] " + srcTpl.Name + " → 视图「" + targetView.Name +
                          "」，" + snaps.Count + " 个过滤器全部未能写入。");

                    tx.Commit();
                    committed = true;
                }
                catch (Exception ex)
                {
                    result.Log.Add("[事务失败] 复制视图过滤器失败，已回滚 — " + ex.Message);
                }
                finally
                {
                    if (!committed)
                    {
                        try
                        {
                            if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack();
                        }
                        catch (Exception)
                        {
                            // 忽略
                        }
                    }
                }
            }

            return result;
        }

        // ==================== 3. 过滤器对齐 ====================

        private static List<FilterSnap> ReadFilterSnaps(Document srcDoc, View srcTpl)
        {
            var snaps = new List<FilterSnap>();
            ICollection<ElementId> ids;
            try
            {
                ids = srcTpl.GetFilters();
            }
            catch (Exception)
            {
                return snaps;
            }

            foreach (ElementId id in ids)
            {
                try
                {
                    var fe = srcDoc.GetElement(id) as FilterElement;
                    snaps.Add(new FilterSnap
                    {
                        Id = id,
                        Name = fe == null || string.IsNullOrEmpty(fe.Name) ? id.ToString() : fe.Name,
                        IsVisible = srcTpl.GetFilterVisibility(id),
                        // OverrideGraphicSettings 是引用类型，必须 new 副本
                        Overrides = new OverrideGraphicSettings(srcTpl.GetFilterOverrides(id))
                    });
                }
                catch (Exception)
                {
                    // 单个过滤器读不到就跳过
                }
            }

            return snaps;
        }

        private static int ApplyFilters(Document srcDoc, Document dstDoc, View newTpl,
                                        List<FilterSnap> snaps,
                                        Dictionary<string, ElementId> filterMap,
                                        TransferResult result)
        {
            if (snaps.Count == 0) return 0;

            var applied = new List<ElementId>();
            try
            {
                applied.AddRange(newTpl.GetFilters());
            }
            catch (Exception)
            {
                // 忽略
            }

            foreach (FilterSnap snap in snaps)
            {
                try
                {
                    ElementId dstFilterId = filterMap.ContainsKey(snap.Name)
                        ? filterMap[snap.Name]
                        : FindFilterByName(dstDoc, snap.Name);

                    // 目标文档没有同名过滤器 → 跨文档复制一个过来
                    if (dstFilterId == ElementId.InvalidElementId)
                        dstFilterId = CopyFilter(srcDoc, dstDoc, snap.Id);

                    if (dstFilterId == ElementId.InvalidElementId)
                    {
                        result.Log.Add("[过滤器跳过] " + newTpl.Name + " / " + snap.Name +
                                       " — 当前文档里无法建立同名过滤器。");
                        continue;
                    }

                    filterMap[snap.Name] = dstFilterId;

                    if (!applied.Contains(dstFilterId))
                    {
                        newTpl.AddFilter(dstFilterId);
                        applied.Add(dstFilterId);
                    }

                    newTpl.SetFilterVisibility(dstFilterId, snap.IsVisible);
                    if (snap.Overrides != null)
                        newTpl.SetFilterOverrides(dstFilterId, new OverrideGraphicSettings(snap.Overrides));
                }
                catch (Exception ex)
                {
                    // 单个过滤器失败不影响其它过滤器
                    result.Log.Add("[过滤器失败] " + newTpl.Name + " / " + snap.Name + " — " + ex.Message);
                }
            }

            return applied.Count;
        }

        /// <summary>
        /// 把读出来的过滤器快照逐个写到目标视图，返回「成功写入的过滤器个数」。
        /// 与 ApplyFilters 的区别只在返回值口径（那边返回目标视图过滤器总数），
        /// 写盘步骤完全一致：先 AddFilter、再 SetFilterVisibility、最后 SetFilterOverrides。
        /// 异常隔离到单个过滤器粒度。
        /// </summary>
        private static int ApplySnapsToView(Document srcDoc, Document dstDoc, View target,
                                            List<FilterSnap> snaps,
                                            Dictionary<string, ElementId> filterMap,
                                            TransferResult result)
        {
            int ok = 0;

            var existing = new HashSet<ElementId>();
            try
            {
                foreach (ElementId id in target.GetFilters()) existing.Add(id);
            }
            catch (Exception)
            {
                // 读不到现有过滤器就当空集，AddFilter 时会兜底
            }

            foreach (FilterSnap snap in snaps)
            {
                try
                {
                    ElementId dstFilterId = filterMap.ContainsKey(snap.Name)
                        ? filterMap[snap.Name]
                        : FindFilterByName(dstDoc, snap.Name);

                    // 目标文档没有同名过滤器 → 跨文档复制一个过来
                    if (dstFilterId == ElementId.InvalidElementId)
                        dstFilterId = CopyFilter(srcDoc, dstDoc, snap.Id);

                    if (dstFilterId == ElementId.InvalidElementId)
                    {
                        result.Log.Add("[过滤器跳过] " + target.Name + " / " + snap.Name +
                                       " — 当前文档里无法建立同名过滤器。");
                        continue;
                    }

                    filterMap[snap.Name] = dstFilterId;

                    if (!existing.Contains(dstFilterId))
                    {
                        target.AddFilter(dstFilterId);
                        existing.Add(dstFilterId);
                    }

                    target.SetFilterVisibility(dstFilterId, snap.IsVisible);
                    if (snap.Overrides != null)
                        target.SetFilterOverrides(dstFilterId, new OverrideGraphicSettings(snap.Overrides));

                    ok++;
                }
                catch (Exception ex)
                {
                    // 单个过滤器失败不影响其它过滤器
                    result.Log.Add("[过滤器失败] " + target.Name + " / " + snap.Name + " — " + ex.Message);
                }
            }

            return ok;
        }

        private static ElementId CopyFilter(Document srcDoc, Document dstDoc, ElementId srcFilterId)
        {
            try
            {
                ICollection<ElementId> copied = ElementTransformUtils.CopyElements(
                    srcDoc, new List<ElementId> { srcFilterId }, dstDoc, Transform.Identity, CreateCopyOptions());

                if (copied != null)
                {
                    foreach (ElementId id in copied)
                    {
                        var fe = dstDoc.GetElement(id) as FilterElement;
                        if (fe != null) return fe.Id;
                    }
                }
            }
            catch (Exception)
            {
                // 类别缺失 / 参数不可用：由调用方记日志
            }

            return ElementId.InvalidElementId;
        }

        // ==================== 4. 小工具 ====================

        private static Dictionary<string, ElementId> CollectFilters(Document doc)
        {
            var map = new Dictionary<string, ElementId>(StringComparer.OrdinalIgnoreCase);
            if (doc == null) return map;

            try
            {
                foreach (FilterElement fe in new FilteredElementCollector(doc)
                             .OfClass(typeof(FilterElement))
                             .Cast<FilterElement>())
                {
                    if (fe == null || string.IsNullOrEmpty(fe.Name)) continue;
                    map[fe.Name] = fe.Id;
                }
            }
            catch (Exception)
            {
                // 忽略
            }

            return map;
        }

        private static ElementId FindFilterByName(Document doc, string name)
        {
            if (doc == null || string.IsNullOrEmpty(name)) return ElementId.InvalidElementId;

            try
            {
                foreach (FilterElement fe in new FilteredElementCollector(doc)
                             .OfClass(typeof(FilterElement))
                             .Cast<FilterElement>())
                {
                    if (fe == null) continue;
                    if (string.Equals(fe.Name, name, StringComparison.OrdinalIgnoreCase)) return fe.Id;
                }
            }
            catch (Exception)
            {
                // 忽略
            }

            return ElementId.InvalidElementId;
        }

        private static HashSet<string> CollectTemplateNames(Document doc)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (View v in new FilteredElementCollector(doc)
                             .OfClass(typeof(View))
                             .Cast<View>()
                             .Where(v => v != null && v.IsTemplate))
                {
                    names.Add(v.Name);
                }
            }
            catch (Exception)
            {
                // 忽略
            }

            return names;
        }

        private static void EnsureUniqueName(View tpl, HashSet<string> usedNames)
        {
            string baseName = tpl.Name;
            if (!usedNames.Contains(baseName))
            {
                usedNames.Add(baseName);
                return;
            }

            for (int i = 2; i < 1000; i++)
            {
                string candidate = baseName + " (" + i + ")";
                if (usedNames.Contains(candidate)) continue;

                try
                {
                    tpl.Name = candidate;
                    usedNames.Add(candidate);
                    return;
                }
                catch (Exception)
                {
                    // 换下一个后缀
                }
            }
        }

        private static string SafeName(ViewTemplateInfo info)
        {
            if (info == null) return "?";
            return string.IsNullOrEmpty(info.TemplateName) ? "?" : info.TemplateName;
        }

        private static string DocTitle(Document doc)
        {
            if (doc == null) return "?";
            try
            {
                return string.IsNullOrEmpty(doc.Title) ? "?" : doc.Title;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        /// <summary>日志里的来源标注：链接文档额外带「（链接）」，方便复盘时看出是哪一类来源。</summary>
        private static string DocLabel(Document doc)
        {
            string title = DocTitle(doc);
            try
            {
                return doc != null && doc.IsLinked ? title + "（链接）" : title;
            }
            catch (Exception)
            {
                return title;
            }
        }

        /// <summary>下拉框显示名，未保存的文档也要有个能认的名字。</summary>
        private static string DisplayTitle(Document doc)
        {
            if (doc == null) return "（未命名文档）";
            try
            {
                return string.IsNullOrEmpty(doc.Title) ? "（未命名文档）" : doc.Title;
            }
            catch (Exception)
            {
                return "（未命名文档）";
            }
        }

        /// <summary>来源是链接时的额外提示：链接里的视图若复制不过去，就先把文件单独打开再复制。</summary>
        private static string LinkHint(ViewTemplateInfo info)
        {
            Document src = info == null ? null : info.SourceDocument;
            bool isLink;
            try
            {
                isLink = src != null && src.IsLinked;
            }
            catch (Exception)
            {
                isLink = false;
            }

            return isLink
                ? "（来源是链接文件：若 Revit 拒绝复制，可把该链接文件单独打开，再从「已打开文档」里复制）"
                : string.Empty;
        }

        /// <summary>
        /// 跨文档复制统一入口：同名类型/过滤器冲突时按「沿用目标文档已有」处理。
        /// 不设 handler 时 Revit 会弹模态选择框，API 事务里弹框会卡住整个命令。
        /// </summary>
        private static CopyPasteOptions CreateCopyOptions()
        {
            var options = new CopyPasteOptions();
            options.SetDuplicateTypeNamesHandler(new KeepDestinationTypesHandler());
            return options;
        }

        private sealed class KeepDestinationTypesHandler : IDuplicateTypeNamesHandler
        {
            public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args)
            {
                return DuplicateTypeAction.UseDestinationTypes;
            }
        }

        private static string SafePath(Document doc)
        {
            if (doc == null) return null;
            try
            {
                string path = doc.PathName;
                return string.IsNullOrEmpty(path) ? null : path;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string LinkTypeName(RevitLinkType linkType)
        {
            try
            {
                return string.IsNullOrEmpty(linkType.Name) ? "（未命名链接）" : linkType.Name;
            }
            catch (Exception)
            {
                return "（未命名链接）";
            }
        }

        /// <summary>未载入的链接只能从类型上拿文件路径，拿不到就返回 null（仅用于去重）。</summary>
        private static string LinkTypePath(RevitLinkType linkType)
        {
            try
            {
                ExternalFileReference reference = linkType.GetExternalFileReference();
                if (reference == null) return null;

                ModelPath modelPath = reference.GetAbsolutePath();
                if (modelPath == null) return null;

                string path = ModelPathUtils.ConvertModelPathToUserVisiblePath(modelPath);
                return string.IsNullOrEmpty(path) ? null : path;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
