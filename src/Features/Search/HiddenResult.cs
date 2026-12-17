using System;
using System.Text.Json.Serialization;

namespace STools.Features.Search
{
    public sealed class HiddenResult
    {
        public string Name;
        public string Path;
        public ResultKind Kind;
        public bool IncludeChildren;
        [JsonIgnore]
        public string Id { get { return SearchResult.CreateId(Kind, Path); } }
        public bool Matches(SearchResult item)
        {
            return String.Equals(Id, item.Id, StringComparison.OrdinalIgnoreCase) || (IncludeChildren &&
                (String.Equals(item.Path.TrimEnd('\\'), Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || item.Path.StartsWith(Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)));
        }
        public override string ToString() { return (Name ?? Path) + (IncludeChildren ? "（含子目录）" : "") + "\n" + Path; }
        public HiddenResult Clone() { return new HiddenResult { Name = Name, Path = Path, Kind = Kind, IncludeChildren = IncludeChildren }; }
    }
}
