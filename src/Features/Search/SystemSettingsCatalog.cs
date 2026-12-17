using System;
using System.Collections.Generic;
using System.Linq;

namespace STools.Features.Search
{
    public static class SystemSettingsCatalog
    {
        private sealed class Entry
        {
            internal readonly string Name, Uri, Keywords;
            internal readonly PinyinEntry NamePinyin;
            internal readonly PinyinEntry KeywordsPinyin;

            internal Entry(string name, string uri, string keywords)
            {
                Name = name;
                Uri = "ms-settings:" + uri;
                Keywords = keywords;
                NamePinyin = AppNameMatcher.Analyze(name);
                KeywordsPinyin = AppNameMatcher.Analyze((keywords ?? String.Empty).Replace(' ', '|'));
            }
        }

        // Universal Win10 / Win11 ms-settings pages with bilingual & colloquial keywords + full-pinyin/initials support.
        private static readonly Entry[] Entries =
        {
            new Entry("蓝牙与其他设备", "bluetooth", "蓝牙 设备 bluetooth 配对 耳机 音箱"),
            new Entry("网络状态", "network-status", "网络 联网 internet 状态 网络连接"),
            new Entry("WLAN 无线网络", "network-wifi", "wifi 无线网 热点 wlan 无线局域网"),
            new Entry("以太网", "network-ethernet", "有线网 网线 ethernet 网卡 ip"),
            new Entry("代理服务器", "network-proxy", "代理 proxy 端口 pac 系统代理 翻墙"),
            new Entry("VPN 虚拟专用网络", "network-vpn", "vpn 虚拟专用网 内网 拨号"),
            new Entry("移动热点", "network-mobilehotspot", "热点 共享网络 wifi共享 hotspot"),
            new Entry("显示设置", "display", "显示 屏幕 分辨率 缩放 刷新率 多显示器 hdr display"),
            new Entry("夜间模式", "nightlight", "护眼 夜览 蓝光 色温 night light"),
            new Entry("声音设置", "sound", "声音 音量 扬声器 麦克风 声卡 输出 输入 sound"),
            new Entry("音量合成器", "apps-volume", "应用音量 单独音量 混音器 mixer"),
            new Entry("通知和操作", "notifications", "通知 提醒 专注助手 免打扰 弹窗"),
            new Entry("电源和睡眠", "powersleep", "电源 睡眠 待机 休眠 息屏 电池"),
            new Entry("电池与节能", "batterysaver", "电池 电量 续航 省电 模式 battery"),
            new Entry("存储设置", "storagesense", "存储 磁盘 空间 清理 C盘 瘦身 storage"),
            new Entry("多任务处理", "multitasking", "分屏 贴靠 虚拟桌面 Alt+Tab 窗口"),
            new Entry("应用和功能", "appsfeatures", "应用 软件 程序 卸载 安装 已安装应用 apps"),
            new Entry("默认应用", "defaultapps", "默认应用 浏览器 打开方式 文件关联 协议"),
            new Entry("可选功能", "optionalfeatures", "可选功能 openssh 组件 附加功能"),
            new Entry("启动应用", "startupapps", "启动 开机 自启 自启动 后台"),
            new Entry("鼠标设置", "mousetouchpad", "鼠标 指针 滚轮 速度 主键 mouse"),
            new Entry("触摸板设置", "devices-touchpad", "触控板 触摸板 手势 三指 四指 touchpad"),
            new Entry("输入与打字", "typing", "打字 拼写 自动更正 触摸键盘 输入"),
            new Entry("语言设置", "regionlanguage", "语言 输入法 中文 英文 区域 language ime"),
            new Entry("键盘设置", "easeofaccess-keyboard", "键盘 粘滞键 筛选键 快捷键 keyboard"),
            new Entry("剪贴板设置", "clipboard", "系统剪贴板 Win+V 云剪贴板 跨设备"),
            new Entry("个性化背景", "personalization-background", "背景 壁纸 桌面 个性化 图片"),
            new Entry("颜色与深浅色", "colors", "深色 浅色 暗黑模式 主题色 透明效果 dark"),
            new Entry("锁屏界面", "lockscreen", "锁屏 屏保 屏幕保护"),
            new Entry("字体设置", "fonts", "字体 安装字体 字库 font"),
            new Entry("任务栏设置", "taskbar", "任务栏 搜索栏 托盘 图标 合并"),
            new Entry("账户信息", "yourinfo", "账户 头像 微软账户 本地账户 user"),
            new Entry("登录选项", "signinoptions", "密码 PIN 指纹 人脸 Windows Hello 登录"),
            new Entry("日期和时间", "dateandtime", "日期 时间 时区 自动对时 时钟"),
            new Entry("开发者选项", "developers", "开发人员 开发者模式 powershell 远程桌面 sudo"),
            new Entry("Windows 安全中心", "windowsdefender", "安全 杀毒 防火墙 病毒 防护 defender"),
            new Entry("摄像头隐私", "privacy-webcam", "摄像头 相机 权限 视频 camera"),
            new Entry("麦克风隐私", "privacy-microphone", "麦克风 录音 权限 语音 mic"),
            new Entry("远程桌面", "remotedesktop", "远程桌面 rdp 远控 连接"),
            new Entry("恢复与重置", "recovery", "重置 恢复 高级启动 还原 系统修复"),
            new Entry("疑难解答", "troubleshoot", "排障 诊断 修复 问题 troubleshoot"),
            new Entry("Windows 更新", "windowsupdate", "更新 升级 补丁 检查更新 update"),
            new Entry("系统信息", "about", "关于 系统信息 版本 电脑 配置 规格 设备名称 重命名电脑 环境变量 高级系统设置"),
            new Entry("Windows 设置", "", "设置 系统设置 控制面板 settings")
        };

        public static bool IsSupportedUri(string uri) =>
            Entries.Any(e => String.Equals(e.Uri, uri, StringComparison.OrdinalIgnoreCase));

        public static List<SearchResult> Search(string query, int limit)
        {
            string value = SearchPolicy.NormalizeQuery(query);
            if (value.Length == 0 || SearchPolicy.HasExplicitAbsolutePath(value))
                return new List<SearchResult>();

            string[] terms = value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            return Entries
                .Where(e => MatchesEntry(e, terms))
                .Select(e => new SearchResult
                {
                    Id = SearchResult.CreateId(ResultKind.Setting, e.Uri),
                    Name = e.Name,
                    Path = e.Uri,
                    Kind = ResultKind.Setting
                })
                .OrderBy(e => SearchRanking.Rank(e, value, allowPinyin: true))
                .ThenBy(e => e.Name.Length)
                .Take(limit)
                .ToList();
        }

        private static bool MatchesEntry(Entry entry, string[] terms)
        {
            for (int i = 0; i < terms.Length; i++)
            {
                string t = terms[i];
                if (entry.Name.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    entry.Keywords.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                if (AppNameMatcher.MatchesToken(in entry.NamePinyin, t))
                    continue;
                if (AppNameMatcher.MatchesToken(in entry.KeywordsPinyin, t))
                    continue;
                return false;
            }
            return true;
        }
    }
}
