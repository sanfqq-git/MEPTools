using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using MEPTools.Shared;

namespace MEPTools.BoxLeader
{
    /// <summary>
    /// 方形引线设置入口：配置框厚 W、两端留白 EQ 与引线线样式。
    /// 只改配置文件，不产生任何 Revit 文档写操作。
    /// </summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class Cmd_BoxLeaderSettings : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIApplication uiApp = commandData == null ? null : commandData.Application;
            UIDocument uiDoc = uiApp == null ? null : uiApp.ActiveUIDocument;

            if (uiDoc == null || uiDoc.Document == null)
            {
                InfoCenterTip.Show("未找到活动文档，请先打开模型。");
                return Result.Cancelled;
            }

            try
            {
                if (BoxLeaderSettingsForm.Show(uiDoc.Document))
                    InfoCenterTip.Show("方形引线设置已保存！");

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                MEPLogger.Instance.LogException("BoxLeader.Cmd_BoxLeaderSettings", ex);
                InfoCenterTip.Show("打开方形引线设置失败：" + ex.Message);
                return Result.Failed;
            }
        }
    }
}