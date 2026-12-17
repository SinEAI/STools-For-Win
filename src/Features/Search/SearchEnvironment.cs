using System;
using STools.Contracts;
namespace STools.Features.Search;
internal static class SearchEnvironment
{
    public static void Log(Exception error) => Logger.For("Search").Error("搜索操作失败", error);
    public static string GetArgument(string[] args, string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
}
