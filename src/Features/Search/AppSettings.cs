using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace STools.Features.Search
{
    public sealed class AppSettings
    {

        public bool DetailsVisible = false;
        public string Theme = "System";
        public string Hotkey = "Alt+Space";
        public bool StartAtLogin = false;
        public List<string> ExcludedDirectories = new List<string>();
        public bool IncludeSystemItems = false;
        public bool EnableNtfsFastIndex = true;
        public List<HiddenResult> HiddenResults = new List<HiddenResult>();
        public bool SaveAiHistory;
        public bool EnableInlineCalculator = true;
        public string InlineTranslateProvider = "bing";

        public static AppSettings Load(string file, bool strict = false)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(file) || !File.Exists(file)) return new AppSettings();
                using (FileStream stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length > 1024 * 1024)
                    {
                        if (strict) throw new InvalidDataException("搜索设置文件过大。");
                        return new AppSettings();
                    }
                    AppSettings settings = JsonSerializer.Deserialize(stream, SearchFileSettingsJson.Default.AppSettings);
                    if (settings == null)
                    {
                        if (strict) throw new InvalidDataException("搜索设置格式无效。");
                        return new AppSettings();
                    }
                    settings.Normalize();
                    return settings;
                }
            }
            catch (Exception) when (!strict)
            {
                return new AppSettings();
            }
        }

        public void Save(string file)
        {
            if (String.IsNullOrWhiteSpace(file)) throw new ArgumentException("Settings path is empty.", "file");
            string fullPath = Path.GetFullPath(file);
            string directory = Path.GetDirectoryName(fullPath);
            Directory.CreateDirectory(directory);
            string temporaryPath = Path.Combine(directory, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                AppSettings snapshot = Clone();
                using (FileStream stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, snapshot, SearchFileSettingsJson.Default.AppSettings);
                    stream.Flush(true);
                }
                if (File.Exists(fullPath)) File.Replace(temporaryPath, fullPath, null);
                else File.Move(temporaryPath, fullPath);
            }
            finally
            {
                try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public AppSettings Clone()
        {
            AppSettings copy = new AppSettings();
            CopyTo(copy);
            copy.Normalize();
            return copy;
        }

        internal void CopyTo(AppSettings copy)
        {
            copy.DetailsVisible = DetailsVisible;
            copy.Theme = Theme;
            copy.Hotkey = Hotkey;
            copy.StartAtLogin = StartAtLogin;
            copy.IncludeSystemItems = IncludeSystemItems;
            copy.EnableNtfsFastIndex = EnableNtfsFastIndex;
            copy.SaveAiHistory = SaveAiHistory;
            copy.EnableInlineCalculator = EnableInlineCalculator;
            copy.InlineTranslateProvider = InlineTranslateProvider;
            copy.HiddenResults = (HiddenResults ?? new List<HiddenResult>()).Where(x => x != null).Select(x => x.Clone()).ToList();
            copy.ExcludedDirectories = ExcludedDirectories == null
                ? new List<string>() : new List<string>(ExcludedDirectories);
        }

        private void Normalize()
        {
            string theme = (Theme ?? String.Empty).Trim();
            if (String.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase)) Theme = "Light";
            else if (String.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase)) Theme = "Dark";
            else Theme = "System";
            Hotkey = String.IsNullOrWhiteSpace(Hotkey) ? "Alt+Space" : Hotkey.Trim();
            InlineTranslateProvider = String.IsNullOrWhiteSpace(InlineTranslateProvider) ? "bing" : InlineTranslateProvider.Trim();

            ExcludedDirectories = NormalizeDirectories(ExcludedDirectories);
            HiddenResults = (HiddenResults ?? []).Where(x => x != null && !String.IsNullOrWhiteSpace(x.Path) && Enum.IsDefined(typeof(ResultKind), x.Kind)).GroupBy(x => x.Id + x.IncludeChildren, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).Take(1000).ToList();
        }

        private static List<string> NormalizeDirectories(List<string> paths)
        {
            List<string> normalized = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (paths != null)
            {
                foreach (string value in paths)
                {
                    if (String.IsNullOrWhiteSpace(value)) continue;
                    try
                    {
                        string path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim()));
                        string root = Path.GetPathRoot(path);
                        if (path.Length > root.Length) path = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (seen.Add(path)) normalized.Add(path);
                    }
                    catch (ArgumentException) { }
                    catch (NotSupportedException) { }
                    catch (PathTooLongException) { }
                    catch (System.Security.SecurityException) { }
                }
            }
            return normalized;
        }
    }
}
