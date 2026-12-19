using System.Text;

namespace STools.Features.QrScan;

public enum QrPayloadKind
{
    Url = 0,
    Wifi = 1,
    Text = 2
}

public sealed record QrPayload(
    QrPayloadKind Kind,
    string RawText,
    string DisplayTitle,
    string PrimaryText,
    string? SecondaryText,
    string? OpenUrl,
    string CopyValue)
{
    public string KindLabel => Kind switch
    {
        QrPayloadKind.Url => "网页链接",
        QrPayloadKind.Wifi => "Wi-Fi 配置",
        _ => "文本内容"
    };

    public string PrimaryActionLabel => Kind switch
    {
        QrPayloadKind.Url => "打开链接",
        QrPayloadKind.Wifi => string.IsNullOrEmpty(SecondaryText) || CopyValue == DisplayTitle ? "复制名称" : "复制密码",
        _ => "复制内容"
    };
}

public static class QrPayloadParser
{
    public static QrPayload Parse(string rawText)
    {
        string raw = (rawText ?? "").Trim();
        if (TryParseSafeWebUrl(raw, out var uri))
        {
            return new QrPayload(
                QrPayloadKind.Url,
                raw,
                uri.Host,
                uri.AbsoluteUri,
                uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? "HTTPS" : "HTTP（未加密）",
                uri.AbsoluteUri,
                uri.AbsoluteUri);
        }

        if (TryParseWifi(raw, out string ssid, out string password, out string security))
        {
            bool hasPassword = !string.IsNullOrEmpty(password);
            string secLabel = string.IsNullOrEmpty(security) || security.Equals("nopass", StringComparison.OrdinalIgnoreCase)
                ? "开放网络"
                : security.ToUpperInvariant();
            return new QrPayload(
                QrPayloadKind.Wifi,
                raw,
                ssid,
                hasPassword ? $"密码：{password}" : "无需密码（开放网络）",
                secLabel,
                OpenUrl: null,
                CopyValue: hasPassword ? password : ssid);
        }

        string title = DetectNonWebTitle(raw);
        return new QrPayload(
            QrPayloadKind.Text,
            raw,
            title,
            raw,
            SecondaryText: null,
            OpenUrl: null,
            CopyValue: raw);
    }

    public static bool TryParseSafeWebUrl(string text, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsWhiteSpace))
            return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var parsed))
            return false;
        if (!parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(parsed.Host))
            return false;
        uri = parsed;
        return true;
    }

    private static bool TryParseWifi(string text, out string ssid, out string password, out string security)
    {
        ssid = "";
        password = "";
        security = "";
        if (!text.StartsWith("WIFI:", StringComparison.OrdinalIgnoreCase))
            return false;

        int i = 5;
        while (i < text.Length)
        {
            if (text[i] == ';') { i++; continue; }
            int colon = text.IndexOf(':', i);
            if (colon <= i) break;
            string key = text[i..colon].Trim().ToUpperInvariant();
            i = colon + 1;

            var sb = new StringBuilder();
            while (i < text.Length)
            {
                char ch = text[i++];
                if (ch == '\\' && i < text.Length)
                {
                    sb.Append(text[i++]);
                    continue;
                }
                if (ch == ';') break;
                sb.Append(ch);
            }

            string value = sb.ToString();
            switch (key)
            {
                case "S": ssid = value; break;
                case "P": password = value; break;
                case "T": security = value; break;
            }
        }

        return !string.IsNullOrWhiteSpace(ssid);
    }

    private static string DetectNonWebTitle(string text)
    {
        if (text.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase)) return "两步验证密钥（仅展示，不自动导入）";
        if (text.StartsWith("weixin://", StringComparison.OrdinalIgnoreCase)) return "微信链接（仅展示，可复制）";
        if (text.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return "电子邮件地址";
        if (text.StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase)) return "联系人名片（vCard）";
        return "解码内容";
    }
}
