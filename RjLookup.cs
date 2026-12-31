using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoPack;

public enum RjKind { Main, Bonus, Unknown }
public record RjInfo(string Code, string Title, string Maker, string Intro, RjKind Kind, string? ParentCode = null);

// Only send a validated work number. No local archive names, paths, passwords or cookies.
public sealed class RjLookup : IDisposable
{
    private readonly HttpClient client;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, RjInfo> found = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset nextRequest, retryAfter;

    public RjLookup(string root, ProxySettings? proxy = null)
    {
        var handler = (proxy ?? new ProxySettings()).CreateHandler(root);
        client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://www.dlsite.com/"),
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 4_000_000
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    private static string Code(string value)
    {
        string code = value.Trim().ToUpperInvariant();
        if (!Regex.IsMatch(code, @"\ARJ[0-9]{8}\z")) throw new IOException("查询需要完整的 8 位 RJ 作品编号。");
        return code;
    }

    public async Task<RjInfo> LookupAsync(string code, CancellationToken token)
    {
        code = Code(code);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (found.TryGetValue(code, out var saved)) return saved;
            var product = await GetAsync($"maniax/api/=/product.json?workno={code}&locale=zh_cn", code, token).ConfigureAwait(false);
            var detail = await GetAsync($"home/product/info/ajax?product_id={code}&cdn_cache_min=1", code, token).ConfigureAwait(false);
            var result = Parse(code, product, detail);
            if (result.Kind != RjKind.Unknown) found[code] = result;
            return result;
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            throw new IOException($"查询 {code} 超时，请检查网络后重试。", e);
        }
        catch (HttpRequestException e)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException($"查询 {code} 失败，请检查网络或本机代理后重试。", e);
        }
        finally { gate.Release(); }
    }

    private async Task<string> GetAsync(string path, string code, CancellationToken token)
    {
        if (DateTimeOffset.UtcNow < retryAfter) throw new IOException("DLsite 正在限流，请稍后重试。");
        var delay = nextRequest - DateTimeOffset.UtcNow;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
        nextRequest = DateTimeOffset.UtcNow.AddMilliseconds(300);
        using var response = await client.GetAsync(path, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retry = response.Headers.RetryAfter;
            retryAfter = retry?.Date ?? DateTimeOffset.UtcNow.Add(retry?.Delta ?? TimeSpan.FromMinutes(1));
            throw new IOException($"DLsite 限制了 {code} 的查询频率，请稍后重试。");
        }
        if (response.StatusCode == HttpStatusCode.NotFound) throw new IOException($"DLsite 未找到 {code} 的资料。");
        if (!response.IsSuccessStatusCode) throw new IOException($"查询 {code} 失败，DLsite 返回 HTTP {(int)response.StatusCode}。");
        return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    }

    private static string Text(JsonElement row, string key) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? (field.GetString() ?? "").Trim() : "";

    public static RjInfo Parse(string code, string productJson, string detailJson)
    {
        code = Code(code);
        try
        {
            using var products = JsonDocument.Parse(productJson);
            if (products.RootElement.ValueKind != JsonValueKind.Array) throw new IOException($"{code} 的商品接口格式异常。");
            var matches = products.RootElement.EnumerateArray().Where(row => Text(row, "workno") == code).ToArray();
            if (matches.Length != 1) throw new IOException($"DLsite 未返回唯一对应 {code} 的商品资料。");
            var product = matches[0];
            var title = Text(product, "work_name");
            var intro = Text(product, "intro_s");
            var maker = Text(product, "maker_id");
            if (title.Length == 0 || title.Contains('\uFFFD')) throw new IOException($"{code} 的官方标题缺失或损坏。");

            using var details = JsonDocument.Parse(detailJson);
            if (details.RootElement.ValueKind != JsonValueKind.Object
                || !details.RootElement.TryGetProperty(code, out var detail) || detail.ValueKind != JsonValueKind.Object)
                throw new IOException($"DLsite 未返回与 {code} 对应的详情。");
            var detailMaker = Text(detail, "maker_id");
            if (maker.Length > 0 && detailMaker.Length > 0 && maker != detailMaker)
                throw new IOException($"{code} 的商品与详情社团编号不一致。");

            bool explicitBonus = product.TryGetProperty("is_bonus_work", out var flag) && flag.ValueKind == JsonValueKind.True;
            bool? onSale = detail.TryGetProperty("is_sale", out var sale) && sale.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? sale.GetBoolean() : null;
            decimal? price = product.TryGetProperty("price", out var cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out var amount)
                ? amount : null;
            // Some dedicated bonuses carry is_bonus_work=false. A paid title advertising
            // bundled extras, or a nonempty bonuses array on a main work, is not a bonus.
            var kind = explicitBonus || (price == 0 && onSale == false && title.Contains("特典") && intro.Contains("特典"))
                ? RjKind.Bonus : price > 0 && onSale == true ? RjKind.Main : RjKind.Unknown;
            var parent = Text(product, "parent_reserve_workno").ToUpperInvariant();
            bool direct = kind == RjKind.Bonus && parent != code && Regex.IsMatch(parent, @"\ARJ[0-9]{8}\z");
            return new(code, title, maker, intro, kind, direct ? parent : null);
        }
        catch (JsonException e) { throw new IOException($"{code} 的官方查询结果不是有效的 JSON。", e); }
    }

    private static string NormalizeTitle(string value) => Regex.Replace(
        WebUtility.HtmlDecode(value).Normalize(NormalizationForm.FormKC).ToUpperInvariant(), @"[^\p{L}\p{N}]", "");

    public static bool Matches(RjInfo bonus, RjInfo main)
    {
        if (bonus.Kind != RjKind.Bonus || main.Kind != RjKind.Main || bonus.Code.Equals(main.Code, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(bonus.ParentCode))
            return bonus.ParentCode.Equals(main.Code, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(bonus.Maker) || !bonus.Maker.Equals(main.Maker, StringComparison.OrdinalIgnoreCase))
            return false;
        var title = NormalizeTitle(main.Title);
        if (title.Length < 3 || Regex.IsMatch(title, @"^[0-9]+$")) return false;
        // Compare complete official titles. A substring can denote the preceding volume,
        // especially when a Japanese or Chinese sequel adds a suffix without spaces.
        var intro = WebUtility.HtmlDecode(bonus.Intro).Normalize(NormalizationForm.FormKC);
        var named = Regex.Matches(intro, @"[「『《“]([^「」『』《》“”]+)[」』》”]\s*(?:の|的)?[^。！？\r\n]{0,24}特典")
            .Select(m => NormalizeTitle(m.Groups[1].Value)).Distinct(StringComparer.Ordinal).ToArray();
        if (named.Length > 0) return named.Length == 1 && named[0] == title;

        var official = WebUtility.HtmlDecode(bonus.Title).Normalize(NormalizationForm.FormKC);
        const string badge = @"[【\[(][^】\])]{0,36}特典[^】\])]{0,20}[】\])]";
        string stripped = Regex.Replace(official, @"^\s*" + badge + "|" + badge + @"\s*$", "");
        if (NormalizeTitle(stripped) == title) return true;
        const string label = @"(?:早期|期間|限定|先行|初回|購入|予約|レビュー|店舗|配布|者|専用|[0-9]+大)*特典(?:音声|ボイス|作品)?";
        var compact = NormalizeTitle(official);
        return compact.StartsWith(title, StringComparison.Ordinal) &&
               Regex.IsMatch(compact[title.Length..], @"^(?:の|的)?" + label + "$", RegexOptions.NonBacktracking)
            || compact.EndsWith(title, StringComparison.Ordinal) &&
               Regex.IsMatch(compact[..^title.Length], "^" + label + "$", RegexOptions.NonBacktracking);
    }

    public void Dispose()
    {
        client.Dispose();
        gate.Dispose();
    }
}
