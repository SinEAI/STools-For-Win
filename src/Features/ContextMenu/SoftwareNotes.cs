using System;
using System.Collections.Generic;
using System.Linq;

namespace STools.Features.ContextMenu;

/// <summary>
/// 常见软件的右键菜单说明。最初移植自 RightClickManager（src/metadata.hpp），这里扩充了国内外主流软件和 Windows 自带的扩展。
/// 已知 CLSID 是 Windows 自带扩展的固定标识；其余都是按注册名、程序/DLL 路径、厂商、文件说明里的关键字推测，
/// 不代表数字签名验证。识别不到时，界面上仍会显示文件自带的厂商和说明，以及扩展实际显示的菜单文字。
/// </summary>
public static class SoftwareNotes
{
    /// <summary>Windows 自带的右键扩展（CLSID 固定）。</summary>
    private static readonly Dictionary<string, (string Software, string Purpose)> KnownClsids = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{09A47860-11B0-4DA5-AFA5-26D86198A780}"] = ("Windows 自带 · Microsoft Defender", "“使用 Microsoft Defender 扫描”。隐藏它不影响实时防护；系统更新可能重新注册。"),
        ["{F81E9010-6EA4-11CE-A7FF-00AA003CA9F6}"] = ("Windows 自带 · 共享", "“授予访问权限”（局域网文件夹共享）。"),
        ["{E2BF9676-5F8F-435C-97EB-11607A5BEDF7}"] = ("Windows 自带 · 共享", "“共享”（Windows 10 的分享面板）。"),
        ["{596AB062-B4D2-4215-9F74-E9109B0A8153}"] = ("Windows 自带 · 以前的版本", "“还原以前的版本”。"),
        ["{7BA4C740-9E81-11CF-99D3-00AA004AE837}"] = ("Windows 自带 · 发送到", "“发送到”子菜单。"),
        ["{3DAD6C5D-2167-4CAE-9914-F99E41C12CFA}"] = ("Windows 自带 · 库", "“包含到库中”。"),
        ["{09799AFB-AD67-11D1-ABCD-00C04FC30936}"] = ("Windows 自带 · 打开方式", "“打开方式”子菜单。"),
        ["{7AD84985-87B4-4A16-BE58-8B72A5B390F7}"] = ("Windows 自带 · 投放到设备", "“投放到设备”（播放到电视、音箱）。"),
        ["{470C0EBD-5D73-4D58-9CED-E91E22E23282}"] = ("Windows 自带 · 开始屏幕", "“固定到‘开始’屏幕”。"),
        ["{90AA3A4E-1CBA-4233-B8BB-535773D48449}"] = ("Windows 自带 · 任务栏", "“固定到任务栏”。"),
        ["{A2A9545D-A0C2-42B4-9708-A0B2BADD77C8}"] = ("Windows 自带 · 开始菜单", "“附到「开始」菜单”。"),
        ["{1D27F844-3A1F-4410-85AC-14651078412D}"] = ("Windows 自带 · 兼容性", "“兼容性疑难解答”。"),
        ["{23170F69-40C1-278A-1000-000100020000}"] = ("7-Zip", "压缩、解压及 7-Zip 子菜单；隐藏后这些操作会一起消失。"),
    };

    /// <summary>关键字规则：任意一个关键字出现在注册名、路径、厂商或文件说明里即命中（全部小写比较）。</summary>
    private static readonly (string[] Keys, string Software, string Purpose)[] Rules =
    {
        (new[] { "qqshell", "\\qq\\", "qq.exe", "qqnt", "qq闪传" }, "腾讯 QQ", "发送到 QQ、QQ 闪传等；一个扩展可能生成多条菜单。"),
        (new[] { "wechat", "weixin", "微信" }, "微信", "发送到微信等。"),
        (new[] { "qqpcmgr", "电脑管家", "qqpctray" }, "腾讯电脑管家", "杀毒、文件粉碎、解除占用等。"),
        (new[] { "tencent", "腾讯" }, "腾讯软件", "可能属于 QQ、微信、腾讯文档、电脑管家等，请结合路径确认。"),
        (new[] { "wps", "kingsoft", "金山办公", "ksolaunch" }, "WPS Office", "用 WPS 打开、转为 PDF、上传到 WPS 云文档等。"),
        (new[] { "duba", "金山毒霸" }, "金山毒霸", "杀毒、粉碎、解除占用等。"),
        (new[] { "baidunetdisk", "百度网盘", "yundetectservice" }, "百度网盘", "上传到百度网盘、同步等。"),
        (new[] { "baidu", "百度" }, "百度软件", "可能属于百度网盘、百度输入法等。"),
        (new[] { "aliyundrive", "alipan", "阿里云盘" }, "阿里云盘", "上传到阿里云盘等。"),
        (new[] { "dingtalk", "钉钉" }, "钉钉", "发送到钉钉等。"),
        (new[] { "alibaba", "阿里巴巴" }, "阿里巴巴软件", "可能属于阿里云盘、钉钉、夸克等。"),
        (new[] { "quark", "夸克" }, "夸克", "上传到夸克网盘、用夸克打开等。"),
        (new[] { "thunder", "xunlei", "迅雷" }, "迅雷", "使用迅雷下载、上传到迅雷云盘等。"),
        (new[] { "qihoo", "360safe", "360zip", "360se", "360杀毒", "360安全", "\\360\\" }, "360（安全卫士 / 压缩 / 浏览器）", "木马查杀、文件粉碎、360 压缩等。"),
        (new[] { "huorong", "火绒" }, "火绒安全", "使用火绒扫描、文件粉碎等。"),
        (new[] { "netease", "网易", "cloudmusic", "youdao", "有道" }, "网易（云音乐 / 有道）", "用网易软件打开、有道翻译等。"),
        (new[] { "nutstore", "坚果云" }, "坚果云", "同步、分享、历史版本等。"),
        (new[] { "feishu", "\\lark\\", "bytedance", "飞书", "字节跳动" }, "飞书 / 字节跳动", "发送到飞书等。"),
        (new[] { "sogou", "搜狗" }, "搜狗", "搜狗输入法或浏览器的入口。"),
        (new[] { "2345.com", "\\2345" }, "2345 软件", "2345 好压、看图王等。"),
        (new[] { "haozip", "好压" }, "好压", "压缩、解压。"),
        (new[] { "kuaizip", "快压" }, "快压", "压缩、解压。"),
        (new[] { "bandizip", "bandisoft", "bandiview" }, "Bandizip", "压缩、解压、预览压缩包。"),
        (new[] { "peazip" }, "PeaZip", "压缩、解压。"),
        (new[] { "7-zip", "7zip" }, "7-Zip", "压缩、解压及 7-Zip 子菜单。"),
        (new[] { "winrar", "rarext" }, "WinRAR", "压缩、解压及压缩包相关菜单。"),
        (new[] { "wondershare", "万兴" }, "万兴（PDF / 视频等）", "用万兴软件打开或转换。"),
        (new[] { "foxit", "福昕" }, "福昕 PDF", "转为 PDF、用福昕打开等。"),
        (new[] { "acrobat", "acroshell", "adobe" }, "Adobe", "转换为 Adobe PDF、用 Acrobat 合并文件等。"),
        (new[] { "pdfshell" }, "PDF 工具", "PDF 创建或转换；PDFShell 这个名字可能被不同厂商使用。"),
        (new[] { "onedrive", "filesyncshell", "filesyncex" }, "Microsoft OneDrive", "共享、查看在线版本、释放空间、始终保留在此设备上等。"),
        (new[] { "googledrive", "drivefs", "google drive" }, "Google 云端硬盘", "同步、共享等。"),
        (new[] { "dropbox" }, "Dropbox", "同步、共享等。"),
        (new[] { "icloud" }, "iCloud", "iCloud 云盘相关操作。"),
        (new[] { "skype" }, "Skype", "使用 Skype 共享。"),
        (new[] { "msedge", "microsoft edge" }, "Microsoft Edge", "用 Edge 打开、共享等。"),
        (new[] { "teams" }, "Microsoft Teams", "使用 Teams 共享。"),
        (new[] { "onenote" }, "OneNote", "发送到 OneNote。"),
        (new[] { "powertoys", "powerrename", "imageresizer", "filelocksmith", "powerpreview" }, "Microsoft PowerToys", "PowerRename 批量重命名、调整图片大小、解除文件占用等。"),
        (new[] { "windowsterminal", "wt.exe", "openterminalhere" }, "Windows Terminal", "“在终端中打开”。"),
        (new[] { "powershell" }, "Windows PowerShell", "“在此处打开 PowerShell 窗口”（通常按住 Shift 才显示）。"),
        (new[] { "cmd.exe", "cmdhere" }, "命令提示符", "“在此处打开命令窗口”。"),
        (new[] { "wsl.exe", "bash.exe", "wslhere" }, "WSL（Linux 子系统）", "“在此处打开 Linux shell”。"),
        (new[] { "3d edit", "paint3d", "mspaint" }, "画图 / 画图 3D", "“使用画图 3D 进行编辑”等。"),
        (new[] { "chatgpt", "openai" }, "ChatGPT / OpenAI", "在 ChatGPT 中打开文件或文件夹。"),
        (new[] { "cursor" }, "Cursor", "用 Cursor 编辑器打开。"),
        (new[] { "visual studio code", "vscode", "\\microsoft vs code\\", "code.exe" }, "Visual Studio Code", "通过 Code 打开文件或文件夹。"),
        (new[] { "devenv", "microsoft visual studio" }, "Visual Studio", "用 Visual Studio 打开。"),
        (new[] { "jetbrains", "intellij", "pycharm", "webstorm", "jetbrains rider", "clion", "goland" }, "JetBrains IDE", "将文件夹作为项目打开。"),
        (new[] { "sublime" }, "Sublime Text", "用 Sublime Text 打开。"),
        (new[] { "notepad++", "nppshell" }, "Notepad++", "用 Notepad++ 编辑。"),
        (new[] { "tortoisegit" }, "TortoiseGit", "Git 提交、拉取、日志等子菜单。"),
        (new[] { "tortoisesvn" }, "TortoiseSVN", "SVN 更新、提交等子菜单。"),
        (new[] { "git_gui", "git_shell", "git bash", "\\git\\", "git-bash" }, "Git for Windows", "Git Bash Here、Git GUI Here。"),
        (new[] { "idlelib", "edit with idle", "python" }, "Python", "Edit with IDLE 等。"),
        (new[] { "nvidia" }, "NVIDIA", "桌面右键的 NVIDIA 控制面板入口，隐藏后不影响驱动。"),
        (new[] { "\\amd\\", "amd radeon", "advanced micro devices", "radeon", "atiacm" }, "AMD Radeon 软件", "桌面右键的 AMD 设置入口，隐藏后不影响驱动。"),
        (new[] { "igfx", "intel(r) graphics", "intel graphics" }, "Intel 显卡", "桌面右键的显卡设置入口。"),
        (new[] { "huawei", "华为" }, "华为电脑管家", "华为分享、多屏协同等。"),
        (new[] { "xiaomi", "小米", "miui" }, "小米", "小米互传等。"),
        (new[] { "lenovo", "联想" }, "联想", "联想电脑管家等。"),
        (new[] { "everything", "voidtools" }, "Everything", "用 Everything 搜索。"),
        (new[] { "listary" }, "Listary", "文件搜索与收藏。"),
        (new[] { "potplayer", "daum" }, "PotPlayer", "添加到播放列表、用 PotPlayer 播放。"),
        (new[] { "vlc", "videolan" }, "VLC", "添加到播放列表、用 VLC 播放。"),
        (new[] { "foobar" }, "foobar2000", "用 foobar2000 播放。"),
        (new[] { "sharex" }, "ShareX", "用 ShareX 上传。"),
        (new[] { "iobit", "unlocker" }, "IObit Unlocker 等", "解除文件占用。"),
        (new[] { "ccleaner", "piriform" }, "CCleaner", "安全删除等。"),
        (new[] { "teracopy" }, "TeraCopy", "用 TeraCopy 复制。"),
        (new[] { "winmerge" }, "WinMerge", "比较文件。"),
        (new[] { "beyond compare", "scooter software" }, "Beyond Compare", "比较文件或文件夹。"),
        (new[] { "malwarebytes" }, "Malwarebytes", "使用 Malwarebytes 扫描。"),
        (new[] { "avast", "avg " }, "Avast / AVG", "扫描所选项目。"),
        (new[] { "\\eset\\", "eset, spol", "eset nod32" }, "ESET", "扫描所选项目。"),
        (new[] { "kaspersky" }, "卡巴斯基", "扫描所选项目。"),
        (new[] { "mcafee" }, "McAfee", "扫描、粉碎。"),
        (new[] { "norton", "symantec" }, "Norton", "扫描所选项目。"),
        (new[] { "bitdefender" }, "Bitdefender", "扫描所选项目。"),
        (new[] { "defender", "security client" }, "Microsoft Defender / 安全软件", "可能是右键扫描入口；不能仅凭名称确定。"),
    };

    public static (string Software, string Purpose, bool Inferred) Describe(string registeredName, string clsid, string dllPath, string company, string description)
    {
        if (KnownClsids.TryGetValue(clsid, out var known))
        {
            return (known.Software, known.Purpose, false);
        }

        var all = $"{registeredName} {dllPath} {company} {description}".ToLowerInvariant();
        foreach (var (keys, software, purpose) in Rules)
        {
            if (keys.Any(k => all.Contains(k, StringComparison.Ordinal)))
            {
                return (software, purpose, true);
            }
        }

        // 识别不到时，系统目录下的组件归为 Windows 自带，其余直接用文件自述的厂商名
        if (dllPath.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)
            && company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return ("Windows 自带", string.Empty, true);
        }

        return (company.Trim(), string.Empty, true);
    }
}
