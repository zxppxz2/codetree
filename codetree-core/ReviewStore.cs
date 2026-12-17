using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeTree;

public sealed class ReviewItem
{
    public bool reviewed { get; set; }
    public string? note { get; set; }
}

public sealed class ReviewFile
{
    public Dictionary<string, ReviewItem> items { get; set; } = new();
}

public static class ReviewStore
{
    public static string PathFor(string root) => Path.Combine(root, ".codetree", "review.json");

    public static Dictionary<string, ReviewItem> Load(string root, out string? error)
    {
        error = null;
        try
        {
            var path = PathFor(root);
            if (!File.Exists(path)) return new();
            var json = File.ReadAllText(path, Encoding.UTF8);
            var data = JsonSerializer.Deserialize<ReviewFile>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return data?.items ?? new();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return new();
        }
    }

    public static string? Save(string root, Dictionary<string, ReviewItem> items)
    {
        try
        {
            var path = PathFor(root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var opts = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            };
            File.WriteAllText(path, JsonSerializer.Serialize(new ReviewFile { items = items }, opts), new UTF8Encoding(false));
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}
