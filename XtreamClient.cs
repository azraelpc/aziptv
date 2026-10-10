using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AzIPTV;

public static class XtreamClient
{
    private static readonly HttpClient Http = CreateHttpClient();

    public static async Task<XtreamLoadResult> LoadAsync(XtreamPlaylistEntry entry, IProgress<ParseProgressUpdate>? progress = null)
    {
        Exception? lastConnectionError = null;
        XtreamPlaylistLoadException? lastPlaylistLoadError = null;
        var authFailures = 0;
        var candidateHosts = GetOrderedHosts(entry).ToArray();

        foreach (var rawHost in candidateHosts)
        {
            var host = NormalizeHost(rawHost);
            try
            {
                var password = PlaylistService.UnprotectSecret(entry.ProtectedPassword);
                var auth = await AuthenticateAsync(host, entry.Username, password);
                if (!auth.Authenticated)
                {
                    authFailures++;
                    continue;
                }

                ParseResult liveResult;
                try
                {
                    liveResult = await LoadLiveChannelsAsync(auth.BaseUri, entry.Username, password, auth.PreferredOutputFormat, progress);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    try
                    {
                        var liveUrl = BuildLivePlaylistUrl(auth.BaseUri, entry.Username, password, auth.PreferredOutputFormat);
                        liveResult = await PlaylistService.LoadFromUrlAsync(liveUrl, progress);
                    }
                    catch (Exception fallbackEx) when (fallbackEx is HttpRequestException or TaskCanceledException or JsonException or InvalidM3uContentException)
                    {
                        throw new XtreamPlaylistLoadException(entry.Username, auth.BaseUri.ToString(), "Xtream channel list could not be loaded.", fallbackEx);
                    }
                }

                if (liveResult.Channels.Count == 0)
                    throw new XtreamPlaylistLoadException(entry.Username, auth.BaseUri.ToString(), "Xtream channel list is empty.", emptyChannelList: true);

                var combined = entry.IncludeVod
                    ? Merge(liveResult, await LoadVodChannelsAsync(auth.BaseUri, entry.Username, password))
                    : liveResult;

                var connectionInfo = new XtreamConnectionInfo(
                    entry.Name,
                    auth.BaseUri.Authority,
                    entry.Username,
                    auth.Status ?? "Active",
                    auth.CreatedAt,
                    auth.ExpiryDate,
                    auth.ActiveConnections,
                    auth.MaxConnections,
                    auth.AllowedOutputFormats,
                    auth.ServerProtocol,
                    auth.Port,
                    auth.ServerTime,
                    entry.IncludeVod);

                await SaveCacheAsync(entry, combined, connectionInfo);

                return new XtreamLoadResult(
                    combined,
                    connectionInfo,
                    auth.BaseUri.Authority,
                    PlaylistService.GetPlaylistId($"xtream:{entry.Id}"));
            }
            catch (XtreamAuthenticationException)
            {
                authFailures++;
            }
            catch (XtreamPlaylistLoadException ex)
            {
                lastPlaylistLoadError = ex;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                lastConnectionError = ex;
            }
        }

        var cached = await TryLoadCachedAsync(entry, progress);
        if (cached is not null)
            return cached;

        if (authFailures > 0)
            throw new XtreamAuthenticationException(entry.Username, "Xtream authentication failed for every configured host.");

        if (lastPlaylistLoadError is not null)
            throw lastPlaylistLoadError;

        throw lastConnectionError ?? new HttpRequestException("Xtream hosts are not reachable.");
    }

    private static IEnumerable<string> GetOrderedHosts(XtreamPlaylistEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.LastSuccessfulHost))
            yield return entry.LastSuccessfulHost;

        foreach (var host in entry.Hosts.Where(h => !string.Equals(h, entry.LastSuccessfulHost, StringComparison.OrdinalIgnoreCase)).Take(XtreamPlaylistLimits.MaxHosts))
            yield return host;
    }

    private static async Task<ParseResult> LoadLiveChannelsAsync(Uri host, string username, string password, string outputFormat, IProgress<ParseProgressUpdate>? progress)
    {
        progress?.Report(new ParseProgressUpdate(0, 0.05));

        var categories = await LoadLiveCategoriesAsync(host, username, password);
        var uri = BuildPlayerApiUri(host, username, password, "get_live_streams");
        using var doc = await GetJsonDocumentAsync(uri, username);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException("Xtream live streams payload is not an array.");

        var channels = new List<Channel>();
        var items = doc.RootElement.EnumerateArray().ToArray();
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var name = GetString(item, "name");
            var streamId = GetString(item, "stream_id");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(streamId))
                continue;

            var categoryId = GetString(item, "category_id");
            var logo = GetString(item, "stream_icon");
            var group = categories.TryGetValue(categoryId ?? string.Empty, out var categoryName) && !string.IsNullOrWhiteSpace(categoryName)
                ? categoryName
                : "Uncategorized";
            var liveUrl = BuildLiveStreamUrl(host, username, password, streamId, outputFormat);

            channels.Add(new Channel(name, liveUrl, group, logo ?? string.Empty, "live"));

            if (progress is not null && (i & 0x7F) == 0)
            {
                var fraction = items.Length == 0 ? 1d : 0.1d + (0.9d * (i + 1) / items.Length);
                progress.Report(new ParseProgressUpdate(channels.Count, Math.Clamp(fraction, 0d, 1d)));
            }
        }

        progress?.Report(new ParseProgressUpdate(channels.Count, 1.0));
        return BuildParseResult(channels);
    }

    private static async Task<XtreamAuthPayload> AuthenticateAsync(Uri host, string username, string password)
    {
        var uri = BuildPlayerApiUri(host, username, password, action: null);
        using var doc = await GetJsonDocumentAsync(uri, username);
        if (!TryParseAuth(doc.RootElement, host, out var payload))
            throw new XtreamAuthenticationException(username, "Xtream authentication failed.");

        return payload;
    }

    private static async Task<List<Channel>> LoadVodChannelsAsync(Uri host, string username, string password)
    {
        var categories = await LoadVodCategoriesAsync(host, username, password);
        var uri = BuildPlayerApiUri(host, username, password, "get_vod_streams");
        using var doc = await GetJsonDocumentAsync(uri, username);

        var channels = new List<Channel>();
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return channels;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var name = GetString(item, "name");
            var streamId = GetString(item, "stream_id");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(streamId))
                continue;

            var categoryId = GetString(item, "category_id");
            var logo = GetString(item, "stream_icon");
            var extension = GetString(item, "container_extension");
            if (string.IsNullOrWhiteSpace(extension))
                extension = "mp4";

            var vodUrl = BuildVodStreamUrl(host, username, password, streamId, extension);
            var group = categories.TryGetValue(categoryId ?? string.Empty, out var categoryName) && !string.IsNullOrWhiteSpace(categoryName)
                ? $"VOD / {categoryName}"
                : "VOD";
            channels.Add(new Channel(name, vodUrl, group, logo ?? string.Empty, "vod"));
        }

        return channels;
    }

    private static async Task<Dictionary<string, string>> LoadLiveCategoriesAsync(Uri host, string username, string password)
    {
        var uri = BuildPlayerApiUri(host, username, password, "get_live_categories");
        using var doc = await GetJsonDocumentAsync(uri, username);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var id = GetString(item, "category_id");
            var name = GetString(item, "category_name");
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                result[id] = name;
        }

        return result;
    }

    private static async Task<Dictionary<string, string>> LoadVodCategoriesAsync(Uri host, string username, string password)
    {
        var uri = BuildPlayerApiUri(host, username, password, "get_vod_categories");
        using var doc = await GetJsonDocumentAsync(uri, username);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var id = GetString(item, "category_id");
            var name = GetString(item, "category_name");
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                result[id] = name;
        }

        return result;
    }

    private static ParseResult Merge(ParseResult liveResult, List<Channel> extraChannels)
    {
        if (extraChannels.Count == 0)
            return liveResult;

        var channels = new List<Channel>(liveResult.Channels.Count + extraChannels.Count);
        channels.AddRange(liveResult.Channels);
        channels.AddRange(extraChannels);

        var groups = new Dictionary<string, List<Channel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, list) in liveResult.Groups)
            groups[name] = new List<Channel>(list);

        foreach (var channel in extraChannels)
        {
            if (!groups.TryGetValue(channel.Group, out var list))
                groups[channel.Group] = list = new List<Channel>();
            list.Add(channel);
        }

        return new ParseResult(channels, groups);
    }

    private static ParseResult BuildParseResult(List<Channel> channels)
    {
        var groups = new Dictionary<string, List<Channel>>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in channels)
        {
            var group = string.IsNullOrWhiteSpace(channel.Group) ? "Uncategorized" : channel.Group;
            if (!groups.TryGetValue(group, out var list))
                groups[group] = list = new List<Channel>();
            list.Add(channel);
        }

        return new ParseResult(channels, groups);
    }

    private static bool TryParseAuth(JsonElement root, Uri requestedHost, out XtreamAuthPayload payload)
    {
        payload = default;
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (!TryGetPropertyIgnoreCase(root, "user_info", out var userInfo) || userInfo.ValueKind != JsonValueKind.Object)
            return false;

        var auth = GetInt(userInfo, "auth") ?? GetInt(root, "auth");
        if (auth != 1)
            return false;

        var status = GetString(userInfo, "status");
        var createdAt = ParseUnixTime(GetString(userInfo, "created_at"));
        var expiryDate = ParseUnixTime(GetString(userInfo, "exp_date"));
        var activeConnections = ParseNullableInt(GetString(userInfo, "active_cons"));
        var maxConnections = ParseNullableInt(GetString(userInfo, "max_connections"));
        var allowedFormats = TryGetPropertyIgnoreCase(userInfo, "allowed_output_formats", out var formats) && formats.ValueKind == JsonValueKind.Array
            ? formats.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToArray()
            : Array.Empty<string>();

        var baseUri = requestedHost;
        var protocol = requestedHost.Scheme;
        int? port = requestedHost.IsDefaultPort ? null : requestedHost.Port;
        DateTimeOffset? serverTime = null;

        if (TryGetPropertyIgnoreCase(root, "server_info", out var serverInfo) && serverInfo.ValueKind == JsonValueKind.Object)
        {
            var serverUrl = GetString(serverInfo, "url");
            protocol = GetString(serverInfo, "server_protocol") ?? requestedHost.Scheme;
            port = ParseNullableInt(GetString(serverInfo, protocol == "https" ? "https_port" : "port"))
                ?? ParseNullableInt(GetString(serverInfo, "port"))
                ?? requestedHost.Port;
            if (!string.IsNullOrWhiteSpace(serverUrl) && Uri.TryCreate($"{protocol}://{serverUrl}:{port}", UriKind.Absolute, out var resolvedBase))
                baseUri = resolvedBase;

            var timestampNow = GetString(serverInfo, "timestamp_now");
            if (long.TryParse(timestampNow, out var epoch))
                serverTime = DateTimeOffset.FromUnixTimeSeconds(epoch);
        }

        if (LooksLikePlaceholderSuccessfulAuth(status, createdAt, expiryDate, activeConnections, maxConnections, allowedFormats, serverInfo))
            return false;

        payload = new XtreamAuthPayload(
            true,
            baseUri,
            status,
            createdAt,
            expiryDate,
            activeConnections,
            maxConnections,
            allowedFormats,
            SelectPreferredOutputFormat(allowedFormats),
            protocol,
            port,
            serverTime);
        return true;
    }

    private static async Task<JsonDocument> GetJsonDocumentAsync(Uri uri, string username)
    {
        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        var content = await response.Content.ReadAsStringAsync();

        JsonDocument? doc = null;
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                doc = JsonDocument.Parse(content);
            }
            catch (JsonException)
            {
            }
        }

        if (doc is not null && IsExplicitAuthFailure(doc.RootElement))
            throw new XtreamAuthenticationException(username, "Xtream authentication failed.");

        response.EnsureSuccessStatusCode();

        if (doc is null)
            throw new JsonException($"Xtream endpoint did not return valid JSON: {uri}");

        return doc;
    }

    private static bool IsExplicitAuthFailure(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (TryGetPropertyIgnoreCase(root, "user_info", out var userInfo) && userInfo.ValueKind == JsonValueKind.Object)
        {
            var nestedAuth = GetInt(userInfo, "auth");
            if (nestedAuth == 0)
                return true;
        }

        var rootAuth = GetInt(root, "auth");
        return rootAuth == 0;
    }

    private static bool LooksLikePlaceholderSuccessfulAuth(
        string? status,
        DateTimeOffset? createdAt,
        DateTimeOffset? expiryDate,
        int? activeConnections,
        int? maxConnections,
        IReadOnlyCollection<string> allowedFormats,
        JsonElement serverInfo)
    {
        var hasAccountData = !string.IsNullOrWhiteSpace(status)
            || createdAt is not null
            || expiryDate is not null
            || activeConnections is not null
            || maxConnections is not null
            || allowedFormats.Count > 0;

        var hasServerData = serverInfo.ValueKind == JsonValueKind.Object
            && (!string.IsNullOrWhiteSpace(GetString(serverInfo, "url"))
                || !string.IsNullOrWhiteSpace(GetString(serverInfo, "server_protocol"))
                || ParseNullableInt(GetString(serverInfo, "port")) is not null
                || ParseNullableInt(GetString(serverInfo, "https_port")) is not null
                || ParseUnixTime(GetString(serverInfo, "timestamp_now")) is not null);

        return !hasAccountData && !hasServerData;
    }

    private static Uri NormalizeHost(string host)
    {
        var trimmed = host.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http://" + trimmed;
        return new Uri(trimmed, UriKind.Absolute);
    }

    private static Uri BuildPlayerApiUri(Uri host, string username, string password, string? action)
    {
        var builder = new UriBuilder(host)
        {
            Path = "/player_api.php",
            Query = string.IsNullOrWhiteSpace(action)
                ? $"username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}"
                : $"username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}&action={Uri.EscapeDataString(action)}"
        };
        return builder.Uri;
    }

    private static string BuildLivePlaylistUrl(Uri baseUri, string username, string password, string outputFormat)
    {
        var builder = new UriBuilder(baseUri)
        {
            Path = "/get.php",
            Query = $"username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}&type=m3u_plus&output={Uri.EscapeDataString(outputFormat)}"
        };
        return builder.Uri.ToString();
    }

    private static string BuildVodStreamUrl(Uri baseUri, string username, string password, string streamId, string extension)
    {
        var builder = new UriBuilder(baseUri)
        {
            Path = $"/movie/{Uri.EscapeDataString(username)}/{Uri.EscapeDataString(password)}/{Uri.EscapeDataString(streamId)}.{Uri.EscapeDataString(extension)}",
            Query = string.Empty
        };
        return builder.Uri.ToString();
    }

    private static string BuildLiveStreamUrl(Uri baseUri, string username, string password, string streamId, string outputFormat)
    {
        var extension = string.Equals(outputFormat, "ts", StringComparison.OrdinalIgnoreCase) ? "ts" : "m3u8";
        var builder = new UriBuilder(baseUri)
        {
            Path = $"/live/{Uri.EscapeDataString(username)}/{Uri.EscapeDataString(password)}/{Uri.EscapeDataString(streamId)}.{extension}",
            Query = string.Empty
        };
        return builder.Uri.ToString();
    }

    private static string SelectPreferredOutputFormat(IReadOnlyList<string> formats)
    {
        if (formats.Any(x => string.Equals(x, "m3u8", StringComparison.OrdinalIgnoreCase)))
            return "m3u8";
        if (formats.Any(x => string.Equals(x, "ts", StringComparison.OrdinalIgnoreCase)))
            return "ts";
        return "m3u8";
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(element, propertyName, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => null,
        };
    }

    private static int? GetInt(JsonElement element, string propertyName)
        => ParseNullableInt(GetString(element, propertyName));

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static int? ParseNullableInt(string? raw)
        => int.TryParse(raw, out var value) ? value : null;

    private static DateTimeOffset? ParseUnixTime(string? raw)
    {
        if (!long.TryParse(raw, out var epoch) || epoch <= 0)
            return null;
        return DateTimeOffset.FromUnixTimeSeconds(epoch);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VLC");
        return client;
    }

    private static async Task SaveCacheAsync(XtreamPlaylistEntry entry, ParseResult result, XtreamConnectionInfo info)
    {
        try
        {
            var cacheDir = GetCacheDir();
            Directory.CreateDirectory(cacheDir);
            await File.WriteAllTextAsync(GetCachePlaylistPath(entry.Id), BuildM3uText(result), Encoding.UTF8);
            var metadata = new XtreamCacheMetadata(
                info.PlaylistName,
                info.Host,
                info.Username,
                info.Status,
                info.CreatedAt,
                info.ExpiryDate,
                info.ActiveConnections,
                info.MaxConnections,
                info.AllowedOutputFormats.ToArray(),
                info.Protocol,
                info.Port,
                info.ServerTime,
                info.IncludesVod);
            await File.WriteAllTextAsync(GetCacheMetadataPath(entry.Id), JsonSerializer.Serialize(metadata), Encoding.UTF8);
        }
        catch
        {
        }
    }

    private static async Task<XtreamLoadResult?> TryLoadCachedAsync(XtreamPlaylistEntry entry, IProgress<ParseProgressUpdate>? progress)
    {
        var playlistPath = GetCachePlaylistPath(entry.Id);
        if (!File.Exists(playlistPath))
            return null;

        var result = await PlaylistService.LoadFromFileAsync(playlistPath, progress);
        if (result.Channels.Count == 0)
            return null;

        var metadataPath = GetCacheMetadataPath(entry.Id);
        XtreamConnectionInfo info;
        if (File.Exists(metadataPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(metadataPath, Encoding.UTF8);
                var metadata = JsonSerializer.Deserialize<XtreamCacheMetadata>(json);
                if (metadata is not null)
                {
                    info = new XtreamConnectionInfo(
                        metadata.PlaylistName,
                        metadata.Host,
                        metadata.Username,
                        metadata.Status,
                        metadata.CreatedAt,
                        metadata.ExpiryDate,
                        metadata.ActiveConnections,
                        metadata.MaxConnections,
                        metadata.AllowedOutputFormats ?? Array.Empty<string>(),
                        metadata.Protocol,
                        metadata.Port,
                        metadata.ServerTime,
                        metadata.IncludesVod,
                        IsCached: true);
                    return new XtreamLoadResult(result, info, metadata.Host, PlaylistService.GetPlaylistId($"xtream:{entry.Id}"));
                }
            }
            catch
            {
            }
        }

        info = new XtreamConnectionInfo(
            entry.Name,
            entry.LastSuccessfulHost ?? entry.Hosts.FirstOrDefault() ?? string.Empty,
            entry.Username,
            "Cached",
            null,
            null,
            null,
            null,
            Array.Empty<string>(),
            "http",
            null,
            null,
            entry.IncludeVod,
            IsCached: true);
        return new XtreamLoadResult(result, info, info.Host, PlaylistService.GetPlaylistId($"xtream:{entry.Id}"));
    }

    private static string BuildM3uText(ParseResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        foreach (var channel in result.Channels)
        {
            sb.Append("#EXTINF:-1");
            if (!string.IsNullOrWhiteSpace(channel.Group))
                sb.Append($" group-title=\"{EscapeM3uAttribute(channel.Group)}\"");
            if (!string.IsNullOrWhiteSpace(channel.LogoUrl))
                sb.Append($" tvg-logo=\"{EscapeM3uAttribute(channel.LogoUrl)}\"");
            sb.Append(',');
            sb.AppendLine(channel.Name);
            sb.AppendLine(channel.Url);
        }
        return sb.ToString();
    }

    private static string EscapeM3uAttribute(string? value)
        => (value ?? string.Empty).Replace("\"", "'");

    private static string GetCacheDir() => Path.Combine(AppContext.BaseDirectory, "cache");

    private static string GetCachePlaylistPath(string entryId)
        => Path.Combine(GetCacheDir(), $"xtream_{PlaylistService.GetPlaylistId($"xtream:{entryId}")}.m3u8");

    private static string GetCacheMetadataPath(string entryId)
        => Path.Combine(GetCacheDir(), $"xtream_{PlaylistService.GetPlaylistId($"xtream:{entryId}")}.json");

    private readonly record struct XtreamAuthPayload(
        bool Authenticated,
        Uri BaseUri,
        string? Status,
        DateTimeOffset? CreatedAt,
        DateTimeOffset? ExpiryDate,
        int? ActiveConnections,
        int? MaxConnections,
        IReadOnlyList<string> AllowedOutputFormats,
        string PreferredOutputFormat,
        string ServerProtocol,
        int? Port,
        DateTimeOffset? ServerTime);

    private sealed record XtreamCacheMetadata(
        string PlaylistName,
        string Host,
        string Username,
        string Status,
        DateTimeOffset? CreatedAt,
        DateTimeOffset? ExpiryDate,
        int? ActiveConnections,
        int? MaxConnections,
        string[] AllowedOutputFormats,
        string Protocol,
        int? Port,
        DateTimeOffset? ServerTime,
        bool IncludesVod);
}