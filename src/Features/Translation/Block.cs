using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace STools.Features.Translation;

public class Block
{
    public List<OLine> Lines = new List<OLine>();
    public RectangleF R;
    public RectangleF Cover;   // 需要盖住的范围（含 OCR 检测框外扩部分）
    public string Text;
    public bool Skip;      // 本地规则判断不用翻译（中文、网址、代码……）；只有带截图的模式仍会交给 AI 判断
    public string Bing;    // Bing 整句译文
    public string Ai;      // DeepSeek 整句译文（只发文字）
    public string Vision;  // DeepSeek 增强译文（文字 + 截图）
    public string Free;        // DeepSeek 文字意译（只发文字）
    public string VisionFree;  // DeepSeek 截图意译（文字 + 截图）
    public float LineH { get { return Lines.Average(x => x.R.Height); } }
}

