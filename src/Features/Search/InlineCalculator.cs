using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace STools.Features.Search
{
    public sealed class CalculatorResult
    {
        public string Expression { get; init; } = "";
        public string DisplayValue { get; init; } = "";
        public string CopyValue { get; init; } = "";
        public string Subtitle { get; init; } = "";
    }

    /// <summary>
    /// 零依赖高精度内联计算器：兼容千分位粘贴、中文全角运算符、财务百分比（+13% / *85%）、幂运算、十六进制/二进制与中文万亿辅助读数。
    /// </summary>
    public static class InlineCalculator
    {
        private enum OutputBase { Decimal, Hex, Binary }

        private static readonly Regex UnspacedIsoDate = new Regex(
            @"^\d{4}-(0?[1-9]|1[0-2])-(0?[1-9]|[12]\d|3[01])$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex ThousandComma = new Regex(
            @"(?<![\d.])(\d{1,3}(?:,\d{3})+)(?:\.(\d+))?(?![\d])",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex BaseSuffix = new Regex(
            @"\s+(?:to|in|as)\s+(hex|hexadecimal|bin|binary|dec|decimal)\s*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool TryEvaluate(string rawQuery, out CalculatorResult result)
        {
            result = null;
            if (String.IsNullOrWhiteSpace(rawQuery)) return false;
            string s = rawQuery.Trim();
            if (s.Length is 0 or > 256) return false;

            // Never hijack file paths, URLs, or Windows URI schemes
            if (SearchPolicy.HasExplicitAbsolutePath(s) ||
                s.StartsWith("\\", StringComparison.Ordinal) ||
                s.StartsWith("/", StringComparison.Ordinal) ||
                s.StartsWith("./", StringComparison.Ordinal) ||
                s.StartsWith("../", StringComparison.Ordinal) ||
                s.StartsWith("~/", StringComparison.Ordinal) ||
                s.StartsWith("~\\", StringComparison.Ordinal) ||
                s.IndexOf("://", StringComparison.Ordinal) >= 0 ||
                s.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool explicitEquals = false;
            if (s[0] == '=' || s[0] == '＝')
            {
                explicitEquals = true;
                s = s.Substring(1).Trim();
            }
            if (s.EndsWith("=?") || s.EndsWith("＝？") || s.EndsWith("=？") || s.EndsWith("＝?"))
            {
                explicitEquals = true;
                s = s.Substring(0, s.Length - 2).Trim();
            }
            else if (s.EndsWith("=") || s.EndsWith("＝"))
            {
                explicitEquals = true;
                s = s.Substring(0, s.Length - 1).Trim();
            }

            if (s.Length == 0) return false;

            // Avoid treating bare ISO dates like "2026-11-27" as subtraction unless explicitly prefixed with '='
            if (!explicitEquals && UnspacedIsoDate.IsMatch(s))
                return false;

            OutputBase targetBase = OutputBase.Decimal;
            bool explicitBaseConversion = false;
            Match suffixMatch = BaseSuffix.Match(s);
            if (suffixMatch.Success)
            {
                explicitBaseConversion = true;
                string b = suffixMatch.Groups[1].Value.ToLowerInvariant();
                targetBase = b.StartsWith("hex") ? OutputBase.Hex : b.StartsWith("bin") ? OutputBase.Binary : OutputBase.Decimal;
                s = s.Substring(0, suffixMatch.Index).Trim();
            }

            string normalized = NormalizeInput(s);
            if (normalized.Length == 0) return false;

            var parser = new Parser(normalized);
            if (!parser.TryParse(out Value val))
                return false;

            // Do not hijack plain single numbers like "2026" or "100" when user is searching for files,
            // UNLESS they typed '=', hex/bin literal ("0xFF", "0b1010"), or base conversion ("255 to hex").
            if (!explicitEquals && !explicitBaseConversion && !parser.HasOperation && !parser.HasNonDecimalLiteral)
                return false;

            if (!val.IsFinite)
                return false;

            if (parser.HasBitwiseOrNonDecimal && targetBase == OutputBase.Decimal && !explicitBaseConversion && parser.IsPureNonDecimalLiteral)
            {
                // e.g. typing "0xFF" -> show decimal 255 as primary!
                targetBase = OutputBase.Decimal;
            }

            result = FormatOutput(normalized, val, targetBase, parser.HasBitwiseOrNonDecimal || explicitBaseConversion);
            return result != null;
        }

        private static string NormalizeInput(string input)
        {
            var sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c >= '０' && c <= '９') sb.Append((char)('0' + (c - '０')));
                else if (c == '（') sb.Append('(');
                else if (c == '）') sb.Append(')');
                else if (c == '＋') sb.Append('+');
                else if (c == '－' || c == '—' || c == '–' || c == '−') sb.Append('-');
                else if (c == '×' || c == '✕' || c == '✖') sb.Append('*');
                else if (c == '÷') sb.Append('/');
                else if (c == '％') sb.Append('%');
                else if (c == '，') sb.Append(',');
                else if (c == '。') sb.Append('.');
                else if (c == '＾') sb.Append('^');
                else if (c == '￥' || c == '¥' || c == '$') continue;
                else if (c == '_') continue;
                else sb.Append(c);
            }

            string step = sb.ToString().Trim();
            // Strip thousand-separator commas inside numbers while keeping function argument commas (e.g. pow(2, 10) vs 12,450.80 + 3,200)
            step = ThousandComma.Replace(step, m =>
            {
                string digits = m.Groups[1].Value.Replace(",", "");
                return m.Groups[2].Success ? digits + "." + m.Groups[2].Value : digits;
            });
            return step;
        }

        private static CalculatorResult FormatOutput(string normalizedExpr, Value val, OutputBase outputBase, bool includeBaseBreakdown)
        {
            decimal? dec = val.AsDecimalIfExact();
            double dbl = val.AsDouble();

            if (outputBase == OutputBase.Hex || outputBase == OutputBase.Binary)
            {
                if (!val.TryAsInt64(out long intVal)) return null;
                string formatted = outputBase == OutputBase.Hex
                    ? "0x" + intVal.ToString("X", CultureInfo.InvariantCulture)
                    : "0b" + Convert.ToString(intVal, 2);
                return new CalculatorResult
                {
                    Expression = normalizedExpr,
                    DisplayValue = formatted,
                    CopyValue = formatted,
                    Subtitle = $"DEC {intVal.ToString("N0", CultureInfo.InvariantCulture)}  ·  HEX 0x{intVal:X}  ·  Enter 复制 / Tab 追算"
                };
            }

            string cleanCopy;
            string grouped;
            string chineseMagnitude = null;

            if (dec.HasValue)
            {
                decimal d = NormalizeDecimalScale(dec.Value);
                cleanCopy = d.ToString(CultureInfo.InvariantCulture);
                grouped = FormatGroupedDecimal(d);
                chineseMagnitude = FormatChineseMagnitude((double)d);
            }
            else
            {
                if (Math.Abs(dbl) < 1e-12) dbl = 0;
                // G12 keeps 12 significant digits, so exact integer powers such as 2^40
                // and 2^63 were copied back as rounded values (1099511627780, 9.22337203685E+18).
                if (TryFormatExactInteger(dbl, out decimal exact))
                {
                    cleanCopy = exact.ToString(CultureInfo.InvariantCulture);
                    grouped = FormatGroupedDecimal(exact);
                }
                else
                {
                    cleanCopy = dbl.ToString("G12", CultureInfo.InvariantCulture);
                    if (Decimal.TryParse(cleanCopy, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal parsedDec))
                    {
                        parsedDec = NormalizeDecimalScale(parsedDec);
                        cleanCopy = parsedDec.ToString(CultureInfo.InvariantCulture);
                        grouped = FormatGroupedDecimal(parsedDec);
                    }
                    else
                    {
                        grouped = cleanCopy;
                    }
                }
                chineseMagnitude = FormatChineseMagnitude(dbl);
            }

            var subParts = new List<string>(4);
            if (grouped != cleanCopy)
                subParts.Add(grouped);
            if (!String.IsNullOrEmpty(chineseMagnitude))
                subParts.Add("约 " + chineseMagnitude);
            if (includeBaseBreakdown && val.TryAsInt64(out long bitInt) && bitInt >= 0)
            {
                subParts.Add($"0x{bitInt:X}");
                if (bitInt <= 65535)
                    subParts.Add("0b" + Convert.ToString(bitInt, 2));
            }
            subParts.Add("Enter 复制 · Tab 继续算");

            return new CalculatorResult
            {
                Expression = normalizedExpr,
                DisplayValue = cleanCopy,
                CopyValue = cleanCopy,
                Subtitle = String.Join("  ·  ", subParts)
            };
        }

        private static bool TryFormatExactInteger(double value, out decimal exact)
        {
            exact = 0m;
            if (!Double.IsFinite(value) || value != Math.Truncate(value)) return false;
            double abs = Math.Abs(value);
            if (abs > (double)Decimal.MaxValue) return false;
            try
            {
                exact = (decimal)value;
                return true;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static decimal NormalizeDecimalScale(decimal value)
        {
            // Strip trailing fractional zeros (e.g. 226.00 -> 226, 12.50 -> 12.5)
            return value / 1.000000000000000000000000000000000m;
        }

        private static string FormatGroupedDecimal(decimal d)
        {
            string raw = d.ToString(CultureInfo.InvariantCulture);
            int dot = raw.IndexOf('.');
            string intPart = dot >= 0 ? raw.Substring(0, dot) : raw;
            string fracPart = dot >= 0 ? raw.Substring(dot) : "";
            if (Int64.TryParse(intPart, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n))
                return n.ToString("N0", CultureInfo.InvariantCulture) + fracPart;
            return raw;
        }

        private static string FormatChineseMagnitude(double value)
        {
            double abs = Math.Abs(value);
            string sign = value < 0 ? "-" : "";
            if (abs >= 1_0000_0000d && abs < 1e16)
                return sign + (abs / 1_0000_0000d).ToString("0.####", CultureInfo.InvariantCulture) + " 亿";
            if (abs >= 1_0000d && abs < 1_0000_0000d)
                return sign + (abs / 1_0000d).ToString("0.####", CultureInfo.InvariantCulture) + " 万";
            return null;
        }

        private readonly struct Value
        {
            private readonly decimal? _dec;
            private readonly double _dbl;
            public readonly bool IsPercent;

            private Value(decimal? dec, double dbl, bool isPercent = false)
            {
                _dec = dec;
                _dbl = dbl;
                IsPercent = isPercent;
            }

            public static Value FromDecimal(decimal d, bool isPercent = false) => new Value(d, (double)d, isPercent);
            public static Value FromDouble(double d, bool isPercent = false) => new Value(null, d, isPercent);

            public bool IsFinite => !Double.IsNaN(_dbl) && !Double.IsInfinity(_dbl);
            public decimal? AsDecimalIfExact() => _dec;
            public double AsDouble() => _dec.HasValue ? (double)_dec.Value : _dbl;

            public Value WithPercent()
            {
                if (_dec.HasValue) return FromDecimal(_dec.Value / 100m, isPercent: true);
                return FromDouble(_dbl / 100d, isPercent: true);
            }

            public Value StripPercentFlag() => new Value(_dec, _dbl, false);

            public bool TryAsInt64(out long result)
            {
                if (_dec.HasValue)
                {
                    decimal truncated = Decimal.Truncate(_dec.Value);
                    if (truncated == _dec.Value && truncated >= Int64.MinValue && truncated <= Int64.MaxValue)
                    {
                        result = (long)truncated;
                        return true;
                    }
                }
                else if (IsFinite && Math.Truncate(_dbl) == _dbl && _dbl >= Int64.MinValue && _dbl <= Int64.MaxValue)
                {
                    result = (long)_dbl;
                    return true;
                }
                result = 0;
                return false;
            }

            public static bool TryAdd(Value a, Value b, bool subtract, out Value res)
            {
                // Financial percentage ergonomics: 200 + 13% => 200 * (1 + 0.13) = 226; 200 - 15% => 170
                if (b.IsPercent && !a.IsPercent)
                {
                    if (a._dec.HasValue && b._dec.HasValue)
                    {
                        try
                        {
                            decimal factor = subtract ? (1m - b._dec.Value) : (1m + b._dec.Value);
                            res = FromDecimal(a._dec.Value * factor);
                            return true;
                        }
                        catch (OverflowException) { }
                    }
                    double df = subtract ? (1d - b.AsDouble()) : (1d + b.AsDouble());
                    res = FromDouble(a.AsDouble() * df);
                    return res.IsFinite;
                }

                if (a._dec.HasValue && b._dec.HasValue)
                {
                    try
                    {
                        res = FromDecimal(subtract ? a._dec.Value - b._dec.Value : a._dec.Value + b._dec.Value);
                        return true;
                    }
                    catch (OverflowException) { }
                }
                res = FromDouble(subtract ? a.AsDouble() - b.AsDouble() : a.AsDouble() + b.AsDouble());
                return res.IsFinite;
            }

            public static bool TryMul(Value a, Value b, out Value res)
            {
                if (a._dec.HasValue && b._dec.HasValue)
                {
                    try
                    {
                        res = FromDecimal(a._dec.Value * b._dec.Value);
                        return true;
                    }
                    catch (OverflowException) { }
                }
                res = FromDouble(a.AsDouble() * b.AsDouble());
                return res.IsFinite;
            }

            public static bool TryDiv(Value a, Value b, out Value res)
            {
                if (b._dec.HasValue && b._dec.Value == 0m || Math.Abs(b.AsDouble()) == 0d)
                {
                    res = default;
                    return false;
                }
                if (a._dec.HasValue && b._dec.HasValue)
                {
                    try
                    {
                        res = FromDecimal(a._dec.Value / b._dec.Value);
                        return true;
                    }
                    catch (OverflowException) { }
                }
                res = FromDouble(a.AsDouble() / b.AsDouble());
                return res.IsFinite;
            }

            public static bool TryMod(Value a, Value b, out Value res)
            {
                if (b._dec.HasValue && b._dec.Value == 0m || Math.Abs(b.AsDouble()) == 0d)
                {
                    res = default;
                    return false;
                }
                if (a._dec.HasValue && b._dec.HasValue)
                {
                    try
                    {
                        res = FromDecimal(a._dec.Value % b._dec.Value);
                        return true;
                    }
                    catch (OverflowException) { }
                }
                res = FromDouble(a.AsDouble() % b.AsDouble());
                return res.IsFinite;
            }

            public static bool TryPow(Value a, Value b, out Value res)
            {
                // Math.Pow(2, 63) is not exact (exp/log), so integer powers stay in decimal
                // until the result no longer fits. 2^63 must copy as 9223372036854775808.
                if (a._dec.HasValue && b.TryAsInt64(out long exp) && exp >= 0 && exp <= 4096)
                {
                    try
                    {
                        res = FromDecimal(DecimalPow(a._dec.Value, exp));
                        return true;
                    }
                    catch (OverflowException) { }
                }
                res = FromDouble(Math.Pow(a.AsDouble(), b.AsDouble()));
                return res.IsFinite;
            }

            private static decimal DecimalPow(decimal baseVal, long exp)
            {
                decimal result = 1m;
                decimal factor = baseVal;
                long e = exp;
                while (e > 0)
                {
                    if ((e & 1) == 1) result *= factor;
                    e >>= 1;
                    if (e > 0) factor *= factor;
                }
                return result;
            }
        }

        private sealed class Parser
        {
            private readonly string _s;
            private int _pos;
            private int _literalCount;
            public bool HasOperation { get; private set; }
            public bool HasNonDecimalLiteral { get; private set; }
            public bool HasBitwiseOrNonDecimal { get; private set; }
            public bool IsPureNonDecimalLiteral => !HasOperation && HasNonDecimalLiteral && _literalCount == 1;

            public Parser(string s) { _s = s; }

            public bool TryParse(out Value value)
            {
                value = default;
                if (!ParseBitwiseOr(out value)) return false;
                SkipSpaces();
                return _pos == _s.Length;
            }

            private void SkipSpaces()
            {
                while (_pos < _s.Length && Char.IsWhiteSpace(_s[_pos])) _pos++;
            }

            private bool ParseBitwiseOr(out Value left)
            {
                if (!ParseBitwiseAnd(out left)) return false;
                for (;;)
                {
                    SkipSpaces();
                    if (_pos < _s.Length && _s[_pos] == '|' && (_pos + 1 >= _s.Length || _s[_pos + 1] != '|'))
                    {
                        _pos++;
                        HasOperation = HasBitwiseOrNonDecimal = true;
                        if (!ParseBitwiseAnd(out Value right) || !left.TryAsInt64(out long a) || !right.TryAsInt64(out long b))
                            return false;
                        left = Value.FromDecimal(a | b);
                    }
                    else break;
                }
                return true;
            }

            private bool ParseBitwiseAnd(out Value left)
            {
                if (!ParseShift(out left)) return false;
                for (;;)
                {
                    SkipSpaces();
                    if (_pos < _s.Length && _s[_pos] == '&' && (_pos + 1 >= _s.Length || _s[_pos + 1] != '&'))
                    {
                        _pos++;
                        HasOperation = HasBitwiseOrNonDecimal = true;
                        if (!ParseShift(out Value right) || !left.TryAsInt64(out long a) || !right.TryAsInt64(out long b))
                            return false;
                        left = Value.FromDecimal(a & b);
                    }
                    else break;
                }
                return true;
            }

            private bool ParseShift(out Value left)
            {
                if (!ParseAddSub(out left)) return false;
                for (;;)
                {
                    SkipSpaces();
                    if (_pos + 1 < _s.Length && _s[_pos] == '<' && _s[_pos + 1] == '<')
                    {
                        _pos += 2;
                        HasOperation = HasBitwiseOrNonDecimal = true;
                        if (!ParseAddSub(out Value right) || !left.TryAsInt64(out long a) || !right.TryAsInt64(out long b) || b < 0 || b > 62)
                            return false;
                        left = Value.FromDecimal(a << (int)b);
                    }
                    else if (_pos + 1 < _s.Length && _s[_pos] == '>' && _s[_pos + 1] == '>')
                    {
                        _pos += 2;
                        HasOperation = HasBitwiseOrNonDecimal = true;
                        if (!ParseAddSub(out Value right) || !left.TryAsInt64(out long a) || !right.TryAsInt64(out long b) || b < 0 || b > 62)
                            return false;
                        left = Value.FromDecimal(a >> (int)b);
                    }
                    else break;
                }
                return true;
            }

            private bool ParseAddSub(out Value left)
            {
                if (!ParseMulDiv(out left)) return false;
                for (;;)
                {
                    SkipSpaces();
                    if (_pos >= _s.Length) break;
                    char op = _s[_pos];
                    if (op != '+' && op != '-') break;
                    _pos++;
                    HasOperation = true;
                    if (!ParseMulDiv(out Value right)) return false;
                    if (!Value.TryAdd(left, right, subtract: op == '-', out left)) return false;
                }
                return true;
            }

            private bool ParseMulDiv(out Value left)
            {
                if (!ParsePower(out left)) return false;
                for (;;)
                {
                    SkipSpaces();
                    if (_pos >= _s.Length) break;
                    char op = _s[_pos];
                    if (op == '*')
                    {
                        _pos++;
                        HasOperation = true;
                        if (!ParsePower(out Value right) || !Value.TryMul(left.StripPercentFlag(), right.StripPercentFlag(), out left))
                            return false;
                    }
                    else if (op == '/')
                    {
                        _pos++;
                        HasOperation = true;
                        if (!ParsePower(out Value right) || !Value.TryDiv(left.StripPercentFlag(), right.StripPercentFlag(), out left))
                            return false;
                    }
                    else if (String.Compare(_s, _pos, "mod", 0, 3, StringComparison.OrdinalIgnoreCase) == 0 &&
                             (_pos + 3 == _s.Length || !Char.IsLetterOrDigit(_s[_pos + 3])))
                    {
                        _pos += 3;
                        HasOperation = true;
                        if (!ParsePower(out Value right) || !Value.TryMod(left.StripPercentFlag(), right.StripPercentFlag(), out left))
                            return false;
                    }
                    else break;
                }
                return true;
            }

            private bool ParsePower(out Value left)
            {
                if (!ParseUnary(out left)) return false;
                SkipSpaces();
                if (_pos < _s.Length && _s[_pos] == '^')
                {
                    _pos++;
                    HasOperation = true;
                    if (!ParsePower(out Value right) || !Value.TryPow(left.StripPercentFlag(), right.StripPercentFlag(), out left))
                        return false;
                }
                else if (_pos + 1 < _s.Length && _s[_pos] == '*' && _s[_pos + 1] == '*')
                {
                    _pos += 2;
                    HasOperation = true;
                    if (!ParsePower(out Value right) || !Value.TryPow(left.StripPercentFlag(), right.StripPercentFlag(), out left))
                        return false;
                }
                return true;
            }

            private bool ParseUnary(out Value val)
            {
                SkipSpaces();
                val = default;
                if (_pos >= _s.Length) return false;
                if (_s[_pos] == '+')
                {
                    _pos++;
                    return ParseUnary(out val);
                }
                if (_s[_pos] == '-')
                {
                    int before = _pos;
                    _pos++;
                    if (!ParseUnary(out Value inner)) return false;
                    if (before > 0) HasOperation = true;
                    decimal? d = inner.AsDecimalIfExact();
                    val = d.HasValue ? Value.FromDecimal(-d.Value, inner.IsPercent) : Value.FromDouble(-inner.AsDouble(), inner.IsPercent);
                    return true;
                }
                return ParsePostfix(out val);
            }

            private bool ParsePostfix(out Value val)
            {
                if (!ParsePrimary(out val)) return false;
                SkipSpaces();
                if (_pos < _s.Length && _s[_pos] == '%')
                {
                    // Check if '%' is modulo ("10 % 3") vs percentage ("85%", "200 + 15%", "199 * 85%"):
                    int save = _pos;
                    _pos++;
                    SkipSpaces();
                    bool followedByOperand = _pos < _s.Length &&
                        (Char.IsDigit(_s[_pos]) || _s[_pos] == '(' || Char.IsLetter(_s[_pos]));
                    if (followedByOperand)
                    {
                        HasOperation = true;
                        if (!ParseUnary(out Value modRight) || !Value.TryMod(val, modRight, out val))
                            return false;
                    }
                    else
                    {
                        HasOperation = true;
                        val = val.WithPercent();
                    }
                }
                return true;
            }

            private bool ParsePrimary(out Value val)
            {
                SkipSpaces();
                val = default;
                if (_pos >= _s.Length) return false;

                if (_s[_pos] == '(')
                {
                    _pos++;
                    if (!ParseBitwiseOr(out val)) return false;
                    SkipSpaces();
                    if (_pos >= _s.Length || _s[_pos] != ')') return false;
                    _pos++;
                    return true;
                }

                // Hex: 0x... or Binary: 0b...
                if (_pos + 2 <= _s.Length && _s[_pos] == '0' && (_s[_pos + 1] == 'x' || _s[_pos + 1] == 'X'))
                {
                    _pos += 2;
                    int start = _pos;
                    while (_pos < _s.Length && Uri.IsHexDigit(_s[_pos])) _pos++;
                    if (_pos == start || _pos - start > 16) return false;
                    if (_pos < _s.Length && Char.IsLetterOrDigit(_s[_pos])) return false;
                    ulong u = Convert.ToUInt64(_s.Substring(start, _pos - start), 16);
                    HasNonDecimalLiteral = HasBitwiseOrNonDecimal = true;
                    _literalCount++;
                    val = Value.FromDecimal(u);
                    return true;
                }

                if (_pos + 2 <= _s.Length && _s[_pos] == '0' && (_s[_pos + 1] == 'b' || _s[_pos + 1] == 'B'))
                {
                    _pos += 2;
                    int start = _pos;
                    while (_pos < _s.Length && (_s[_pos] == '0' || _s[_pos] == '1')) _pos++;
                    if (_pos == start || _pos - start > 63) return false;
                    if (_pos < _s.Length && Char.IsLetterOrDigit(_s[_pos])) return false;
                    long b = Convert.ToInt64(_s.Substring(start, _pos - start), 2);
                    HasNonDecimalLiteral = HasBitwiseOrNonDecimal = true;
                    _literalCount++;
                    val = Value.FromDecimal(b);
                    return true;
                }

                // Decimal / Scientific number
                if (Char.IsDigit(_s[_pos]) || _s[_pos] == '.')
                {
                    int start = _pos;
                    bool hasDot = false;
                    while (_pos < _s.Length && (Char.IsDigit(_s[_pos]) || (!hasDot && _s[_pos] == '.')))
                    {
                        if (_s[_pos] == '.') hasDot = true;
                        _pos++;
                    }
                    // Reject IPv4-like multi-dot sequences ("192.168.1.1")
                    if (_pos < _s.Length && _s[_pos] == '.') return false;

                    bool hasExp = false;
                    if (_pos < _s.Length && (_s[_pos] == 'e' || _s[_pos] == 'E'))
                    {
                        int expSave = _pos;
                        _pos++;
                        if (_pos < _s.Length && (_s[_pos] == '+' || _s[_pos] == '-')) _pos++;
                        int expDigits = _pos;
                        while (_pos < _s.Length && Char.IsDigit(_s[_pos])) _pos++;
                        if (_pos == expDigits) _pos = expSave;
                        else hasExp = true;
                    }

                    // Do not treat words starting with digits like "3d" or "100px" as pure calculator math
                    if (_pos < _s.Length && Char.IsLetter(_s[_pos]))
                        return false;

                    string slice = _s.Substring(start, _pos - start);
                    _literalCount++;
                    if (!hasExp && Decimal.TryParse(slice, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal d))
                    {
                        val = Value.FromDecimal(d);
                        return true;
                    }
                    if (Double.TryParse(slice, NumberStyles.Float, CultureInfo.InvariantCulture, out double dbl))
                    {
                        val = Value.FromDouble(dbl);
                        return val.IsFinite;
                    }
                    return false;
                }

                // Constants & Functions
                if (_s[_pos] == 'π')
                {
                    _pos++;
                    HasOperation = true;
                    val = Value.FromDouble(Math.PI);
                    return true;
                }

                if (Char.IsLetter(_s[_pos]))
                {
                    int start = _pos;
                    while (_pos < _s.Length && Char.IsLetterOrDigit(_s[_pos])) _pos++;
                    string ident = _s.Substring(start, _pos - start).ToLowerInvariant();
                    if (ident == "pi") { HasOperation = true; val = Value.FromDouble(Math.PI); return true; }
                    if (ident == "e") { HasOperation = true; val = Value.FromDouble(Math.E); return true; }

                    SkipSpaces();
                    if (_pos >= _s.Length || _s[_pos] != '(') return false;
                    _pos++;
                    var args = new List<Value>(2);
                    SkipSpaces();
                    if (_pos < _s.Length && _s[_pos] != ')')
                    {
                        for (;;)
                        {
                            if (!ParseBitwiseOr(out Value arg)) return false;
                            args.Add(arg);
                            SkipSpaces();
                            if (_pos < _s.Length && _s[_pos] == ',') { _pos++; continue; }
                            break;
                        }
                    }
                    if (_pos >= _s.Length || _s[_pos] != ')') return false;
                    _pos++;
                    HasOperation = true;
                    return EvaluateFunction(ident, args, out val);
                }

                return false;
            }

            private static bool EvaluateFunction(string name, List<Value> args, out Value val)
            {
                val = default;
                if (args.Count == 1)
                {
                    double x = args[0].AsDouble();
                    decimal? dx = args[0].AsDecimalIfExact();
                    switch (name)
                    {
                        case "sqrt":
                            if (x < 0) return false;
                            val = Value.FromDouble(Math.Sqrt(x));
                            return val.IsFinite;
                        case "abs":
                            val = dx.HasValue ? Value.FromDecimal(Math.Abs(dx.Value)) : Value.FromDouble(Math.Abs(x));
                            return true;
                        case "round":
                            val = dx.HasValue
                                ? Value.FromDecimal(Math.Round(dx.Value, MidpointRounding.AwayFromZero))
                                : Value.FromDouble(Math.Round(x, MidpointRounding.AwayFromZero));
                            return true;
                        case "floor":
                            val = dx.HasValue ? Value.FromDecimal(Decimal.Floor(dx.Value)) : Value.FromDouble(Math.Floor(x));
                            return true;
                        case "ceil":
                        case "ceiling":
                            val = dx.HasValue ? Value.FromDecimal(Decimal.Ceiling(dx.Value)) : Value.FromDouble(Math.Ceiling(x));
                            return true;
                        case "sin": val = Value.FromDouble(Math.Sin(x)); return val.IsFinite;
                        case "cos": val = Value.FromDouble(Math.Cos(x)); return val.IsFinite;
                        case "tan": val = Value.FromDouble(Math.Tan(x)); return val.IsFinite;
                        case "ln":
                            if (x <= 0) return false;
                            val = Value.FromDouble(Math.Log(x));
                            return val.IsFinite;
                        case "log":
                        case "log10":
                            if (x <= 0) return false;
                            val = Value.FromDouble(Math.Log10(x));
                            return val.IsFinite;
                        case "log2":
                            if (x <= 0) return false;
                            val = Value.FromDouble(Math.Log2(x));
                            return val.IsFinite;
                        case "exp":
                            val = Value.FromDouble(Math.Exp(x));
                            return val.IsFinite;
                    }
                }
                else if (args.Count == 2)
                {
                    switch (name)
                    {
                        case "round":
                            if (!args[1].TryAsInt64(out long digits) || digits < 0 || digits > 15) return false;
                            decimal? dx = args[0].AsDecimalIfExact();
                            val = dx.HasValue
                                ? Value.FromDecimal(Math.Round(dx.Value, (int)digits, MidpointRounding.AwayFromZero))
                                : Value.FromDouble(Math.Round(args[0].AsDouble(), (int)digits, MidpointRounding.AwayFromZero));
                            return val.IsFinite;
                        case "pow":
                            return Value.TryPow(args[0], args[1], out val);
                        case "min":
                            val = args[0].AsDouble() <= args[1].AsDouble() ? args[0] : args[1];
                            return true;
                        case "max":
                            val = args[0].AsDouble() >= args[1].AsDouble() ? args[0] : args[1];
                            return true;
                    }
                }
                else if (args.Count > 2 && (name == "min" || name == "max"))
                {
                    Value best = args[0];
                    for (int i = 1; i < args.Count; i++)
                    {
                        if (name == "min" && args[i].AsDouble() < best.AsDouble()) best = args[i];
                        else if (name == "max" && args[i].AsDouble() > best.AsDouble()) best = args[i];
                    }
                    val = best;
                    return true;
                }
                return false;
            }
        }
    }
}
