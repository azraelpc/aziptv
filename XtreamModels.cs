using System;
using System.Collections.Generic;
using System.Linq;

namespace AzIPTV;

public static class XtreamPlaylistLimits
{
    public const int MaxHosts = 16;
}

public sealed record PlaylistDialogSelection(string? Url, string? XtreamEntryId, XtreamPlaylistEntry? XtreamEntry)
{
    public bool IsXtream => !string.IsNullOrWhiteSpace(XtreamEntryId);

    public static PlaylistDialogSelection FromUrl(string url) => new(url, null, null);

    public static PlaylistDialogSelection FromXtream(XtreamPlaylistEntry entry) => new(null, entry.Id, entry);
}

public sealed record XtreamPlaylistDraft(
    string Id,
    string Name,
    IReadOnlyList<string> Hosts,
    string Username,
    string Password,
    bool IncludeVod);

public sealed record XtreamPlaylistEntry(
    string Id,
    string Name,
    IReadOnlyList<string> Hosts,
    string Username,
    string ProtectedPassword,
    bool IncludeVod,
    string? LastSuccessfulHost = null)
{
    public string HostsDisplay => string.Join(", ", Hosts);

    public XtreamPlaylistDraft ToDraft(string password)
        => new(Id, Name, Hosts.ToArray(), Username, password, IncludeVod);
}

public sealed record XtreamConnectionInfo(
    string PlaylistName,
    string Host,
    string Username,
    string Status,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiryDate,
    int? ActiveConnections,
    int? MaxConnections,
    IReadOnlyList<string> AllowedOutputFormats,
    string Protocol,
    int? Port,
    DateTimeOffset? ServerTime,
    bool IncludesVod,
    bool IsCached = false);

public sealed record XtreamLoadResult(
    ParseResult Result,
    XtreamConnectionInfo ConnectionInfo,
    string ActiveHost,
    string PlaylistId);

public sealed class XtreamAuthenticationException : Exception
{
    public XtreamAuthenticationException(string username, string message)
        : base(message)
    {
        Username = username;
    }

    public string Username { get; }
}

public sealed class XtreamPlaylistLoadException : Exception
{
    public XtreamPlaylistLoadException(string username, string host, string message, Exception? innerException = null, bool emptyChannelList = false)
        : base(message, innerException)
    {
        Username = username;
        Host = host;
        EmptyChannelList = emptyChannelList;
    }

    public string Username { get; }
    public string Host { get; }
    public bool EmptyChannelList { get; }
}