using System.Text.RegularExpressions;

namespace DuplicateFinder;

public static partial class Similarity
{
    public static string Normalize(string filename)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(filename).ToLowerInvariant();
        name = CopySuffix().Replace(name, "");
        return Separators().Replace(name, " ").Trim();
    }

    public static double Score(string left, string right, long leftSize, long rightSize)
    {
        var largest = Math.Max(leftSize, rightSize);
        var sizeScore = largest == 0 ? 1.0 : (double)Math.Min(leftSize, rightSize) / largest;
        if (sizeScore < 0.9 || left.Length == 0 || right.Length == 0) return 0;
        var maxLength = Math.Max(left.Length, right.Length);
        var nameScore = 1.0 - (double)Distance(left, right) / maxLength;
        var a = left.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var b = right.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var union = a.Union(b).Count();
        var tokenScore = union == 0 ? 0 : (double)a.Intersect(b).Count() / union;
        return Math.Round(100 * (0.8 * Math.Max(nameScore, tokenScore) + 0.2 * sizeScore), 1);
    }

    private static int Distance(string a, string b)
    {
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var next = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            next[0] = i;
            for (var j = 1; j <= b.Length; j++)
                next[j] = Math.Min(Math.Min(next[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (previous, next) = (next, previous);
        }
        return previous[b.Length];
    }

    public static string[] Tokens(string name) =>
        name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 3).Distinct().Take(4).ToArray();

    public static int SizeBucket(long size) => size == 0 ? 0 : 1 + (int)Math.Floor(Math.Log(size) / Math.Log(1.1));

    [GeneratedRegex(@"(?:[\s_-]*copy(?:\s*\(\d+\))?|\s*\(\d+\))$", RegexOptions.IgnoreCase)]
    private static partial Regex CopySuffix();
    [GeneratedRegex(@"[\W_]+")]
    private static partial Regex Separators();
}
