using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Jellyfin.Plugin.RteLiveTv;

public sealed record RteChannel(string Id, string Name);
public sealed record RteProgramme(string ChannelId, DateTimeOffset Start, DateTimeOffset End,
    string Title, string? Description, string? Image, string? MediaPid);

public sealed class RteClient
{
    public static readonly RteChannel[] Channels =
    [
        new("RTEONE", "RTÉ One"), new("RTE2", "RTÉ2"),
        new("RTEJr", "RTÉjr"), new("RTENewsNow", "RTÉ News")
    ];
    private const string ScheduleUrl = "https://feed.entertainment.tv.theplatform.eu/f/1uC-gC/rte-prd-prd-all-schedules";
    private const string Agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private readonly IHttpClientFactory factory;
    private readonly SemaphoreSlim gate = new(1);
    private DateTimeOffset expires;
    private IReadOnlyList<RteProgramme> cached = [];

    public RteClient(IHttpClientFactory factory) => this.factory = factory;

    private HttpClient Client()
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd(Agent);
        return client;
    }

    public async Task<IReadOnlyList<RteProgramme>> GetScheduleAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (expires > now) return cached;
            var start = now.AddHours(-3).ToUnixTimeMilliseconds();
            var end = now.AddHours(28).ToUnixTimeMilliseconds();
            using var client = Client();
            using var response = await client.GetAsync($"{ScheduleUrl}?byListingTime={start}~{end}&form=json", ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!json.RootElement.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("RTÉ schedule response has no entries.");
            var result = new List<RteProgramme>();
            foreach (var entry in entries.EnumerateArray())
            {
                var id = Str(entry, "guid");
                if (!Channels.Any(c => c.Id == id) || !entry.TryGetProperty("plchannelschedule$listings", out var items)
                    || items.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in items.EnumerateArray())
                {
                    if (!item.TryGetProperty("pllisting$startTime", out var s) || !s.TryGetInt64(out var startMs)
                        || !item.TryGetProperty("pllisting$endTime", out var e) || !e.TryGetInt64(out var endMs)
                        || endMs <= startMs || !item.TryGetProperty("pllisting$program", out var program)) continue;
                    var title = Str(program, "plprogram$longTitle") ?? Str(program, "pl$title");
                    if (string.IsNullOrWhiteSpace(title)) continue;
                    string? image = null;
                    if (program.TryGetProperty("plprogram$thumbnails", out var thumbs)
                        && thumbs.TryGetProperty("default", out var def)) image = Str(def, "plprogram$url");
                    result.Add(new(id!, DateTimeOffset.FromUnixTimeMilliseconds(startMs),
                        DateTimeOffset.FromUnixTimeMilliseconds(endMs), WebUtility.HtmlDecode(title),
                        WebUtility.HtmlDecode(Str(program, "plprogram$longDescription") ?? Str(program, "pl$description")),
                        image, Str(item, "rtelisting$mediaPid")));
                }
            }
            if (result.Count == 0) throw new InvalidDataException("RTÉ returned no programme listings.");
            cached = result.OrderBy(p => p.Start).ToArray();
            expires = now.AddMinutes(10);
            return cached;
        }
        finally { gate.Release(); }
    }

    public async Task<Uri> GetLiveStreamAsync(string id, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var schedule = await GetScheduleAsync(ct).ConfigureAwait(false);
        var pid = schedule.FirstOrDefault(p => p.ChannelId == id && p.Start <= now && p.End > now)?.MediaPid;
        if (string.IsNullOrWhiteSpace(pid) || !pid.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("No current RTÉ media identifier is available for this channel.");
        using var client = Client();
        using var configResponse = await client.GetAsync("https://www.rte.ie/wordpress/wp-content/uploads/standard/web/config.json", ct).ConfigureAwait(false);
        configResponse.EnsureSuccessStatusCode();
        using var config = JsonDocument.Parse(await configResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var account = config.RootElement.GetProperty("mpx_config").GetProperty("account_id").ToString();
        using var loginResponse = await client.GetAsync("https://www.rte.ie/servicelayer/api/anonymouslogin", ct).ConfigureAwait(false);
        loginResponse.EnsureSuccessStatusCode();
        using var login = JsonDocument.Parse(await loginResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var token = login.RootElement.GetProperty("mpx_token").GetString();
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("RTÉ did not provide an anonymous playback session.");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://link.eu.theplatform.com/s/1uC-gC/media/{pid}?format=SMIL&manifest=m3u&formats=m3u");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(account + ":" + token)));
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var smil = XDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (smil.Descendants().Any(e => e.Name.LocalName.Contains("contentProtection", StringComparison.OrdinalIgnoreCase)
            || ((string?)e.Attribute("name") ?? "").Contains("drm", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("RTÉ requires protected playback for this channel.");
        var src = smil.Descendants().Where(e => e.Name.LocalName is "video" or "ref")
            .Select(e => (string?)e.Attribute("src"))
            .FirstOrDefault(s => s is not null && s.Contains(".m3u8", StringComparison.OrdinalIgnoreCase));
        if (!Uri.TryCreate(src, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("RTÉ did not offer an HTTPS HLS stream. Protected playback is unsupported.");
        using var manifestResponse = await client.GetAsync(uri, ct).ConfigureAwait(false);
        manifestResponse.EnsureSuccessStatusCode();
        var manifest = await manifestResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        CheckManifest(manifest, manifestResponse.RequestMessage?.RequestUri ?? uri);
        if (manifest.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
        {
            var child = manifest.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
            if (child is null) throw new InvalidDataException("RTÉ returned an empty HLS master playlist.");
            var childUri = new Uri(manifestResponse.RequestMessage?.RequestUri ?? uri, child);
            if (childUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("RTÉ returned a non-HTTPS HLS rendition.");
            using var childResponse = await client.GetAsync(childUri, ct).ConfigureAwait(false);
            childResponse.EnsureSuccessStatusCode();
            CheckManifest(await childResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false),
                childResponse.RequestMessage?.RequestUri ?? new Uri(manifestResponse.RequestMessage?.RequestUri ?? uri, child));
            return childResponse.RequestMessage?.RequestUri
                ?? new Uri(manifestResponse.RequestMessage?.RequestUri ?? uri, child);
        }
        return uri;
    }

    private static void CheckManifest(string manifest, Uri playlistUri)
    {
        if (!manifest.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
            throw new InvalidOperationException("RTÉ returned a non-HLS response (possibly HTML or DASH).");
        if (manifest.Contains("#EXT-X-ENDLIST", StringComparison.Ordinal))
            throw new InvalidOperationException("RTÉ returned a finite HLS playlist, not a live stream.");

        foreach (var line in manifest.Split('\n').Select(l => l.Trim()))
        {
            if (!line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal)
                && !line.StartsWith("#EXT-X-SESSION-KEY:", StringComparison.Ordinal)) continue;

            var attributes = line[(line.IndexOf(':') + 1)..];
            var method = Attribute(attributes, "METHOD");
            if (method == "NONE") continue;
            var format = Attribute(attributes, "KEYFORMAT");
            if (method is not ("AES-128" or "SAMPLE-AES") || (format is not null && format != "identity"))
            {
                var safeMethod = method is "AES-128" or "SAMPLE-AES" or "SAMPLE-AES-CTR" ? method : "other";
                var safeFormat = format switch
                {
                    null => "unspecified",
                    "identity" => "identity",
                    "com.apple.streamingkeydelivery" => "Apple FairPlay",
                    "com.microsoft.playready" => "PlayReady",
                    "urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed" => "Widevine",
                    _ => "other"
                };
                throw new InvalidOperationException($"RTÉ uses unsupported HLS encryption (method={safeMethod}, format={safeFormat}).");
            }

            var keyUri = Attribute(attributes, "URI");
            if (string.IsNullOrWhiteSpace(keyUri) || !Uri.TryCreate(playlistUri, keyUri, out var resolved)
                || resolved.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("RTÉ HLS key URI is missing or does not use HTTPS.");
        }
    }

    private static string? Attribute(string attributes, string name)
    {
        var match = Regex.Match(attributes, @"(?:^|,)\s*" + name + @"=(?:""([^""]*)""|([^,]*))");
        return !match.Success ? null : (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value.Trim());
    }

    private static string? Str(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
