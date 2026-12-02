using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MEPTools.Shared;

namespace MEPTools.WorksetManager
{
    [Transaction(TransactionMode.Manual)]
    public class CmdSetDefaultWorkset : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;

            MEPLogger.Instance.StartSession("提取并设置默认工作集");

            if (!doc.IsWorkshared)
            {
                InfoCenterTip.Show("当前文档未开启工作共享");
                MEPLogger.Instance.EndSession("Failed: Document is not workshared.");
                return Result.Cancelled;
            }

            try
            {
                // 1. 获取元素（放开多选）
                var filter = new MEPElementSelectionFilter();
                List<Element> selectedElements = MEPSelectionHelper.GetElements(
                    uidoc,
                    filter,
                    "请选择参考元素的 MEP 元素",
                    "请在视图中选择元素以提取其工作集，按空格键结束",
                    minCount: 1,
                    useSpaceKey: false,
                    singlePick: false
                );

                if (selectedElements == null || selectedElements.Count == 0) return Result.Cancelled;

                // 2. 统计各元素当前所在工作集（仅统计能读到工作集参数的元素）
                WorksetTable worksetTable = doc.GetWorksetTable();
                var worksetCount = new Dictionary<int, int>();
                int skipParamCount = 0;

                foreach (Element elem in selectedElements)
                {
                    Parameter param = elem.get_Parameter(BuiltInParameter.ELEM_PARTITION_PARAM);
                    if (param == null)
                    {
                        skipParamCount++;
                        MEPLogger.Instance.AppendLine($"元素 {elem.Id} 没有 ELEM_PARTITION_PARAM 参数，已跳过统计。");
                        continue;
                    }

                    int wsIntId = param.AsInteger();
                    if (worksetCount.ContainsKey(wsIntId))
                        worksetCount[wsIntId]++;
                    else
                        worksetCount[wsIntId] = 1;
                }

                if (worksetCount.Count == 0)
                {
                    InfoCenterTip.Show("选中的元素不存在工作集参数");
                    MEPLogger.Instance.EndSession("Failed: No valid workset parameter.");
                    return Result.Cancelled;
                }

                // 3. 找出计数最高的工作集，判断是否存在唯一多数
                int maxCount = worksetCount.Values.Max();
                var topWorksets = worksetCount
                    .Where(kv => kv.Value == maxCount)
                    .OrderBy(kv => kv.Key)
                    .ToList();

                bool hasUniqueMajority = topWorksets.Count == 1;
                int targetWorksetIntId = topWorksets[0].Key;
                WorksetId targetWorksetId = new WorksetId(targetWorksetIntId);
                Workset targetWorkset = worksetTable.GetWorkset(targetWorksetId);

                if (targetWorkset == null)
                {
                    InfoCenterTip.Show("无法识别目标工作集");
                    MEPLogger.Instance.AppendLine($"无法找到 WorksetId 为 {targetWorksetIntId} 的工作集。");
                    MEPLogger.Instance.EndSession("Failed: Workset not found.");
                    return Result.Cancelled;
                }

                int totalValid = worksetCount.Values.Sum();

                // 4. 按三种情况分流提示
                if (worksetCount.Count > 1)
                {
                    var breakdown = new StringBuilder();
                    foreach (var kv in worksetCount.OrderByDescending(k => k.Value))
                    {
                        Workset ws = worksetTable.GetWorkset(new WorksetId(kv.Key));
                        string wsName = ws != null ? ws.Name : kv.Key.ToString();
                        breakdown.AppendLine($"• 【{wsName}】：{kv.Value} 个");
                    }

                    if (hasUniqueMajority)
                    {
                        // b：存在唯一多数，中心气泡提示后直接设置
                        InfoCenterTip.Show(
                            $"采用多数工作集【{targetWorkset.Name}】（{maxCount} 个 / 共 {totalValid} 个）");
                    }
                    else
                    {
                        // c：并列第一（无唯一多数），弹窗确认，默认焦点在“是”，空格即可确认
                        var dialog = new TaskDialog("设置默认工作集");
                        dialog.MainInstruction = "选中元素分属多个工作集，未形成多数";
                        dialog.MainContent =
                            "各工作集数量如下：\n" +
                            breakdown +
                            $"\n将采用工作集【{targetWorkset.Name}】设为默认工作集。\n\n" +
                            "选择“是”继续；选择“否”取消本次操作。";
                        dialog.CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No;
                        dialog.DefaultButton = TaskDialogResult.Yes;

                        if (dialog.Show() != TaskDialogResult.Yes)
                        {
                            InfoCenterTip.Show("已取消：未确认采用的工作集");
                            MEPLogger.Instance.EndSession("Cancelled by user.");
                            return Result.Cancelled;
                        }
                    }
                }

                // 5. 设置为默认（活动）工作集
                using (Transaction trans = new Transaction(doc, "设置默认工作集"))
                {
                    trans.Start();
                    worksetTable.SetActiveWorksetId(targetWorksetId);
                    trans.Commit();
                }

                // 6. 反馈
                string resultMsg = $"已将【{targetWorkset.Name}】设为默认工作集";
                if (skipParamCount > 0) resultMsg += $"，跳过 {skipParamCount} 个无工作集参数的元素";
                InfoCenterTip.Show(resultMsg);
                MEPLogger.Instance.EndSession(resultMsg);

                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("CmdSetDefaultWorkset", ex);
                InfoCenterTip.Show("发生错误，请查看日志");
                MEPLogger.Instance.EndSession("Failed: " + ex.Message);
                return Result.Failed;
            }
        }
    }
}
