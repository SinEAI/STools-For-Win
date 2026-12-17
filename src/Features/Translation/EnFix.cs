using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace STools.Features.Translation;

public static class EnFix
{
    static readonly Dictionary<char, char> punct = new Dictionary<char, char>
    {
        {'。','.'}, {'、',','}, {'「','"'}, {'」','"'}, {'『','"'}, {'』','"'}, {'〔','('}, {'〕',')'}, {'【','['}, {'】',']'},
        {'《','"'}, {'》','"'}, {'•','.'}, {'·','.'}, {'℃','C'}, {'‘','\''}, {'’','\''}, {'“','"'}, {'”','"'}, {'〈','<'}, {'〉','>'}
    };
    static readonly Regex word = new Regex("[A-Za-z0-9']+");
    static readonly Regex lonelyHan = new Regex("(?<![一-鿿])[一-鿿](?![一-鿿])");
    static readonly Regex spaces = new Regex(" {2,}");

    public static string Clean(string s, bool english)
    {
        if (!english)
            s = Regex.Replace(s, "L」(?=[a-z])", "u").Replace("L」", "U").Replace("lJ", "U");
        s = s.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) { char m; sb.Append(punct.TryGetValue(c, out m) ? m : c); }
        s = sb.ToString();
        if (!english)
        {
            if (!Text.HasHanRun(s)) s = lonelyHan.Replace(s, ""); // 英文行里零星的汉字是误识别
            s = word.Replace(s, m => FixWord(m.Value));
        }
        return spaces.Replace(s, " ").Trim();
    }

    static string FixWord(string w)
    {
        if (!w.Any(char.IsLetter)) return w;
        var c = w.ToCharArray();
        // 字母中间只夹 0 的，0 是 o
        if (!w.Any(x => x >= '1' && x <= '9'))
            for (int i = 0; i < c.Length; i++)
                if (c[i] == '0') c[i] = (i > 0 && char.IsUpper(c[i - 1])) ? 'O' : 'o';
        for (int i = 1; i < c.Length; i++)
        {
            bool prevLower = char.IsLower(c[i - 1]);
            bool nextLower = i + 1 < c.Length && char.IsLower(c[i + 1]);
            if (c[i] == 'O' && prevLower) c[i] = 'o';                                   // tO -> to
            else if (c[i] == '1' && char.IsLetter(c[i - 1]) && i + 1 < c.Length && char.IsLetter(c[i + 1])) c[i] = 'l'; // Fa1se / On1ine
            else if (c[i] == 'I' && char.IsLetter(c[i - 1]) && nextLower) c[i] = 'l'; // CIick / UnabIe
            else if ("CSVWXZ".IndexOf(c[i]) >= 0 && prevLower && (nextLower || i + 1 == c.Length)) c[i] = char.ToLower(c[i]);
        }
        return new string(c);
    }
}

// ---------------- 分段 ----------------
