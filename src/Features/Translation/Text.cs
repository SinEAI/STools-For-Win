using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace STools.Features.Translation;

public static class Text
{
    public static bool IsCjk(char c)
    {
        return (c >= 0x2E80 && c <= 0x9FFF) || (c >= 0xAC00 && c <= 0xD7AF) || (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFF00 && c <= 0xFFEF);
    }
    public static bool NeedSpace(char a, char b) { return !IsCjk(a) && !IsCjk(b); }
    static readonly Regex hanRun = new Regex("[一-鿿]{2,}");
    public static bool HasHanRun(string s) { return hanRun.IsMatch(s); }
}

// 英文 OCR 结果清洗：全角/中文标点转半角；中文引擎认英文时的规律性错字纠正
