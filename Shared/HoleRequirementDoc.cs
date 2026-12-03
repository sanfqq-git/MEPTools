// ============================================================
// 文件  ：HoleRequirementDoc.cs
// 位置  ：Shared 文件夹
// 功能  ：地孔 / 墙洞 族要求文档（一份合并）—— 路径存 MEPTools.config，正文内置生成
// 说明  ：路径键 HoleRequirement.DocPath，留空时用插件目录下的 族要求.md
// ============================================================
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MEPTools.Shared
{
    public static class HoleRequirementDoc
    {
        /// <summary>路径配置键：写在 MEPTools.config，地孔与墙洞共用同一份文档。</summary>
        public const string ConfigKey = "HoleRequirement.DocPath";

        /// <summary>未配置路径时的默认文件名（放在插件目录下）。</summary>
        public const string DefaultFileName = "族要求.md";

        /// <summary>取文档路径：配置为空时回落到插件目录下的默认文件。</summary>
        public static string GetPath()
        {
            string p = null;
            try { p = MEPConfig.GetString(ConfigKey, null); } catch { }

            if (!string.IsNullOrWhiteSpace(p)) return p.Trim();

            try
            {
                string dir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                if (!string.IsNullOrEmpty(dir)) return Path.Combine(dir, DefaultFileName);
            }
            catch { }

            return DefaultFileName;
        }

        /// <summary>保存路径到 MEPTools.config（相对路径会转成绝对路径；空串表示恢复默认）。</summary>
        public static void SavePath(string path)
        {
            try
            {
                string p = (path ?? "").Trim();
                if (p.Length > 0)
                {
                    try { p = Path.GetFullPath(p); } catch { }
                }

                MEPConfig.SetValue(ConfigKey, p);
                MEPConfig.Save();
            }
            catch { }
        }

        /// <summary>文件不存在时按内置模板生成；返回空串表示成功，否则返回错误信息。</summary>
        public static string EnsureFile(string path)
        {
            try
            {
                string p = (path ?? "").Trim();
                if (p.Length == 0) p = GetPath();

                if (File.Exists(p)) return "";

                string dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                File.WriteAllText(p, BuildTemplate(), new UTF8Encoding(false));
                return "";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        /// <summary>打开文档（不存在则先生成模板）。返回给界面提示的一句话。</summary>
        public static string Open(string path)
        {
            string p = (path ?? "").Trim();
            if (p.Length == 0) p = GetPath();

            string err = EnsureFile(p);
            if (err.Length > 0) return "生成族要求文档失败：" + err;

            try
            {
                Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
                return "已打开族要求文档：\n" + p;
            }
            catch (Exception ex)
            {
                return "打开失败（文件已生成）：" + p + "\n" + ex.Message;
            }
        }

        /// <summary>内置模板正文（一份合并：通用要求 / 地孔 / 墙洞 / 文档要求 / 常见问题）。</summary>
        public static string BuildTemplate()
        {
            var sb = new StringBuilder();

            sb.AppendLine("# 地孔 / 墙洞 族要求（MEPTools）");
            sb.AppendLine();
            sb.AppendLine("> 本文件由 MEPTools 自动生成，可自行修改。");
            sb.AppendLine("> 插件只负责「摆放族 + 写参数」，族的几何与剪切由族本身负责，因此族的形态必须满足下面的要求。");
            sb.AppendLine("> 文档位置可在【地孔设置】/【墙洞设置】的「族要求文档」里指定。");
            sb.AppendLine();

            sb.AppendLine("## 1 通用要求（两类洞都适用）");
            sb.AppendLine();
            sb.AppendLine("| # | 要求 | 不满足时的现象 | 族里怎么自查 |");
            sb.AppendLine("|---|------|----------------|--------------|");
            sb.AppendLine("| 1 | 必须是 **基于标高的可自由放置族** | 报「不是基于标高的可自由放置族」，事务回滚 | 新建族时选「基于标高的公制常规模型」类样板 |");
            sb.AppendLine("| 2 | 三个尺寸参数必须是 **实例参数**、**长度(Length)型**、**可写（非只读）** | 报「族缺少可写参数」，事务回滚 | 族类型 → 参数表，看该参数的「类型」列不是「类型参数」 |");
            sb.AppendLine("| 3 | 族的开洞实体必须是 **VOID（空心）** 实体，并已剪切几何图形 | 尺寸对但模型上没有洞，只多出一个实体 | 选中实体看属性「实心/空心」；实体需勾选「剪切几何图形」 |");
            sb.AppendLine("| 4 | 族几何应围绕自身原点成形，不要有远离主体的参照平面或辅助实体 | 洞口位置偏移、尺寸被撑大 | 打开族三维视图，删掉孤立参照平面/隐藏实体 |");
            sb.AppendLine("| 5 | 族要能绕 Z 轴旋转（用于洞口对齐 MEP 走向 / 墙体方向） | 洞口方向不对 | 族不要加锁定约束 |");
            sb.AppendLine("| 6 | 族必须有类别（FamilyCategory 不为空） | 设置界面禁止保存 | 族属性 → 族类别 |");
            sb.AppendLine();

            sb.AppendLine("## 2 地孔族要求");
            sb.AppendLine();
            sb.AppendLine("- 宽度参数 = **平面 U 方向**（水平面内，与所穿 MEP 走向相关）");
            sb.AppendLine("- 高度参数 = **平面 V 方向**（水平面内，与 U 垂直）");
            sb.AppendLine("- 深度参数 = **竖直方向（板厚）**");
            sb.AppendLine("- 板厚方向对齐方式由配置 `FloorHole.VerticalAlign` 控制：`middle`（默认，竖直居中）/ `bottom`（贴板底）/ `top`（贴板顶）");
            sb.AppendLine("- 桥架附加高只作用于**平面**（桥架高度方向两侧各外扩一半），竖直深度恒等于板厚，不受附加高影响");
            sb.AppendLine();
            sb.AppendLine("自查方法：在项目里放一个该族实例，分别改这三个参数，确认「平面长」「平面宽」「竖直厚度」分别跟着变。");
            sb.AppendLine();

            sb.AppendLine("## 3 墙洞族要求");
            sb.AppendLine();
            sb.AppendLine("- 宽度参数 = **沿墙方向**");
            sb.AppendLine("- 高度参数 = **竖直方向**");
            sb.AppendLine("- 深度参数 = **墙厚方向**");
            sb.AppendLine("- 洞口由插件放在墙中心面上，族不要依赖「基于墙」的宿主，仍须是**基于标高的自由放置族**");
            sb.AppendLine();
            sb.AppendLine("自查方法：放一个实例，改三个参数，确认沿墙长度、竖直高度、墙厚分别跟着变。");
            sb.AppendLine();

            sb.AppendLine("## 4 对项目文档的要求");
            sb.AppendLine();
            sb.AppendLine("| # | 要求 | 说明 |");
            sb.AppendLine("|---|------|------|");
            sb.AppendLine("| 1 | MEP 必须来自 **链接模型**，本图元素选不中 | 选择过滤器只放行链接元素 |");
            sb.AppendLine("| 2 | 所有 MEP 必须来自 **同一个链接实例** | 跨链接会报「所有管线必须来自同一个链接」 |");
            sb.AppendLine("| 3 | 链接必须 **已加载** | 未载入的链接无法解析 |");
            sb.AppendLine("| 4 | 地孔必须选 **水平楼板**，且有实体几何 | 斜板、坡道会算错 |");
            sb.AppendLine("| 5 | 墙洞必须选 **链接里的墙** | 本图墙不在过滤器范围内 |");
            sb.AppendLine("| 6 | 项目里 **必须有标高**，且族已载入当前项目 | 缺标高直接报错；族未载入时设置界面不允许保存 |");
            sb.AppendLine();

            sb.AppendLine("## 5 常见问题");
            sb.AppendLine();
            sb.AppendLine("- 尺寸对、但模型上没有洞 → 族实体不是 VOID（见 1-3）");
            sb.AppendLine("- 参数写了尺寸不变 → 参数没驱动几何，或宽/高/深绑错方向（见第 2、3 节）");
            sb.AppendLine("- 换项目后配置用不了 → 族没载入，或参数名改了，进【设置】重新选一次");
            sb.AppendLine("- 洞口偏大/偏移 → 族里有远离主体的参照平面或实体（见 1-4）");

            return sb.ToString();
        }
    }
}