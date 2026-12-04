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

        /// <summary>模板版本标记：旧版内置模板（无标记）会在打开时自动升级。</summary>
        private const string TemplateMark = "<!-- MEPTools 族要求模板 v2 -->";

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

        /// <summary>
        /// 文件不存在时按内置模板生成；已存在但属于旧版内置模板（无版本标记）时自动升级。
        /// 返回空串表示成功，否则返回错误信息。
        /// </summary>
        public static string EnsureFile(string path)
        {
            try
            {
                string p = (path ?? "").Trim();
                if (p.Length == 0) p = GetPath();

                if (File.Exists(p))
                {
                    // 只升级自己生成的旧模板，用户自己改过、或不是模板内容的文件一律不动
                    try
                    {
                        string old = File.ReadAllText(p);
                        bool looksLikeOldTemplate = old.IndexOf("本文件由 MEPTools 自动生成", StringComparison.Ordinal) >= 0
                                                 || old.IndexOf("MEPTools 族要求模板", StringComparison.Ordinal) >= 0;
                        if (looksLikeOldTemplate && old.IndexOf(TemplateMark, StringComparison.Ordinal) < 0)
                            File.WriteAllText(p, BuildTemplate(), new UTF8Encoding(false));
                    }
                    catch { }

                    return "";
                }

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

        /// <summary>内置模板正文（中英双语，一份合并：族要求 / 方向对应 / 项目要求 / 排错）。</summary>
        public static string BuildTemplate()
        {
            var sb = new StringBuilder();

            // ---------------- 中文 ----------------
            sb.AppendLine(TemplateMark);
            sb.AppendLine("# 地孔 / 墙洞 族要求");
            sb.AppendLine();
            sb.AppendLine("> 插件只做两件事：把族放到位置、给三个尺寸参数赋值。洞能不能开出来、尺寸对不对，取决于族本身。");
            sb.AppendLine("> 下面 6 条过了就能用。本文件可自行修改；路径在【地孔设置】/【墙洞设置】的「族要求文档」。");
            sb.AppendLine();
            sb.AppendLine("English version is at the bottom of this file. / 英文版在本文件末尾。");
            sb.AppendLine();

            sb.AppendLine("## 1 族必须满足（6 条）");
            sb.AppendLine();
            sb.AppendLine("| # | 要求 | 不满足会怎样 |");
            sb.AppendLine("|---|------|--------------|");
            sb.AppendLine("| 1 | 基于标高的常规模型（可自由放置） | 报「不是基于标高的可自由放置族」 |");
            sb.AppendLine("| 2 | 宽 / 高 / 深 是三个**不同的实例参数**，类型=长度，不能只读 | 报「族缺少可写参数」 |");
            sb.AppendLine("| 3 | 洞体是**空心(Void)**实体，并且已剪切几何图形 | 尺寸对了，但模型上看不到洞 |");
            sb.AppendLine("| 4 | 几何围绕族原点，别留远处的参照平面或辅助实体 | 洞口偏移、尺寸被撑大 |");
            sb.AppendLine("| 5 | 族要能绕竖直轴旋转 | 洞口方向歪 |");
            sb.AppendLine("| 6 | 族类别不能为空 | 设置界面不让保存 |");
            sb.AppendLine();

            sb.AppendLine("## 2 三个参数对应哪个方向（最容易错）");
            sb.AppendLine();
            sb.AppendLine("- **地孔**：宽 = 平面 U、高 = 平面 V（都在水平面内，互相垂直）、深 = 板厚（竖直）");
            sb.AppendLine("- **墙洞**：宽 = 沿墙、高 = 竖直、深 = 墙厚");
            sb.AppendLine();
            sb.AppendLine("自查：项目里放一个该族实例，逐个改这三个参数，看几何是不是对应方向在变。");
            sb.AppendLine();

            sb.AppendLine("## 3 项目文件要满足（4 条）");
            sb.AppendLine();
            sb.AppendLine("1. 要穿的 MEP 在**链接模型**里，并且链接已加载");
            sb.AppendLine("2. 同一次开孔的 MEP 必须来自**同一个链接实例**");
            sb.AppendLine("3. 地孔只能选**水平楼板**（有实体几何）");
            sb.AppendLine("4. 项目里至少有一个标高；族已载入本项目");
            sb.AppendLine();

            sb.AppendLine("## 4 出问题先看这里");
            sb.AppendLine();
            sb.AppendLine("- 尺寸对、但没洞 → 第 1 节第 3 条");
            sb.AppendLine("- 参数改了尺寸不变 → 第 1 节第 2 条，或第 2 节方向绑错");
            sb.AppendLine("- 洞口偏大 / 偏移 → 第 1 节第 4 条");
            sb.AppendLine("- 换项目后失效 → 族没载入或参数名改了，进【设置】重新选一次");
            sb.AppendLine();

            // ---------------- English ----------------
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("# Family Requirements (Floor Hole / Wall Hole)");
            sb.AppendLine();
            sb.AppendLine("> The add-in only does two things: place the family, and set three size parameters.");
            sb.AppendLine("> Whether a real opening appears depends on the family itself. Pass the 6 rules below and it works.");
            sb.AppendLine();

            sb.AppendLine("## 1 Family must meet (6 rules)");
            sb.AppendLine();
            sb.AppendLine("| # | Requirement | If not met |");
            sb.AppendLine("|---|-------------|-----------|");
            sb.AppendLine("| 1 | Level-based generic model family (free placement) | Error: not a level-based free-placement family |");
            sb.AppendLine("| 2 | Width / Height / Depth are three **different instance parameters**, type = Length, not read-only | Error: family has no writable parameters |");
            sb.AppendLine("| 3 | The opening body is a **Void** solid and cuts geometry | Size looks right but no hole in the model |");
            sb.AppendLine("| 4 | Geometry is built around the family origin; no far-away reference planes or helper solids | Opening offset, oversize |");
            sb.AppendLine("| 5 | Family can rotate about the vertical axis | Opening faces the wrong way |");
            sb.AppendLine("| 6 | Family category is not empty | Settings window refuses to save |");
            sb.AppendLine();

            sb.AppendLine("## 2 Which direction each parameter drives (most common mistake)");
            sb.AppendLine();
            sb.AppendLine("- **Floor hole**: Width = plan U, Height = plan V (both horizontal, perpendicular), Depth = slab thickness (vertical)");
            sb.AppendLine("- **Wall hole**: Width = along wall, Height = vertical, Depth = wall thickness");
            sb.AppendLine();
            sb.AppendLine("Self check: place one instance in the project, change each parameter one at a time, and confirm the matching direction changes.");
            sb.AppendLine();

            sb.AppendLine("## 3 Project requirements (4 rules)");
            sb.AppendLine();
            sb.AppendLine("1. The MEP to penetrate must be in a **linked model**, and the link must be loaded");
            sb.AppendLine("2. All MEP of one run must come from the **same link instance**");
            sb.AppendLine("3. A floor hole needs a **horizontal floor** with solid geometry");
            sb.AppendLine("4. The project needs at least one Level, and the family must be loaded in the project");
            sb.AppendLine();

            sb.AppendLine("## 4 Troubleshooting");
            sb.AppendLine();
            sb.AppendLine("- Right size but no opening → rule 3 in section 1");
            sb.AppendLine("- Parameter changes do nothing → rule 2 in section 1, or wrong direction mapping in section 2");
            sb.AppendLine("- Opening too big / offset → rule 4 in section 1");
            sb.AppendLine("- Works in one project, not in another → family not loaded or parameter names changed; re-select them in Settings");

            return sb.ToString();
        }
    }
}