using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QuickSheetDict;

class Program
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    static readonly Dictionary<string, (List<string> rows, DateTime at)> _cache = new();

    static async Task Main(string[] args)
    {
        await foreach (var line in ReadLines(Console.In))
        {
            JsonNode? msg;
            try { msg = JsonNode.Parse(line); }
            catch { continue; }

            var type = msg?["type"]?.GetValue<string>();
            var id = msg?["id"]?.GetValue<string>() ?? "";

            if (type == "init")
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    type = "register",
                    prefix = "dict",
                    description = "English dictionary: dict: <word> | dict: syn <word> | dict: ant <word>",
                    version = "1.0.0"
                }));
                continue;
            }

            if (type == "activate")
            {
                var cellValue = msg?["value"]?.GetValue<string>()?.Trim() ?? "";
                var query = cellValue.StartsWith("dict:", StringComparison.OrdinalIgnoreCase)
                    ? cellValue["dict:".Length..].Trim()
                    : cellValue.Trim();

                var rows = await Resolve(query);

                var cells = rows.Select((text, i) => new { r = i, c = 0, v = text }).ToArray();
                Console.WriteLine(JsonSerializer.Serialize(new { type = "write", id, cells }));
                continue;
            }
        }
    }

    static async Task<List<string>> Resolve(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new List<string>
            {
                "📖 QuickSheet Dictionary",
                "Usage: dict: <word>",
                "       dict: syn <word>  — synonyms only",
                "       dict: ant <word>  — antonyms only"
            };

        bool synOnly = false, antOnly = false;
        string word = query;
        if (query.StartsWith("syn ", StringComparison.OrdinalIgnoreCase))
        {
            synOnly = true;
            word = query[4..].Trim();
        }
        else if (query.StartsWith("ant ", StringComparison.OrdinalIgnoreCase))
        {
            antOnly = true;
            word = query[4..].Trim();
        }

        if (string.IsNullOrWhiteSpace(word))
            return new List<string> { "❓ No word provided." };

        var cacheKey = word.ToLowerInvariant();
        if (_cache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.at < TimeSpan.FromHours(1))
        {
            var data = cached.rows;
            if (synOnly) return FilterSyn(data);
            if (antOnly) return FilterAnt(data);
            return data;
        }

        try
        {
            var url = $"https://api.dictionaryapi.dev/api/v2/entries/en/{Uri.EscapeDataString(word)}";
            var json = await Http.GetStringAsync(url);
            var entries = JsonNode.Parse(json)?.AsArray();
            if (entries == null || entries.Count == 0)
                return new List<string> { $"❌ No results for: {word}" };

            var rows = BuildOutput(word, entries);
            _cache[cacheKey] = (rows, DateTime.UtcNow);

            if (synOnly) return FilterSyn(rows);
            if (antOnly) return FilterAnt(rows);
            return rows;
        }
        catch (HttpRequestException ex)
        {
            if (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new List<string> { $"❌ Word not found: {word}", "Check spelling or try a different form." };
            return new List<string> { $"⚠ Network error: {ex.Message}" };
        }
        catch (Exception ex)
        {
            return new List<string> { $"⚠ Error: {ex.Message}" };
        }
    }

    static List<string> BuildOutput(string word, JsonArray entries)
    {
        var rows = new List<string>();
        rows.Add($"📖 {word}");

        // Collect all phonetic spellings
        var phonetics = new HashSet<string>();
        foreach (var entry in entries)
        {
            var ph = entry?["phonetic"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(ph)) phonetics.Add(ph);
            var phArr = entry?["phonetics"]?.AsArray();
            if (phArr != null)
                foreach (var p in phArr)
                {
                    var t = p?["text"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(t)) phonetics.Add(t);
                }
        }
        if (phonetics.Count > 0)
            rows.Add($"🔊 {string.Join("  ", phonetics.Take(2))}");

        rows.Add("");

        int defCount = 0;
        var allSynonyms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allAntonyms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            var meanings = entry?["meanings"]?.AsArray();
            if (meanings == null) continue;

            foreach (var meaning in meanings)
            {
                var partOfSpeech = meaning?["partOfSpeech"]?.GetValue<string>() ?? "";
                rows.Add($"── {partOfSpeech} ──");

                var defs = meaning?["definitions"]?.AsArray();
                if (defs != null)
                {
                    foreach (var def in defs.Take(3))
                    {
                        var defText = def?["definition"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(defText))
                        {
                            defCount++;
                            rows.Add($"{defCount}. {Truncate(defText, 80)}");
                        }
                        var example = def?["example"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(example))
                            rows.Add($"   ✏ \"{Truncate(example, 70)}\"");

                        // Collect per-definition synonyms/antonyms
                        CollectWords(def?["synonyms"]?.AsArray(), allSynonyms);
                        CollectWords(def?["antonyms"]?.AsArray(), allAntonyms);
                    }
                }

                // Meaning-level synonyms/antonyms
                CollectWords(meaning?["synonyms"]?.AsArray(), allSynonyms);
                CollectWords(meaning?["antonyms"]?.AsArray(), allAntonyms);

                rows.Add("");
            }
        }

        if (allSynonyms.Count > 0)
        {
            rows.Add($"≈ Synonyms: {string.Join(", ", allSynonyms.Take(8))}");
        }
        if (allAntonyms.Count > 0)
        {
            rows.Add($"↔ Antonyms: {string.Join(", ", allAntonyms.Take(8))}");
        }

        return rows;
    }

    static List<string> FilterSyn(List<string> rows)
    {
        var word = rows.Count > 0 ? rows[0] : "Word";
        var synLine = rows.FirstOrDefault(r => r.StartsWith("≈ Synonyms:"));
        return synLine != null
            ? new List<string> { word, synLine }
            : new List<string> { word, "No synonyms found." };
    }

    static List<string> FilterAnt(List<string> rows)
    {
        var word = rows.Count > 0 ? rows[0] : "Word";
        var antLine = rows.FirstOrDefault(r => r.StartsWith("↔ Antonyms:"));
        return antLine != null
            ? new List<string> { word, antLine }
            : new List<string> { word, "No antonyms found." };
    }

    static void CollectWords(JsonArray? arr, HashSet<string> set)
    {
        if (arr == null) return;
        foreach (var item in arr)
        {
            var s = item?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(s)) set.Add(s);
        }
    }

    static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    static async IAsyncEnumerable<string> ReadLines(TextReader reader)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
            yield return line;
    }
}
