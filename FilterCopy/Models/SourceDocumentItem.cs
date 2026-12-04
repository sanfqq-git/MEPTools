using Autodesk.Revit.DB;

namespace MEPTools.FilterCopy.Models
{
    /// <summary>
    /// 一个「视图样板的来源」：已打开的文档，或当前文档里的 RVT 链接文件。
    /// 链接未载入时 Doc 为 null —— 读不到样板，界面据此提示去「管理链接」载入。
    /// </summary>
    public class SourceDocumentItem
    {
        /// <summary>来源文档本体；链接未载入时为 null。</summary>
        public Document Doc { get; set; }

        /// <summary>下拉框显示文本（已带「（链接）」等后缀）。</summary>
        public string Display { get; set; }

        /// <summary>是否来自链接文件。</summary>
        public bool IsLink { get; set; }

        /// <summary>文件全路径，仅用于同一个文件「既打开又被链接」时去重，可能为空。</summary>
        public string FilePath { get; set; }

        /// <summary>能不能读样板。</summary>
        public bool IsAvailable
        {
            get { return Doc != null; }
        }

        public override string ToString()
        {
            return Display;
        }
    }
}